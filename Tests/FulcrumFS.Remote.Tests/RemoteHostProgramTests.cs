using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FulcrumFS.Remote.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote;

// The host program as a process of its own, with an appsettings.json of the test: how it starts, and what an operator is told when it cannot. And that it reads
// its configuration once.
[PrefixTestClass]
public sealed class RemoteHostProgramTests
{
    private readonly RemoteTestDirectory _directory = new();

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    [TestMethod]
    public async Task Program_Starts_AndListensOnTheLoopbackAddress()
    {
        WriteSettings(Area("a"));
        using var process = Start("--urls", "http://127.0.0.1:0");

        try
        {
            string output = string.Empty;

            while (!output.Contains("Application started") && await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1)) is { } line)
                output += line + "\n";

            output.ShouldContain("Now listening on: http://127.0.0.1:");
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    [TestMethod]
    public async Task ConfigurationThatIsNotValid_IsListed()
    {
        WriteSettings(""" "a": { "Directory": "x" }, "b": {} """);
        string[] lines = await FailAsync();

        lines.Length.ShouldBe(4);
        lines[1].ShouldStartWith("- Backups:Areas:a:Directory: The value is not a valid absolute path");
        lines[2].ShouldBe("- Backups:Areas:b:Directory: The directory is not set.");
        lines[3].ShouldStartWith("The file appsettings.json is read from the current directory");
    }

    [TestMethod]
    [DataRow("{ \"Backups\": \n  { \"Areas\" { } }", "line 2, position 13")]
    [DataRow("{ \"Backups\": \n  node1.the-secret", "line 2, position 4")]
    [DataRow("", "line 1, position 1")]
    public async Task JsonThatIsNotValid_IsOneLine_WithoutAnyOfIt(string json, string place)
    {
        File.WriteAllText(SettingsPath, json);
        string[] lines = await FailAsync();

        lines.Length.ShouldBe(3);
        lines[1].ShouldStartWith("- Failed to load configuration from file '");
        lines[1].ShouldEndWith($"appsettings.json'. It is not valid JSON at {place}.");
        lines[1].ShouldNotContain("node1");
    }

    [TestMethod]
    public async Task AreasWhoseNamesDifferInCase_AreOneLine()
    {
        WriteSettings($"{Area("group-a")}, {Area("Group-A")}");
        string[] lines = await FailAsync();

        lines.Length.ShouldBe(3);
        lines[1].ShouldEndWith("A duplicate key 'Backups:Areas:Group-A:Directory' was found. The case of a name does not matter.");
    }

    [TestMethod]
    [DataRow("""{ "Certificates": { "Default": { "Path": "missing.pfx" } } }""", "Kestrel:Certificates:Default:Path: The file 'missing.pfx' of a certificate")]
    [DataRow(
        """{ "Endpoints": { "a": { "Url": "https://127.0.0.1:0", "Certificate": { "Path": "appsettings.json", "KeyPath": "missing.key" } } } }""",
        "Kestrel:Endpoints:a:Certificate:KeyPath: The file 'missing.key' of a certificate")]
    [DataRow(
        """{ "Endpoints": { "a": { "Url": "https://127.0.0.1:0", "Certificate": { "Path": "appsettings.json" } } } }""", "The section 'Kestrel' is not valid: ")]
    [DataRow("""{ "Endpoints": { "a": { } } }""", "The section 'Kestrel' is not valid: ")]
    [DataRow("""{ "Limits": { "MaxConcurrentConnections": "many" } }""", "The section 'Kestrel' is not valid: ")]
    public async Task ServerThatIsNotConfiguredRight_IsOneLine(string kestrel, string expected)
    {
        WriteSettings(Area("a"), $", \"Kestrel\": {kestrel}");
        string[] lines = await FailAsync();

        lines.Length.ShouldBe(3);
        lines[1].ShouldStartWith($"- {expected}");
    }

    [TestMethod]
    public async Task AnAddressThatIsInUse_IsALineAtTheEnd()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        WriteSettings(Area("a"));

