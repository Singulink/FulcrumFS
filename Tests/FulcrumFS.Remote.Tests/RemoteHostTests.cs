using System.Reflection;
using System.Text.Json;
using FulcrumFS.Remote.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Singulink.Net.Http.Api.Service;

namespace FulcrumFS.Remote;

// The host program's application in the process of the test: the endpoints that need no key, what a client is told when its key is refused, the areas, the log,
// and how the application starts and stops. No endpoint for backups exists yet, so two that exist only here stand for them.
[PrefixTestClass]
public sealed class RemoteHostTests
{
    private const string InvalidKeyBody = "[access-key-invalid] The request needs a valid access key.";

    // --- Endpoints without a key ---

    [TestMethod]
    public async Task Health_NeedsNoKey()
    {
        await using var host = await RemoteTestHost.StartAsync();
        (await host.GetAsync("/health")).ShouldBe(new RemoteTestResponse(200, "Healthy", string.Empty));
    }

    [TestMethod]
    public async Task Version_NeedsNoKey_AndSaysWhichContractsTheServiceSpeaks()
    {
        await using var host = await RemoteTestHost.StartAsync();
        var response = await host.GetAsync("/version");
        response.Status.ShouldBe(200);

        // As the package has it, without the commit.
        string version = typeof(RemoteServerOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        response.Body.ShouldBe($$$"""{"service":"FulcrumFS","version":"{{{version}}}","backups":{"minVersion":1,"maxVersion":1}}""");
    }

    [TestMethod]
    public void Version_LeavesOutARoleThatIsOff()
    {
        var info = RemoteServerInfo.Create(new RemoteServerOptions());

        info.Backups.ShouldBeNull();
        JsonSerializer.Serialize(info, RemoteServerJsonContext.Default.RemoteServerInfo).ShouldNotContain("backups");
    }

    // --- Keys and rights ---

    [TestMethod]
    public async Task Key_WithTheRight_IsLetThrough_ToItsArea()
    {
        await using var host = await RemoteTestHost.StartAsync();

        // What the endpoints answer is the area, the ID of the key, and the ID of the user for uploads.
        await Check(RemoteTestHost.ReadPath, host.Reader, "group-a reader-a backups/group-a/reader-a");
        await Check(RemoteTestHost.ReadPath, host.Writer, "group-a writer-a backups/group-a/writer-a");
        await Check(RemoteTestHost.WritePath, host.Writer, "group-a writer-a backups/group-a/writer-a");
        await Check("/backups/group-b/test-write", host.WriterOfB, "group-b writer-b backups/group-b/writer-b");

        // The case of the name does not matter, and the IDs stay the same.
        await Check("/backups/GROUP-A/test-write", host.Writer, "group-a writer-a backups/group-a/writer-a");

        async Task Check(string path, RemoteServerKey key, string expected) =>
            (await host.GetAsync(path, $"Bearer {key.Key}")).ShouldBe(new RemoteTestResponse(200, expected, string.Empty));
    }

    [TestMethod]
    public async Task Key_ThatIsMissingOrNotValid_GetsOneAnswer()
    {
        await using var host = await RemoteTestHost.StartAsync();
        string secret = host.Writer.Key.Split('.')[1];

        string?[] authorizations =
        [
            null, "Bearer", "Bearer x", $"Basic {host.Writer.Key}", $"Bearer nobody.{secret}", $"Bearer {host.Reader.Id}.{secret}",
            $"Bearer {host.Writer.Key[..^1]}{(secret[^1] is 'A' ? 'Q' : 'A')}",
        ];

        foreach (string? authorization in authorizations)
        {
            foreach (string path in (string[])[RemoteTestHost.ReadPath, RemoteTestHost.WritePath, "/backups/no-such-area/test-read"])
                (await host.GetAsync(path, authorization)).ShouldBe(new RemoteTestResponse(401, InvalidKeyBody, "Bearer"), authorization);
        }
    }

    [TestMethod]
    public async Task Key_OfAnotherArea_IsRefused_WhetherOrNotTheAreaExists()
    {
        await using var host = await RemoteTestHost.StartAsync();
        var expected = new RemoteTestResponse(403, "[access-key-wrong-area] The access key is not for this area.", string.Empty);

        (await host.GetAsync(RemoteTestHost.ReadPath, $"Bearer {host.WriterOfB.Key}")).ShouldBe(expected);
        (await host.GetAsync("/backups/group-b/test-write", $"Bearer {host.Writer.Key}")).ShouldBe(expected);
        (await host.GetAsync("/backups/no-such-area/test-read", $"Bearer {host.Writer.Key}")).ShouldBe(expected);
    }

    [TestMethod]
    public async Task Key_WithoutTheRight_IsRefused()
    {
        await using var host = await RemoteTestHost.StartAsync();

        (await host.GetAsync(RemoteTestHost.WritePath, $"Bearer {host.Reader.Key}"))
            .ShouldBe(new RemoteTestResponse(403, "[access-key-right-missing] The access key does not have the right 'backup-write'.", string.Empty));
    }

    [TestMethod]
    public async Task Key_IsCheckedBeforeTheRequestIsRead()
    {
        await using var host = await RemoteTestHost.StartAsync(
            app => BackupEndpoints.MapGroup(app, RemoteServerRights.BackupWrite).MapPost("/test-body", (int[] numbers) => numbers.Length));

        // A body that is not JSON would otherwise be the first problem, which it is once there is a key.
        (await PostAsync(null)).ShouldBe((401, InvalidKeyBody));
        (await PostAsync(host.Writer)).Status.ShouldBe(400);

        async Task<(int Status, string Body)> PostAsync(RemoteServerKey? key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/backups/group-a/test-body") {
                Content = new StringContent("not JSON", mediaType: new("application/json")),
            };

            if (key is not null)
                request.Headers.Authorization = new("Bearer", key.Key);

            using var response = await host.Client.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
    }

    // --- Areas ---

    [TestMethod]
    public async Task Areas_EachHaveOneTarget_AndTheirOptions()
    {
        await using var host = await RemoteTestHost.StartAsync();
        var areas = host.App.Services.GetRequiredService<BackupAreas>();

        areas.All.Select(a => (a.Name, a.Directory.PathDisplay, a.MinimumRetention, a.QuotaBytes)).ShouldBe(
        [
            ("group-a", host.DirectoryOfA, TimeSpan.FromDays(30), 4_000_000_000_000),
            ("group-b", host.DirectoryOfB, null, null),
        ]);

        areas.Get("GROUP-A").Target.ShouldBeSameAs(areas.All[0].Target);
        areas.All[1].Target.ShouldNotBeSameAs(areas.All[0].Target);

        // Nothing is written to a directory before there is a chain.
        Directory.EnumerateFileSystemEntries(host.DirectoryOfA).ShouldBeEmpty();

        // The operator sees them in the log. The host starts the work of a background service on another thread and does not wait for it.
        var service = host.App.Services.GetServices<IHostedService>().OfType<BackupAreaService>().Single();
        await service.ExecuteTask.ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(30));

        var logged = host.Logs.Entries.Where(e => e.Category == typeof(BackupAreaService).FullName).ToList();
        logged.Count.ShouldBe(2);
        logged.ShouldAllBe(e => e.Level == LogLevel.Information);
        logged[0].Text.ShouldContain("group-a");
        logged[0].Text.ShouldContain("30.00:00:00");
    }

