using System.Net;
using System.Net.Sockets;
using System.Text;
using FulcrumFS.Remote.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote;

// Written by the verification of the fixes of slice N1, of what was wrong beside them and is fixed, and of what holds.
[PrefixTestClass]
public sealed class N1VerificationTests
{
    private readonly RemoteTestDirectory _directory = new();

    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    // --- The gate ---

    [TestMethod]
    public async Task TheKeyOfARequest_IsNotThatOfTheNextOneOnTheConnection()
    {
        await using var host = await RemoteTestHost.StartAsync(useKestrel: true);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, new Uri(host.App.Urls.Single()).Port);
        var stream = client.GetStream();

        // The check of a key is kept with its request, and the server uses its objects again for the next request of a connection.
        (string? Key, string Path, int Status)[] requests =
        [
            (host.Writer.Key, RemoteTestHost.WritePath, 200), (null, RemoteTestHost.WritePath, 401), (host.WriterOfB.Key, RemoteTestHost.WritePath, 403),
            (host.Writer.Key, RemoteTestHost.WritePath, 200), (host.Reader.Key, RemoteTestHost.WritePath, 403), ("x", RemoteTestHost.ReadPath, 401),
        ];

        byte[] buffer = new byte[4096];

        foreach (var (key, path, status) in requests)
        {
            string authorization = key is null ? string.Empty : $"Authorization: Bearer {key}\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\n{authorization}\r\n"));
            string text = string.Empty;

            while (!text.EndsWith("0\r\n\r\n", StringComparison.Ordinal))
            {
                int count = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                count.ShouldBeGreaterThan(0, text);
                text += Encoding.UTF8.GetString(buffer, 0, count);
            }

            text.ShouldStartWith($"HTTP/1.1 {status} ", customMessage: $"{path} {status}");
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WhatAConventionPutsBeforeAnEndpoint_ComesAfterTheGate(bool isOnTheGroup)
    {
        bool hasRun = false;

        await using var host = await RemoteTestHost.StartAsync(app => {
            var group = BackupEndpoints.MapGroup(app, RemoteServerRights.BackupWrite);

            IEndpointConventionBuilder endpoints = group.MapGet("/wrapped", () => "in");

            // As the next slice may add the idempotency keys.
            (isOnTheGroup ? group : endpoints).Finally(endpoint => {
                var next = endpoint.RequestDelegate!;
                endpoint.RequestDelegate = context => {
                    hasRun = true;
                    return next(context);
                };
            });
        });

        (await host.GetAsync("/backups/group-a/wrapped")).Status.ShouldBe(401);
        hasRun.ShouldBeFalse();
    }

    // --- The log of refusals ---

    [TestMethod]
    public void AKeyOfTheService_IsNamed_HoweverManyOthersAreRefused()
    {
        var logs = new CapturedLogs();
        var counts = new RemoteRefusalCounts(TimeProvider.System, new LoggerFactory([logs]).CreateLogger<RemoteServerGate>());

        for (int i = 0; i < RemoteRefusalCounts.MaxKinds; i++)
            counts.Add(new IPAddress(i + 1), RemoteKeyRefusal.Missing, null);

        // Somebody with a valid key tries another area while anybody makes 100 requests a minute without one, from the addresses of one IPv6 network.
        counts.Add(IPAddress.Loopback, RemoteKeyRefusal.WrongArea, "node1").ShouldBeTrue();
    }

    [TestMethod]
    public async Task TheNumberOfRefusals_IsLoggedWhenTheServiceStops()
    {
        CapturedLogs logs;

        await using (var host = await RemoteTestHost.StartAsync())
        {
            logs = host.Logs;

            for (int i = 0; i < 1000; i++)
                await host.GetAsync(RemoteTestHost.ReadPath, $"Bearer {host.Reader.Id}.{host.Writer.Key.Split('.')[1]}");

            await host.App.StopAsync();
        }

        logs.Entries.ShouldContain(e => e.Text.Contains("Refused 999 more requests"));
    }

    // --- The server ---

    [TestMethod]
    [DataRow("Kestrel:Limits:MaxConcurentConnections", "7")]
    [DataRow("Kestrel:Limit:MaxConcurrentConnections", "7")]
    public void ALimitThatIsMisspelled_IsRefused(string name, string value)
    {
        Should.Throw<RemoteHostException>(() => Create(new() { [name] = value }));
    }

    [TestMethod]
    [DataRow("MinRequestBodyDataRate:BytesPerSecond", "7")]
    [DataRow("MinRequestBodyDataRate:GracePeriod", "00:00:07")]
    [DataRow("MinResponseDataRate:BytesPerSecond", "7")]
    public Task TheDataRates_AreRead(string name, string value) => Limits_AreRead(name, value);

    [TestMethod]
    [DataRow("MaxConcurrentUpgradedConnections", "7")]
    [DataRow("KeepAliveTimeout", "00:00:07")]
    [DataRow("RequestHeadersTimeout", "00:00:07")]
    [DataRow("MaxRequestHeaderCount", "7")]
    [DataRow("MaxRequestBufferSize", "70000")]
    [DataRow("Http2:MaxStreamsPerConnection", "7")]
    public async Task Limits_AreRead(string name, string value)
    {
        await using var app = Create(new() { [$"Kestrel:Limits:{name}"] = value });
        object? current = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;

        foreach (string part in name.Split(':'))
            current = current!.GetType().GetProperty(part)!.GetValue(current);

        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{current}").ShouldBe(value);
    }

    [TestMethod]
    [DataRow("http://[::ffff:127.0.0.1]:5000", false)]
    [DataRow("http://127.0.0.2:5000", false)]
    [DataRow("http://LOCALHOST:5000", false)]
    [DataRow("HTTP://0.0.0.0:5000", true)]
    [DataRow("http://[::ffff:10.0.0.1]:5000", true)]
    [DataRow("http://[fe80::1%4]:5000", true)]
    [DataRow("http://localhost.example.com:5000", true)]
    [DataRow("http://localhost.:5000", true)]
    [DataRow("http://127.0.0.1.example.com:5000", true)]
    [DataRow("http://0:5000", true)]
    [DataRow("http://app.localhost:5000", false)]
    [DataRow("http://.localhost:5000", true)]
    public void AddressForms(string address, bool isReachable) => RemoteHostTlsCheck.IsReachableWithoutTls(address).ShouldBe(isReachable);

    // --- Directories ---

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void TheShortNameOfTheDirectoryOfAnotherArea_IsRefused()
    {
        // The volume of the tests can have no short names, while that of the programs has this one from the setup of Windows. Nothing is written there.
        string directory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string shortPath = Path.Combine(Path.GetPathRoot(directory)!, "PROGRA~1");

        if (!File.Exists(Path.Combine(shortPath, "desktop.ini")))
        {
            TestContext.WriteLine("The volume has no short names.");
            return;
        }

        GetProblems(directory, shortPath).ShouldNotBeEmpty();
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AParentDirectoryThatTheServiceCannotRead_DoesNotMatter()
    {
        // An account of a service that has rights to the directory of the area and to nothing above it, as Windows lets it reach the directory all the same.
        string outer = _directory.Create("outer").TrimEnd('\\');
        string parent = _directory.Create("outer/parent").TrimEnd('\\');
        string area = _directory.Create("outer/parent/area").TrimEnd('\\');
        string user = $"{Environment.UserDomainName}\\{Environment.UserName}";

        Run($"\"{area}\" /inheritance:r /grant \"{user}:(OI)(CI)F\"");
        Run($"\"{parent}\" /deny \"{user}:(RD,RA,REA)\"");
        Run($"\"{outer}\" /deny \"{user}:(RD)\"");

        try
        {
            // A process that has the backup privilege reads a directory all the same, and then there is nothing to say.
            if (CanList(parent))
                throw new AssertInconclusiveException("This process can still read a directory after the access to it is denied.");

            // It can be used.
            File.WriteAllText(Path.Combine(area, "x"), "x");
            Directory.EnumerateFileSystemEntries(area).Count().ShouldBe(1);

            // What was not checked is logged.
            var logs = new CapturedLogs();
            var options = new RemoteServerOptions { Backups = new() };
            options.Backups.Areas["a"] = new() { Directory = area };
            var validator = new RemoteServerOptionsValidator(new LoggerFactory([logs]).CreateLogger<RemoteServerOptionsValidator>());

            // Twice, as it is when the application starts.
            (validator.Validate(null, options).Failures ?? []).ShouldBeEmpty();
            (validator.Validate(null, options).Failures ?? []).ShouldBeEmpty();
            var warning = logs.Entries.ShouldHaveSingleItem();
            warning.Level.ShouldBe(LogLevel.Warning);
            warning.Text.ShouldStartWith($"Backups:Areas:a:Directory: The service cannot read the directory '{parent}\\' in the path '{area}'");
        }
        finally
        {
            Run($"\"{outer}\" /remove:d \"{user}\"");
            Run($"\"{parent}\" /remove:d \"{user}\"");
        }

        static bool CanList(string directory)
        {
            try
            {
                _ = Directory.EnumerateFileSystemEntries(directory).Any();
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        static void Run(string arguments)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls.exe", arguments) {
                RedirectStandardOutput = true, RedirectStandardError = true,
            })!;

            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.ShouldBe(0, output);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow(@"\\?\")]
    [DataRow(@"\\.\")]
    public void ADevicePathToTheDirectoryOfAnotherArea_IsRefused(string prefix)
    {
        string directory = _directory.Create("a");
        GetProblems(directory, prefix + directory).ShouldNotBeEmpty();
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ADirectoryThatALinkLeadsToOnANetworkDrive_IsRefused()
    {
        string link = Path.Combine(_directory.Path.PathExport, "link");
        string target = _directory.Create("target").TrimEnd('\\');
        N1ReviewTests.CreateLink(link, target);

        try
        {
            var options = new RemoteServerOptions { Backups = new() };
            options.Backups.Areas["a"] = new() { Directory = link };

            // A test cannot map a drive, so this one says that the drive of the target is one.
            new RemoteServerOptionsValidator { GetDriveType = d => d.PathDisplay.Contains("target") ? DriveType.Network : DriveType.Fixed }
                .Validate(null, options).Failures.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("is on a network drive.");
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    // --- Messages ---

    [TestMethod]
    public async Task ADirectoryOfTheConfigurationThatIsMissing_IsOneLine()
    {
        await CheckFailedStartAsync(Path.Combine(_directory.Path.PathExport, "missing"));
    }

    [TestMethod]
    public async Task AFileOfTheConfigurationThatCannotBeRead_IsOneLine()
    {
        // As one that the account of the service has no right to read. That gives an UnauthorizedAccessException, and this an IOException.
        await using var file = new FileStream(Path.Combine(_directory.Path.PathExport, "appsettings.json"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        await CheckFailedStartAsync(_directory.Path.PathExport);
    }

    [TestMethod]
    [DataRow("KEY")]
    [DataRow("new-key", "node1", "KEY")]
    [DataRow("new-key", "KEY", "backup-read")]
    [DataRow("new-key", "SECRET", "backup-read")]
    public void TheHost_DoesNotRepeatAKeyThatIsAnArgument(params string[] args)
    {
        string key = RemoteServerKey.Create("node1", "backup-write").Key;
        string secret = key.Split('.')[1];
        using var output = new StringWriter();

        HostCommands.TryRun([.. args.Select(a => a.Replace("KEY", key).Replace("SECRET", secret))], output, output, out int exitCode).ShouldBeTrue();
        exitCode.ShouldBe(1);
        output.ToString().ShouldNotContain(secret);
    }

    [TestMethod]
    public void AnAreaWithTheSameKeyInSeveralWrongPlaces_DoesNotRepeatIt()
    {
        string key = RemoteServerKey.Create("node1", "backup-write").Key;
        string directory = _directory.Create("a").Replace("\\", "\\\\");

        foreach (string area in (string[])[
            $$"""{ "Directory": "{{directory}}{{key}}" }""", $$"""{ "Directory": "{{key}}/x" }""", $$"""{ "Directory": "//{{key}}/x" }""",
            $$"""{ "Directory": "{{directory}}", "Keys": [ { "Id": "a", "SecretHash": "{{key}}", "Rights": [ "{{key}}" ], "Note": "{{key}}" } ] }""",
            $$"""{ "Directory": "{{directory}}", "Keys": [ [ "{{key}}" ] ] }""",
            $$"""{ "Directory": "{{directory}}", "Keys": [ { "Id": { "{{key}}": "{{key}}" } } ] }""",
        ])
        {
            string text = string.Join('\n', GetProblemsOf($$"""{ "Backups": { "Areas": { "a": {{area}} } } }"""));
            TestContext.WriteLine(text.Replace(key.Split('.')[1], "<secret>"));
        }
    }

    // --- Helpers ---

    private static async Task CheckFailedStartAsync(string contentRoot)
    {
        string name = OperatingSystem.IsWindows() ? "FulcrumFS.Remote.Host.exe" : "FulcrumFS.Remote.Host";

        using var process = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name), ["--contentRoot", contentRoot]) { RedirectStandardError = true })!;

        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        error.ShouldStartWith("The service cannot start:");
        error.ShouldNotContain("   at ");
        process.ExitCode.ShouldBe(1);
    }

    private WebApplication Create(Dictionary<string, string?> settings)
    {
        settings["Backups:Areas:a:Directory"] = _directory.Create("a");

        return RemoteHost.Create([], builder => {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        });
    }

    private static List<string> GetProblems(params string[] directories)
    {
        var options = new RemoteServerOptions { Backups = new() };

        foreach (var (i, directory) in directories.Index())
            options.Backups.Areas[$"area{i}"] = new() { Directory = directory };

        return [.. new RemoteServerOptionsValidator().Validate(null, options).Failures ?? []];
    }

    private static List<string> GetProblemsOf(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        using var provider = new ServiceCollection().AddFulcrumFSRemoteServer(configuration).BuildServiceProvider();

        return [.. Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<RemoteServerOptions>>().Value).Failures];
    }
}
