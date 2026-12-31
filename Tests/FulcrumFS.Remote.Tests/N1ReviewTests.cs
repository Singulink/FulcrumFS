using System.Net;
using System.Net.Sockets;
using System.Text;
using FulcrumFS.Remote.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote;

// Written by the review of slice N1, of what was wrong and is fixed, and of what had no test.
[PrefixTestClass]
public sealed class N1ReviewTests
{
    private const string Hash = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly RemoteTestDirectory _directory = new();

    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    // --- The gate ---

    [TestMethod]
    public async Task AnEndpointOutsideTheGate_DoesNotGetTheArea()
    {
        // The mistake that a later slice can make: the endpoint is mapped on the application and not on a group of BackupEndpoints.MapGroup.
        await using var host = await RemoteTestHost.StartAsync(
            app => app.MapGet("/backups/{area}/forgotten", (BackupArea target) => target.Directory.PathDisplay));

        var response = await host.GetAsync("/backups/group-a/forgotten");
        TestContext.WriteLine($"{response}");
        response.Status.ShouldNotBe(200);
        response.Body.ShouldNotContain(host.DirectoryOfA);

        // Also not with a key, since nothing has checked it.
        (await host.GetAsync("/backups/group-a/forgotten", $"Bearer {host.Writer.Key}")).Status.ShouldBe(500);
    }

    [TestMethod]
    public async Task TheUserId_IsThereForIdempotencyKeys()
    {
        int runs = 0;
        var logs = new CapturedLogs();
        var key = RemoteServerKey.Create("node1", "backup-write");

        // The program registers the idempotency keys and has their middleware before the endpoints, and so before the gate.
        await using var app = Create(Settings(key), logs, builder => builder.WebHost.UseTestServer());
        BackupEndpoints.MapGroup(app, RemoteServerRights.BackupWrite).MapPost("/test", () => Interlocked.Increment(ref runs));
        await app.StartAsync();
        using var client = app.GetTestClient();

        for (int i = 0; i < 2; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/backups/a/test");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key.Key}").ShouldBeTrue();
            request.Headers.TryAddWithoutValidation("Idempotency-Key", "\"one\"").ShouldBeTrue();
            using var response = await client.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        foreach (var entry in logs.Entries.Where(e => e.Level >= LogLevel.Warning))
            TestContext.WriteLine(entry.Text);

        runs.ShouldBe(1);
    }

    [TestMethod]
    public async Task ARightOfTwoFlags_IsRefused_AndNotAnError()
    {
        await using var host = await RemoteTestHost.StartAsync(
            app => BackupEndpoints.MapGroup(app, RemoteServerRights.BackupRead | RemoteServerRights.BackupWrite).MapGet("/both", () => "in"));

        (await host.GetAsync("/backups/group-a/both", $"Bearer {host.Writer.Key}")).Body.ShouldBe("in");
        var response = await host.GetAsync("/backups/group-a/both", $"Bearer {host.Reader.Key}");
        response.ShouldBe(new RemoteTestResponse(403, "[access-key-right-missing] The access key does not have the right 'backup-write'.", string.Empty));
    }

    [TestMethod]
    public async Task Gate_IsBeforeEveryKindOfEndpointOfAGroup()
    {
        await using var host = await RemoteTestHost.StartAsync(app => {
            var group = BackupEndpoints.MapGroup(app, RemoteServerRights.BackupWrite);
            group.MapGet("/stream", (Func<IAsyncEnumerable<string>>)Stream);
            group.MapGroup("/n").MapGroup("/m").MapGet("/nested", (RequestDelegate)(c => c.Response.WriteAsync("in")));
            group.MapGet("/filter", () => "in").AddEndpointFilter((c, next) => throw new InvalidOperationException("before the gate"));
            group.Map("/any/{**rest}", (RequestDelegate)(c => c.Response.WriteAsync("in")));
        });

        foreach (string path in (string[])["stream", "n/m/nested", "filter", "any/x/y"])
        {
            (await host.GetAsync($"/backups/group-a/{path}")).Status.ShouldBe(401, path);
            (await host.GetAsync($"/backups/group-a/{path}", $"Bearer {host.WriterOfB.Key}")).Status.ShouldBe(403, path);
            (await host.GetAsync($"/backups/group-a/{path}", $"Bearer {host.Reader.Key}")).Status.ShouldBe(403, path);
            (await host.GetAsync($"/backups/group-a/{path}", $"Bearer {host.Writer.Key}")).Status.ShouldBe(path is "filter" ? 500 : 200, path);
        }

        static async IAsyncEnumerable<string> Stream()
        {
            await Task.Yield();
            yield return "in";
        }
    }