    // --- The log ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Log_SaysWhyAKeyWasRefused_AndHasNoSecret(bool useKestrel)
    {
        await using var host = await RemoteTestHost.StartAsync(useKestrel: useKestrel);
        string secret = host.Writer.Key.Split('.')[1];

        (await host.GetAsync(RemoteTestHost.WritePath, $"Bearer {host.Writer.Key}")).Status.ShouldBe(200);
        (await host.GetAsync(RemoteTestHost.ReadPath, $"Bearer {host.WriterOfB.Key}")).Status.ShouldBe(403);
        (await host.GetAsync(RemoteTestHost.WritePath, $"Bearer {host.Reader.Key}")).Status.ShouldBe(403);
        (await host.GetAsync(RemoteTestHost.ReadPath, $"Bearer {host.Reader.Id}.{secret}")).Status.ShouldBe(401);

        // The secret in the place of the ID, and without an ID.
        (await host.GetAsync(RemoteTestHost.ReadPath, $"Bearer {secret}.{secret}")).Status.ShouldBe(401);
        (await host.GetAsync(RemoteTestHost.ReadPath, $"Bearer {secret}")).Status.ShouldBe(401);
        (await host.GetAsync(RemoteTestHost.ReadPath)).Status.ShouldBe(401);

        var refusals = host.Logs.Entries.Where(e => e.Category == typeof(RemoteServerGate).FullName).ToList();
        refusals.ShouldAllBe(e => e.Level == LogLevel.Warning);

        string[] expected =
        [
            "the access key 'writer-b' reaches 'backups/group-b' only", "the access key 'reader-a' does not have the right 'backup-write'",
            "(WrongSecret, key ID: reader-a)", "(UnknownId, key ID: not known)", "(Malformed, key ID: not known)", "(Missing, key ID: not known)",
        ];

        refusals.Count.ShouldBe(expected.Length);

        foreach (var (refusal, text) in refusals.Zip(expected))
            refusal.Text.ShouldContain(text);

        foreach (var key in (RemoteServerKey[])[host.Writer, host.Reader, host.WriterOfB])
            host.Logs.Entries.ShouldAllBe(e => !e.Text.Contains(key.Key.Split('.')[1]));
    }