        // The web server logs it as an error before.
        string[] lines = await FailAsync(isLogged: true, "--urls", $"http://{listener.LocalEndpoint}");
        lines.Length.ShouldBe(3);
        lines[1].ShouldBe($"- Failed to bind to address http://{listener.LocalEndpoint}: address already in use.");
    }

    [TestMethod]
    public async Task AnArgumentThatIsNoSetting_IsOneLine_WithoutTheArgument()
    {
        WriteSettings(Area("a"));
        string[] lines = await FailAsync(isLogged: false, "-x=the-secret");
        lines.Length.ShouldBe(3);
        lines[1].ShouldBe("- An argument is not a setting. The forms are --name value and --name=value.");
    }

    [TestMethod]
    [DataRow("Production")]
    [DataRow("Development")]
    public async Task NoFileOfTheConfiguration_IsWatched(string environment)
    {
        WriteSettings(Area("a"));

        // An argument without a value at the end does not take the place of the setting.
        await using var app = RemoteHost.Create(["--contentRoot", _directory.Path.PathExport, "--environment", environment, "--AllowWithoutTls"],
            builder => builder.Logging.ClearProviders());

        var sources = ((IConfigurationBuilder)app.Configuration).Sources.OfType<FileConfigurationSource>().ToList();
        sources.Select(s => s.Path).ShouldContain("appsettings.json");
        sources.Select(s => s.Path).ShouldContain($"appsettings.{environment}.json");
        sources.ShouldAllBe(s => !s.ReloadOnChange);
        app.Configuration["Backups:Areas:a:Directory"].ShouldNotBeNull();
    }

    // --- The addresses and the limits of the server. An application that is created does not listen yet. ---

    [TestMethod]
    [DataRow("--urls http://0.0.0.0:5001", "http://0.0.0.0:5001")]
    [DataRow("--urls http://[::]:5001", "http://[::]:5001")]
    [DataRow("--urls http://localhost:5000;http://backup.example.com:5001;https://*:5002", "http://backup.example.com:5001")]
    [DataRow("--http_ports 5001;5002", "http://*:5001' and 'http://*:5002")]
    [DataRow("--Kestrel:Endpoints:a:Url http://*:5001", "http://*:5001")]
    [DataRow("--Kestrel:Endpoints:a:Url http://*:5001 --urls http://localhost:5000", "http://*:5001")]
    [DataRow("--Kestrel:Endpoints:a:Url http://localhost:5000 --urls http://*:5001 --preferHostingUrls true", "http://*:5001")]
    [DataRow("env ASPNETCORE_URLS http://+:5001", "http://+:5001")]
    [DataRow("env ASPNETCORE_HTTP_PORTS 5001", "http://*:5001")]
    [DataRow("env DOTNET_URLS http://10.0.0.1:5001", "http://10.0.0.1:5001")]
    [DoNotParallelize]
    public void AnAddressWithoutTls_IsRefusedBeforeTheServerListens(string settings, string expected)
    {
        Should.Throw<RemoteHostException>(() => CreateWith(settings)).Message.ShouldContain($"at '{expected}' without TLS");
        CreateWith(settings, "--AllowWithoutTls", "true");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("--urls http://localhost:5000;http://127.0.0.1:5001;http://[::1]:5002")]
    [DataRow("--urls https://*:5001")]
    [DataRow("--https_ports 5001")]
    [DataRow("--Kestrel:Endpoints:a:Url http://localhost:5000 --urls http://*:5001")]
    [DataRow("--Kestrel:Endpoints:a:Url http://localhost:5000 --http_ports 5001")]
    [DataRow("--Kestrel:Endpoints:a:Url http://*:5001 --urls http://localhost:5000 --preferHostingUrls 1")]
    [DataRow("--urls http://localhost:5000 --http_ports 5001")]
    public void AnAddressThatNoOtherMachineReaches_OrThatTheServerDoesNotUse_IsNotRefused(string settings) => CreateWith(settings);

    [TestMethod]
    [DataRow("--urls nothing", "The address 'nothing' is not valid")]
    [DataRow("--Kestrel:Limits:MinRequestBodyDataRate:Bytes 7", "Bytes")]
    [DataRow("--Kestrel:Limits:MinRequestBodyDataRate:BytesPerSecond 0", "The section 'Kestrel' is not valid: ")]
    [DataRow("--Kestrel:Limits:MinRequestBodyDataRate 7", "The section 'Kestrel' is not valid: ")]
    [DataRow("--Kestrel:Limits:Http2:MaxStreams 7", "MaxStreams")]
    [DataRow("--Kestrel:Limits:MaxRequestBodySize=", "The value of 'Kestrel:Limits:MaxRequestBodySize' is empty.")]
    [DataRow("--Kestrel:Endpoint:a:Url http://localhost:5000", "There is no setting 'Kestrel:Endpoint'.")]
    public void AServerSettingThatIsWrong_IsRefused(string settings, string expected) =>
        Should.Throw<RemoteHostException>(() => CreateWith(settings)).Message.ShouldContain(expected);

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    public void ADataRateWithoutAnyValue_IsRefused(string rate)
    {
        WriteSettings(Area("a"), $$""", "Kestrel": { "Limits": { "MinRequestBodyDataRate": {{rate}} } }""");

        Should.Throw<RemoteHostException>(() => CreateWith(string.Empty)).Message
            .ShouldBe("The section 'Kestrel' is not valid: 'Kestrel:Limits:MinRequestBodyDataRate' has neither BytesPerSecond nor GracePeriod.");
    }

    [TestMethod]
    public async Task WhatTheServerReads_IsNotRefused()
    {
        WriteSettings(Area("a"), """
            , "Kestrel": {
                "Endpoints": { "a": { "Url": "http://localhost:5000" } }, "EndpointDefaults": { "Protocols": "Http1" }, "Certificates": {},
                "AddServerHeader": false, "allowSynchronousIO": true,
                "Limits": { "MaxRequestBodySize": null, "MinResponseDataRate": { "BytesPerSecond": 100 }, "Http2": { "MaxFrameSize": 20000 } }
              }
            """);

        await using var app = CreateWith(string.Empty);
        var options = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;

        (options.AddServerHeader, options.AllowSynchronousIO).ShouldBe((false, true));
        (options.Limits.MaxRequestBodySize, options.Limits.Http2.MaxFrameSize).ShouldBe((null, 20000));

        // The other half of a rate keeps its default.
        var rate = options.Limits.MinResponseDataRate.ShouldNotBeNull();
        (rate.BytesPerSecond, rate.GracePeriod).ShouldBe((100, new KestrelServerLimits().MinResponseDataRate!.GracePeriod));
    }

    // --- Helpers ---

    // Creates the application, with settings that are arguments or, after the word env, a variable of the environment.
    private WebApplication CreateWith(string settings, params string[] moreArgs)
    {
        if (!File.Exists(SettingsPath))
            WriteSettings(Area("a"));

        string[] args = settings.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] rootArgs = ["--contentRoot", _directory.Path.PathExport];

        if (args is not ["env", var name, var value])
            return RemoteHost.Create([.. rootArgs, .. args, .. moreArgs], b => b.Logging.ClearProviders());

        try
        {
            Environment.SetEnvironmentVariable(name, value);
            return RemoteHost.Create([.. rootArgs, .. moreArgs], b => b.Logging.ClearProviders());
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    private string SettingsPath => Path.Combine(_directory.Path.PathExport, "appsettings.json");

    private string Area(string name) => $$""" "{{name}}": { "Directory": "{{_directory.Create("area").Replace("\\", "\\\\")}}" } """;

    private void WriteSettings(string areas, string other = "") => File.WriteAllText(SettingsPath, $$"""{ "Backups": { "Areas": { {{areas}} } }{{other}} }""");

    private Process Start(params string[] args)
    {
        string name = OperatingSystem.IsWindows() ? "FulcrumFS.Remote.Host.exe" : "FulcrumFS.Remote.Host";

        // Not in the directory as its current one, which Windows can hold for a moment after the process has ended.
        return Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name), ["--contentRoot", _directory.Path.PathExport, .. args]) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
    }

    private Task<string[]> FailAsync() => FailAsync(isLogged: false);

    // Runs the program, which is to fail, and returns what it writes for the operator.
    private async Task<string[]> FailAsync(bool isLogged, params string[] args)
    {
        using var process = Start(args);

        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));

            process.ExitCode.ShouldBe(1, await error);
            (await output).Contains("   at ").ShouldBe(isLogged, await output);

            string[] lines = (await error).ReplaceLineEndings("\n").TrimEnd().Split('\n');
            lines[0].ShouldBe("The service cannot start:");

            return lines;
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
    }
}