    [TestMethod]
    public async Task Requests_OnTheWire_ReachOnlyTheAreaOfTheirKey()
    {
        await using var host = await RemoteTestHost.StartAsync(useKestrel: true);
        string a = host.Writer.Key;
        string b = host.WriterOfB.Key;

        // The path as it is sent, the headers, and the status.
        (string Path, string[] Headers, int Status)[] requests =
        [
            ("/backups/group-a/test-read", [$"Authorization: Bearer {a}"], 200),
            ("/backups/%67roup-a/test-read", [$"Authorization: Bearer {a}"], 200),
            ("/backups/%67roup-a/test-read", [$"Authorization: Bearer {b}"], 403),
            ("/backups/group-b/../group-a/test-read", [$"Authorization: Bearer {b}"], 403),
            ("/backups/group-b/%2e%2e/group-a/test-read", [$"Authorization: Bearer {b}"], 403),
            ("/backups/group-b/..%2fgroup-a/test-read", [$"Authorization: Bearer {b}"], 404),
            ("/backups/group-b%2f..%2fgroup-a/test-read", [$"Authorization: Bearer {b}"], 403),
            ("/backups/group-b%5c..%5cgroup-a/test-read", [$"Authorization: Bearer {b}"], 403),
            ("/backups/group-a%20/test-read", [$"Authorization: Bearer {a}"], 403),
            ("/backups/group-a/test-read?area=group-b", [$"Authorization: Bearer {b}"], 403),
            ("/backups/group-a/test-read?access_token=" + a, [], 401),
            ("/backups//test-read", [$"Authorization: Bearer {a}"], 404),
            ("/backups/group-a/test-read", ["area: group-b", $"Authorization: Bearer {b}"], 403),
            ("/backups/group-a/test-read", [$"Authorization: Bearer {b}", $"Authorization: Bearer {a}"], 401),
            ("/backups/group-a/test-read", [$"Authorization: Bearer {a}", $"Authorization: Bearer {a}"], 401),
            ("/backups/group-a/test-read", [$"Authorization: Bearer {a}", "Authorization: "], 401),
            ("/backups/group-a/test-read", [$"Authorization: Bearer {b}, Bearer {a}"], 401),
            ("/backups/group-a/test-read", [$"authorization: bearer {a.ToUpperInvariant()}"], 401),
            ("/backups/group-a/test-read", [$"Proxy-Authorization: Bearer {a}"], 401),
            ("/backups/group-a/test-read", [$"Cookie: Authorization=Bearer {a}"], 401),
            ("/backups/group-a/test-read", ["Authorization: "], 401),
            ("/backups/group-a/test-read", ["Authorization: Bearer " + new string('a', 20_000)], 401),
            ("/backups/group-a/test-read", ["Authorization: Bearer " + new string('a', 40_000)], 431),
            ("/backups/" + new string('a', 7_000) + "/test-read", [$"Authorization: Bearer {a}"], 403),
        ];

        foreach (var (path, headers, status) in requests)
            (await SendRawAsync(host.App, path, headers)).Status.ShouldBe(status, $"{path} {string.Join(" | ", headers)[..Math.Min(200, string.Join(" | ", headers).Length)]}");
    }