    [TestMethod]
    public async Task Log_HasTheKeysOfEachArea_WithTheirRights_AndNoHash()
    {
        await using var host = await RemoteTestHost.StartAsync();
        await host.App.Services.GetServices<IHostedService>().OfType<BackupAreaService>().Single().ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        host.Logs.Entries.ShouldContain(e => e.Text.Contains("until the service is started again: reader-a (backup-read), writer-a (backup-write)."));
        host.Logs.Entries.ShouldContain(e => e.Text.Contains("until the service is started again: writer-b (backup-write)."));

        foreach (string hash in new[] { host.Writer, host.Reader, host.WriterOfB }.Select(k => k.SecretHash.Split(':')[1]))
            host.Logs.Entries.ShouldAllBe(e => !e.Text.Contains(hash));
    }

    [TestMethod]
    [DataRow("https://0.0.0.0:443", false)]
    [DataRow("http://localhost:5000", false)]
    [DataRow("http://127.0.0.1:5000", false)]
    [DataRow("http://[::1]:5000", false)]
    [DataRow("http://0.0.0.0:5000", true)]
    [DataRow("http://[::]:5000", true)]
    [DataRow("http://*:5000", true)]
    [DataRow("http://+:5000", true)]
    [DataRow("http://10.0.0.1:5000", true)]
    [DataRow("http://backup.example.com:5000", true)]
    public void IsReachableWithoutTls_IsTrueForWhatOtherMachinesReachInTheClear(string address, bool expected)
    {
        RemoteHostTlsCheck.IsReachableWithoutTls(address).ShouldBe(expected);
    }

    [TestMethod]
    public void IsReachableWithoutTls_IsFalseForASocketOfTheMachine()
    {
        RemoteHostTlsCheck.IsReachableWithoutTls($"http://unix:{(OperatingSystem.IsWindows() ? "/C:/run" : "/run")}/fulcrumfs.sock").ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("false")]
    public async Task Start_WithAnAddressWithoutTls_Fails(string? setting)
    {
        var exception = await Should.ThrowAsync<RemoteHostException>(async () => await StartAtAddressesAsync(setting));
        exception.Message.ShouldContain("at 'http://0.0.0.0:5001' and 'http://[::]:5003' without TLS");
        exception.Message.ShouldContain("'AllowWithoutTls'");

        // The log has it as a line too, without the stack trace.
        exception.ToString().ShouldBe(exception.Message);
    }

