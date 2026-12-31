using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FulcrumFS.Remote.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FulcrumFS.Remote;

// Written by the second verification of the fixes of slice N1. A test whose name begins with Defect fails until what it shows is fixed; the others hold.
[PrefixTestClass]
public sealed class N1SecondVerificationTests
{
    private readonly RemoteTestDirectory _directory = new();

    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    // --- The configuration of the server ---

    [TestMethod]
    public async Task EndpointsWithCertificates_AsTheDocumentationOfKestrelHasThem_AreAccepted_BesidePlainUrls()
    {
        const string Password = "test";

        using (var key = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllBytes(Path.Combine(_directory.Path.PathExport, "a.pfx"), certificate.Export(X509ContentType.Pfx, Password));
        }

        const string Certificate = $$"""{ "Path": "a.pfx", "Password": "{{Password}}" }""";

        WriteSettings($$"""
            , "urls": "http://*:5000", "http_ports": "8080",
              "Kestrel": {
                "Endpoints": {
                  "a": {
                    "Url": "https://*:5001", "Protocols": "Http1AndHttp2", "SslProtocols": [ "Tls12", "Tls13" ], "ClientCertificateMode": "AllowCertificate",
                    "Certificate": {{Certificate}}
                  },
                  "b": {
                    "Url": "https://*:5002",
                    "Sni": {
                      "a.example.org": { "Protocols": "Http1", "SslProtocols": [ "Tls13" ], "ClientCertificateMode": "NoCertificate", "Certificate": {{Certificate}} },
                      "*": { "Protocols": "Http1" }
                    }
                  },
                  "c": { "Url": "https://*:5003" }
                },
                "EndpointDefaults": { "Protocols": "Http1AndHttp2", "SslProtocols": [ "Tls12", "Tls13" ], "ClientCertificateMode": "NoCertificate" },
                "Certificates": { "Default": {{Certificate}} },
                "Limits": { "MaxConcurrentConnections": 100, "MaxConcurrentUpgradedConnections": 100, "Http3": { "MaxRequestHeaderFieldSize": 20000 } },
                "AddServerHeader": false, "AllowAlternateSchemes": false, "AllowHostHeaderOverride": false, "AllowResponseHeaderCompression": true,
                "AllowSynchronousIO": false, "DisableStringReuse": true
              }
            """);

        await using var app = Create();
    }

    [TestMethod]
    [DataRow("http://pipe:/fulcrumfs-test")]
    [DataRow("http://unix:SOCKET")]
    [DataRow("http://localhost:5000;http://unix:SOCKET")]
    public async Task APipeOrSocketOfTheMachine_IsAccepted(string urls)
    {
        WriteSettings();
        await using var app = Create("--urls", urls.Replace("SOCKET", OperatingSystem.IsWindows() ? "/C:/run/test.sock" : "/run/test.sock"));
    }

    // --- The log of refusals ---

    [TestMethod]
    public void ALogThatFails_DoesNotEndTheProcess()
    {
        // What a timer throws is not caught by anybody, which ends the process. A log can fail, such as an event log of Windows that is full.
        var time = new CapturedTimer();
        using var factory = new LoggerFactory([new FailingLog()]);
        using var counts = new RemoteRefusalCounts(time, factory.CreateLogger<RemoteServerGate>());

        counts.Add(null, RemoteKeyRefusal.Missing, null).ShouldBeTrue();
        counts.Add(null, RemoteKeyRefusal.Missing, null).ShouldBeFalse();

        Should.NotThrow(() => time.Callback!(null));
    }

    // --- Directories ---

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ANameWithATilde_InADirectoryThatCannotBeRead_IsKept()
    {
        string parent = _directory.Create("outer/parent").TrimEnd('\\');
        string area = _directory.Create("outer/parent/area~1").TrimEnd('\\');
        string outer = Path.GetDirectoryName(parent)!;
        string user = $"{Environment.UserDomainName}\\{Environment.UserName}";

        Run($"\"{area}\" /inheritance:r /grant \"{user}:(OI)(CI)F\"");
        Run($"\"{parent}\" /deny \"{user}:(RD,RA,REA)\"");
        Run($"\"{outer}\" /deny \"{user}:(RD)\"");

        try
        {
            // A process that has the backup privilege reads a directory all the same, and then there is nothing to say.
            if (CanList(parent))
                throw new AssertInconclusiveException("This process can still read a directory after the access to it is denied.");

            var logs = new CapturedLogs();
            var options = new RemoteServerOptions { Backups = new() };
            options.Backups.Areas["a"] = new() { Directory = area };
            var validator = new RemoteServerOptionsValidator(new LoggerFactory([logs]).CreateLogger<RemoteServerOptionsValidator>());

            (validator.Validate(null, options).Failures ?? []).ShouldBeEmpty();

            foreach (var entry in logs.Entries)
                TestContext.WriteLine(entry.Text);

            logs.Entries.ShouldNotBeEmpty();

            // The same directory twice is still seen.
            options.Backups.Areas["b"] = new() { Directory = area.ToUpperInvariant() };
            (validator.Validate(null, options).Failures ?? []).ShouldNotBeEmpty();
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
            using var process = Process.Start(new ProcessStartInfo("icacls.exe", arguments) { RedirectStandardOutput = true })!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.ShouldBe(0);
        }
    }

    // --- Helpers ---

    private void WriteSettings(string other = "")
    {
        string directory = _directory.Create("area").Replace("\\", "\\\\");

        File.WriteAllText(
            Path.Combine(_directory.Path.PathExport, "appsettings.json"),
            $$"""{ "Backups": { "Areas": { "a": { "Directory": "{{directory}}" } } }{{other}} }""");
    }

    private WebApplication Create(params string[] args) =>
        RemoteHost.Create(["--contentRoot", _directory.Path.PathExport, .. args], b => b.Logging.ClearProviders());

    private sealed class CapturedTimer : TimeProvider, ITimer
    {
        public TimerCallback? Callback { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Callback = callback;
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => default;
    }

    private sealed class FailingLog : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new IOException("The log is full.");

        public void Dispose()
        {
        }
    }
}