    [TestMethod]
    [DataRow("\u212Aarea")]
    [DataRow("\u0131area")]
    [DataRow("\u0130area")]
    [DataRow("\u017Farea")]
    public async Task ALetterWhoseLowerCaseIsAscii_IsAnotherArea(string sent)
    {
        // Each is not the letter of the area, so the key does not reach it. The names of areas are ASCII.
        foreach (string area in (string[])["karea", "iarea", "sarea"])
        {
            var key = RemoteServerKey.Create("node1", "backup-write");
            await using var app = Create(Settings(key, area), new CapturedLogs(), b => b.WebHost.UseTestServer());
            BackupEndpoints.MapGroup(app, RemoteServerRights.BackupRead).MapGet("/test", (BackupArea a) => a.Name);
            await app.StartAsync();

            using var client = app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/backups/{Uri.EscapeDataString(sent)}/test");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key.Key}").ShouldBeTrue();
            using var response = await client.SendAsync(request);
            ((int)response.StatusCode).ShouldBe(403, $"{area}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    // --- The secret ---

    [TestMethod]
    [DataRow("Authorization: Bearer KEY", 200)]
    [DataRow("Authorization: Bearer KEY\0", 400)]
    [DataRow("Authorization Bearer KEY", 400)]
    [DataRow("Authorization : Bearer KEY", 400)]
    [DataRow("X-Long: LONG\r\nAuthorization: Bearer KEY", 431)]
    public async Task Log_OfTheServerItself_HasNoSecret(string header, int status)
    {
        // The test of the slice does not see what the server logs below the level Warning: the appsettings.json of the host program is beside the tests and
        // sets that level for Microsoft.AspNetCore, which counts for more than the filter of the test.
        var key = RemoteServerKey.Create("node1", "backup-write");
        var logs = new CapturedLogs();
        await using var app = Create(Settings(key), logs, b => b.WebHost.UseUrls("http://127.0.0.1:0"));
        BackupEndpoints.MapGroup(app, RemoteServerRights.BackupRead).MapGet("/test", () => "in");
        await app.StartAsync();

        header = header.Replace("KEY", key.Key).Replace("LONG", new string('a', 40_000));
        (await SendRawAsync(app, "/backups/a/test", [header])).Status.ShouldBe(status);
        await Task.Delay(300);

        string secret = key.Key.Split('.')[1];
        logs.Entries.ShouldContain(e => e.Category.StartsWith("Microsoft.AspNetCore.Server.Kestrel") && e.Level == LogLevel.Debug);

        foreach (var (level, category, text) in logs.Entries.Where(e => e.Text.Contains(secret)))
            TestContext.WriteLine($"{level} {category} {text.Replace(secret, "<secret>")}");

        logs.Entries.ShouldAllBe(e => !e.Text.Contains(secret));
    }

    [TestMethod]
    [DataRow("Logging:LogLevel:Microsoft.AspNetCore.Server.Kestrel.BadRequests", false)]
    [DataRow("Logging:FulcrumFS.Remote.CapturedLogs:LogLevel:Microsoft.AspNetCore", true)]
    public async Task Log_OfTheServerItself_HasASecret_OnlyIfTheLevelIsSetForOneKindOfLog(string setting, bool isLogged)
    {
        // As the documentation of RemoteHost.Create has it.
        var key = RemoteServerKey.Create("node1", "backup-write");
        var logs = new CapturedLogs();
        var settings = Settings(key);
        settings[setting] = "Trace";
        await using var app = Create(settings, logs, b => b.WebHost.UseUrls("http://127.0.0.1:0"));
        await app.StartAsync();

        (await SendRawAsync(app, "/version", [$"Authorization Bearer {key.Key}"])).Status.ShouldBe(400);
        await app.StopAsync();

        logs.Entries.Any(e => e.Text.Contains(key.Key.Split('.')[1])).ShouldBe(isLogged);
    }

    [TestMethod]
    [DataRow("""{ "Keys": [ "KEY" ] }""")]
    [DataRow("""{ "Keys": "KEY" }""")]
    [DataRow("""{ "Keys": { "Id": "KEY" } }""")]
    [DataRow("""{ "Keys": [ { "Id": "KEY", "SecretHash": "KEY", "Rights": [ "backup-read" ] } ] }""")]
    [DataRow("""{ "Keys": [ { "Id": "a", "SecretHash": [ "KEY" ], "Rights": [ "backup-read" ] } ] }""")]
    [DataRow("""{ "Keys": [ { "Id": "a", "SecretHash": "HASH", "Rights": "KEY" } ] }""")]
    [DataRow("""{ "Keys": [ { "Id": "a", "SecretHash": "HASH", "Rights": [ "KEY" ] } ] }""")]
    [DataRow("""{ "Keys": [ { "KEY": "a" } ] }""")]
    [DataRow("""{ "Keys": { "KEY": "a" } }""")]
    [DataRow("""{ "MinimumRetention": "KEY" }""")]
    [DataRow("""{ "QuotaBytes": "KEY" }""")]
    [DataRow("""{ "KEY": "a" }""")]
    public void AKeyInTheWrongPlaceOfTheConfiguration_IsRefused_AndNotRepeated(string area)
    {
        string key = RemoteServerKey.Create("node1", "backup-write").Key;
        var problems = GetProblems(Area(area).Replace("KEY", key).Replace("HASH", Hash));

        TestContext.WriteLine(string.Join('\n', problems).Replace(key, "<key>"));
        string.Join('\n', problems).ShouldNotContain(key.Split('.')[1]);

        // Nor as the directory.
        GetProblems($$"""{ "Backups": { "Areas": { "a": { "Directory": "{{key}}" } } } }""").ShouldHaveSingleItem().ShouldNotContain(key.Split('.')[1]);
    }

    [TestMethod]
    public async Task RefusedRequests_AreLoggedWithALimit()
    {
        await using var host = await RemoteTestHost.StartAsync();

        for (int i = 0; i < 2000; i++)
            await host.GetAsync(RemoteTestHost.ReadPath);

        int count = host.Logs.Entries.Count(e => e.Category == typeof(RemoteServerGate).FullName && e.Level >= LogLevel.Warning);
        TestContext.WriteLine($"{count}");
        count.ShouldBeInRange(1, 9);
    }

    // --- The host program ---

    [TestMethod]
    public async Task TheLimitsOfTheSectionKestrel_AreRead()
    {
        // The documentation of RemoteHost.Create says that they are.
        var settings = Settings(RemoteServerKey.Create("node1", "backup-write"));
        settings["Kestrel:Limits:MaxRequestBodySize"] = "1000";
        settings["Kestrel:Limits:MaxConcurrentConnections"] = "7";
        settings["Kestrel:Limits:MaxRequestHeadersTotalSize"] = "1024";
        settings["Kestrel:Limits:MaxRequestLineSize"] = "512";

        await using var app = Create(settings, new CapturedLogs(), b => b.WebHost.UseUrls("http://127.0.0.1:0"));
        await app.StartAsync();

        // By what the server does, and by its options.
        var response = await SendRawAsync(app, "/version", ["X-Long: " + new string('a', 4000)]);
        var limits = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;
        TestContext.WriteLine($"{response.Status} {limits.MaxRequestBodySize} {limits.MaxConcurrentConnections} {limits.MaxRequestHeadersTotalSize}");

        response.Status.ShouldBe(431);
        limits.MaxConcurrentConnections.ShouldBe(7);
        limits.MaxRequestBodySize.ShouldBe(1000);
        limits.MaxRequestHeadersTotalSize.ShouldBe(1024);
        limits.MaxRequestLineSize.ShouldBe(512);
    }

    [TestMethod]
    public async Task AnAddressThatIsAddedWhileTheServiceRuns_IsNotListenedOn()
    {
        // The check for TLS is made once, at the start.
        var settings = Settings(RemoteServerKey.Create("node1", "backup-write"));
        int first = GetFreePort(), second = GetFreePort();
        settings["Kestrel:Endpoints:One:Url"] = $"http://127.0.0.1:{first}";
        var logs = new CapturedLogs();

        await using var app = Create(settings, logs, null);
        await app.StartAsync();
        (await CanConnectAsync(first)).ShouldBeTrue();

        app.Configuration["Kestrel:Endpoints:One:Url"] = $"http://127.0.0.1:{second}";
        ((IConfigurationRoot)app.Configuration).Reload();

        // Kestrel took the change over in a few milliseconds when it did. A connection that nobody accepts takes seconds to fail on Windows.
        await Task.Delay(1000);

        (await CanConnectAsync(second)).ShouldBeFalse("The service listens on another address without a restart.");
        (await CanConnectAsync(first)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task AKeyThatIsReplacedWhileTheServiceRuns_WorksUntilTheRestart()
    {
        var key = RemoteServerKey.Create("node1", "backup-write");
        var settings = Settings(key);

        // As the documentation of the options has it: the configuration is read once, at the start.
        await using (var app = await StartAsync())
        {
            (await GetStatusAsync(app)).ShouldBe(HttpStatusCode.OK);

            app.Configuration["Backups:Areas:a:Keys:0:SecretHash"] = Hash;
            ((IConfigurationRoot)app.Configuration).Reload();
            (await GetStatusAsync(app)).ShouldBe(HttpStatusCode.OK);
        }

        settings["Backups:Areas:a:Keys:0:SecretHash"] = Hash;

        await using (var app = await StartAsync())
            (await GetStatusAsync(app)).ShouldBe(HttpStatusCode.Unauthorized);

        async Task<WebApplication> StartAsync()
        {
            var app = Create(settings, new CapturedLogs(), b => b.WebHost.UseTestServer());
            BackupEndpoints.MapGroup(app, RemoteServerRights.BackupRead).MapGet("/test", () => "in");
            await app.StartAsync();

            return app;
        }

        async Task<HttpStatusCode> GetStatusAsync(WebApplication app)
        {
            using var client = app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/backups/a/test");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key.Key}").ShouldBeTrue();
            using var response = await client.SendAsync(request);

            return response.StatusCode;
        }
    }

    // --- The configuration ---

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("\"\"")]
    [DataRow("\"text\"")]
    [DataRow("[]")]
    [DataRow("""{ "Directory": null }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ null ] }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ {} ] }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ "" ] }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ "text" ] }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": "text" }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ { "Id": "a", "SecretHash": "HASH", "Rights": [ null ] } ] }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ { "Id": "a", "SecretHash": "HASH", "Rights": [ "" ] } ] }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ { "Id": "a", "SecretHash": "HASH", "Rights": [ {} ] } ] }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ { "Id": "a", "SecretHash": "HASH", "Rights": [ null, "backup-read" ] } ] }""")]
    [DataRow("""{ "Directory": "DIR", "Keys": [ { "Id": "a", "SecretHash": "HASH", "Rights": "backup-read" } ] }""")]
    [DataRow("""{ "Directory": "DIR", "MinimumRetention": "" }""")]
    [DataRow("""{ "Directory": "DIR", "QuotaBytes": "" }""")]
    public void EmptyAndWrongValues_AreRefusedWithAMessage(string area)
    {
        string text = area.Replace("DIR", _directory.Create("x").Replace("\\", "\\\\")).Replace("HASH", Hash);
        Exception? exception = null;

        try
        {
            Read($$"""{ "Backups": { "Areas": { "a": {{text}} } } }""");
        }
        catch (Exception ex)
        {
            exception = ex;
        }

        TestContext.WriteLine($"{exception?.GetType().Name}: {exception?.Message}");
        exception.ShouldBeOfType<OptionsValidationException>();
    }

    [TestMethod]
    [DataRow("real", "link", DisplayName = "The directory itself")]
    [DataRow("real/x", "link/x", DisplayName = "By a link in a parent directory")]
    [DataRow("real", "link/x", DisplayName = "Inside, by a link in a parent directory")]
    [DataRow("real/x", "link", DisplayName = "Around, by a link")]
    public void ADirectoryThatALinkLeadsToThatOfAnotherArea_IsRefused(string first, string second)
    {
        _directory.Create("real/x");
        _directory.Create("other");
        string link = Path.Combine(_directory.Path.PathExport, "link");
        CreateLink(link, Path.Combine(_directory.Path.PathExport, "real"));

        try
        {
            var problems = GetProblems(Areas(first, second));
            problems.ShouldHaveSingleItem().ShouldStartWith("Backups:Areas:b:Directory: ");

            // A link to a directory of its own is fine.
            Read(Areas("other", second)).Backups!.Areas.Count.ShouldBe(2);
        }
        finally
        {
            Directory.Delete(link);
        }

        string Areas(string a, string b) => $$"""{ "Backups": { "Areas": { "a": { "Directory": "{{Get(a)}}" }, "b": { "Directory": "{{Get(b)}}" } } } }""";

        string Get(string path) => Escape(Path.GetFullPath(Path.Combine(_directory.Path.PathExport, path)));
    }

    [TestMethod]
    public async Task TheDirectoryOfARepository_IsRefused()
    {
        string directory = _directory.Create("repo");

        await using (var repo = new FileRepo(DirectoryPath.ParseAbsolute(directory), RepoFormatVersion.Latest, DeletedFileRemoval.AtCommit))
            await repo.EnsureCreatedAsync();

        TestContext.WriteLine(string.Join(' ', Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName)));
        GetProblems(Areas(directory)).ShouldHaveSingleItem().ShouldContain("is the directory of a repository or of a backup chain, or is inside one");

        // One in it, however deep, and one in a chain.
        GetProblems(Areas(_directory.Create("repo/files/x/y"))).ShouldHaveSingleItem().ShouldContain("fulcrumfs.info'");

        string chain = _directory.Create("chain");
        string inChain = _directory.Create("chain/files");
        File.WriteAllText(Path.Combine(chain, "chain.info"), string.Empty);
        GetProblems(Areas(chain)).ShouldHaveSingleItem().ShouldContain("chain.info'");
        GetProblems(Areas(inChain)).ShouldHaveSingleItem().ShouldContain("chain.info'");

        // One beside them is fine.
        Read(Areas(_directory.Create("beside"))).Backups!.Areas.Count.ShouldBe(1);

        static string Areas(string directory) => $$"""{ "Backups": { "Areas": { "a": { "Directory": "{{Escape(directory)}}" } } } }""";
    }

    [TestMethod]
    [DataRow("""[ "backup-read" ]""")]
    [DataRow("[]")]
    [DataRow("\"backup-read\"")]
    public void RightsThatAnotherFileNarrows_AreRefused(string rights)
    {
        string directory = Escape(_directory.Create("a"));

        // As appsettings.json and appsettings.Production.json. .NET merges the lists by position, so the second one would not take the right to write away.
        GetProblems(
            $$"""{ "Backups": { "Areas": { "a": { "Directory": "{{directory}}", "Keys": [ { "Id": "n", "SecretHash": "{{Hash}}", "Rights": [ "backup-read", "backup-write" ] } ] } } } }""",
            $$"""{ "Backups": { "Areas": { "a": { "Keys": [ { "Id": "n", "Rights": {{rights}} } ] } } } }""")
            .ShouldHaveSingleItem().ShouldStartWith("Backups:Areas:a:Keys:0:Rights: Several sources of the configuration, such as files, have the list");
    }

    [TestMethod]
    public void RightsAndKeysThatAnotherFileReplaces_AreThoseOfIt()
    {
        string first = Keys(
            $$"""{ "Id": "n", "SecretHash": "{{Hash}}", "Rights": [ "backup-write" ] }, { "Id": "m", "SecretHash": "{{Hash}}", "Rights": [ "backup-read" ] }""");

        // As many entries as there are, or more, and a value alone.
        Read(first, Keys("""{ "Rights": [ "backup-read" ] }""")).Backups!.Areas["a"].Keys[0].Rights.ShouldBe(["backup-read"]);
        Read(first, Keys("""{ "Rights": [ "backup-read", "backup-write" ] }""")).Backups!.Areas["a"].Keys[0].Rights.Count.ShouldBe(2);
        Read(first, Keys("""{ "Id": "o" }""")).Backups!.Areas["a"].Keys.Select(k => k.Id).ShouldBe(["o", "m"]);
        Read(Keys(string.Empty), first).Backups!.Areas["a"].Keys.Count.ShouldBe(2);

        // A later file without keys does not take any away.
        GetProblems(first, Keys(string.Empty)).ShouldHaveSingleItem().ShouldStartWith("Backups:Areas:a:Keys: Several sources of the configuration");

        string Keys(string keys) => $$"""{ "Backups": { "Areas": { "a": { "Directory": "{{Escape(_directory.Create("a"))}}", "Keys": [ {{keys}} ] } } } }""";
    }

    // --- Helpers ---

    private static string Escape(string path) => path.Replace("\\", "\\\\");

    private static WebApplication Create(Dictionary<string, string?> settings, CapturedLogs logs, Action<WebApplicationBuilder>? configure)
    {
        return RemoteHost.Create([], builder => {
            settings["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace";
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Logging.AddFilter(null, LogLevel.Trace);
            builder.Logging.AddProvider(logs);
            configure?.Invoke(builder);
        });
    }

    private Dictionary<string, string?> Settings(RemoteServerKey key, string area = "a") => new() {
        [$"Backups:Areas:{area}:Directory"] = _directory.Create(area),
        [$"Backups:Areas:{area}:Keys:0:Id"] = key.Id,
        [$"Backups:Areas:{area}:Keys:0:SecretHash"] = key.SecretHash,
        [$"Backups:Areas:{area}:Keys:0:Rights:0"] = "backup-write",
    };

    private string Area(string area) =>
        $$"""{ "Backups": { "Areas": { "a": {{area.Insert(1, $" \"Directory\": \"{Escape(_directory.Create("k"))}\", ")}} } } }""";

    private static RemoteServerOptions Read(params string[] files)
    {
        var builder = new ConfigurationBuilder();

        foreach (string file in files)
            builder.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(file)));

        using var provider = new ServiceCollection().AddFulcrumFSRemoteServer(builder.Build()).BuildServiceProvider();
        return provider.GetRequiredService<IOptions<RemoteServerOptions>>().Value;
    }

    private static List<string> GetProblems(params string[] files) => [.. Should.Throw<OptionsValidationException>(() => Read(files)).Failures];

    internal static void CreateLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // A junction, which needs no permission.
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") {
            RedirectStandardOutput = true,
        })!;

        process.WaitForExit();
        process.ExitCode.ShouldBe(0);
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<bool> CanConnectAsync(int port)
    {
        using var client = new TcpClient();

        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task<(int Status, string Text)> SendRawAsync(WebApplication app, string path, string[] headers)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, new Uri(app.Urls.Single()).Port);
        var stream = client.GetStream();

        string request = $"GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n{string.Concat(headers.Select(h => h + "\r\n"))}\r\n";
        await stream.WriteAsync(Encoding.Latin1.GetBytes(request));

        var received = new MemoryStream();

        try
        {
            await stream.CopyToAsync(received);
        }
        catch (IOException)
        {
            // The server can close before it has read everything.
        }

        string text = Encoding.UTF8.GetString(received.ToArray());
        return (int.Parse(text.Split(' ')[1]), text);
    }
}