    [TestMethod]
    public async Task Start_WithAnAddressWithoutTls_ThatIsAllowed_WarnsOfEach()
    {
        await using var host = await StartAtAddressesAsync("true");

        // Nothing else is wrong with a service that starts.
        host.Logs.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Text).ShouldSatisfyAllConditions(
            t => t.Count().ShouldBe(2),
            t => t.First().ShouldContain("'http://0.0.0.0:5001' without TLS"),
            t => t.Last().ShouldContain("'http://[::]:5003' without TLS"));
    }

    [TestMethod]
    public void Start_WithAnotherValueOfAllowWithoutTls_Fails()
    {
        using var directory = new RemoteTestDirectory();
        string[] args = ["--Backups:Areas:a:Directory", directory.Path.PathExport, "--AllowWithoutTls", "yes"];

        Should.Throw<RemoteHostException>(() => RemoteHost.Create(args)).Message.ShouldBe("The setting 'AllowWithoutTls' must be true or false.");
    }

    // The server for tests listens nowhere, and says that it does.
    private static Task<RemoteTestHost> StartAtAddressesAsync(string? allowWithoutTls)
    {
        var addresses = new ServerAddressesFeature {
            Addresses = { "http://127.0.0.1:5000", "http://0.0.0.0:5001", "https://0.0.0.0:5002", "http://[::]:5003" },
        };

        return RemoteTestHost.StartAsync(app => {
            app.Services.GetRequiredService<IServer>().Features.Set<IServerAddressesFeature>(addresses);
            app.Configuration["AllowWithoutTls"] = allowWithoutTls;
        });
    }

    // --- Start and stop ---

    [TestMethod]
    public void Start_WithoutARole_Fails()
    {
        Should.Throw<OptionsValidationException>(() => RemoteHost.Create([])).Failures.Single().ShouldStartWith("The service has no role");
    }

    [TestMethod]
    public void Start_WithTheRepositoryRole_Fails()
    {
        using var directory = new RemoteTestDirectory();

        Should.Throw<OptionsValidationException>(() => RemoteHost.Create(["--Repositories:Directory", directory.Path.PathExport]))
            .Failures.Single().ShouldBe("Repositories: Serving repositories is not available in this version. Remove the section.");
    }

    [TestMethod]
    public async Task Map_WithoutTheServices_Fails()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        Should.Throw<InvalidOperationException>(() => app.MapFulcrumFSRemoteServer()).Message.ShouldContain("AddFulcrumFSRemoteServer");
    }

    [TestMethod]
    public async Task Map_IntoAnApplicationsOwnGroup_WorksWithoutTheHostProgram()
    {
        using var directory = new RemoteTestDirectory();
        var builder = WebApplication.CreateBuilder();

        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddFulcrumFSRemoteServer(o => {
            o.Backups = new();
            o.Backups.Areas["a"] = new() { Directory = directory.Path.PathExport };
        });

        await using var app = builder.Build();
        app.UseApiResponseHandling();
        app.MapGroup("/storage").MapFulcrumFSRemoteServer().WithMetadata("metadata of the application");
        await app.StartAsync();

        using var client = app.GetTestClient();
        (await client.GetStringAsync("/storage/version")).ShouldContain("\"service\":\"FulcrumFS\"");
    }

    [TestMethod]
    public async Task Stop_LetsARequestFinish()
    {
        var started = new TaskCompletionSource();
        var finish = new TaskCompletionSource();

        await using var host = await RemoteTestHost.StartAsync(
            app => app.MapGet("/test-slow", async () => {
                started.SetResult();
                await finish.Task;
                return "done";
            }),
            useKestrel: true);

        var response = host.Client.GetStringAsync("/test-slow");

        // A request that fails never gets to the endpoint.
        await await Task.WhenAny(started.Task, response).WaitAsync(TimeSpan.FromSeconds(30));

        var stop = host.App.StopAsync();
        host.App.Lifetime.ApplicationStopping.IsCancellationRequested.ShouldBeTrue();
        stop.IsCompleted.ShouldBeFalse();

        finish.SetResult();
        (await response.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe("done");
        await stop.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
