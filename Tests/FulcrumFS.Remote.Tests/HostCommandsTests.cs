using System.Text.Json;
using FulcrumFS.Remote.Host;
using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote;

// The commands of the host program.
[PrefixTestClass]
public sealed class HostCommandsTests
{
    [TestMethod]
    public void NewKey_PrintsAKeyThatTheServiceTakes_WithTheEntryThatItPrints()
    {
        var (exitCode, output, error) = Run("new-key", "Node1", "backup-write");
        (exitCode, error).ShouldBe((0, string.Empty));

        string[] lines = output.Split(Environment.NewLine);
        string key = lines.Single(l => l.StartsWith("node1.", StringComparison.Ordinal));
        string entry = lines.Single(l => l.StartsWith('{'));

        // The secret is in the line for the client alone.
        output.Split(key["node1.".Length..]).Length.ShouldBe(2);

        var options = new RemoteServerOptions { Backups = new() };
        options.Backups.Areas["a"] = new() { Keys = { ReadEntry(entry) } };

        new RemoteServerKeys(Options.Create(options)).TryAuthenticate($"Bearer {key}", out var found, out _, out _).ShouldBeTrue();
        (found.Id, found.Rights).ShouldBe(("node1", RemoteServerRights.BackupRead | RemoteServerRights.BackupWrite));
    }

    [TestMethod]
    [DataRow(new[] { "new-key" }, "The ID of the key is missing.")]
    [DataRow(new[] { "new-key", "a.b", "backup-read" }, "The ID of the key can contain only")]
    [DataRow(new[] { "new-key", "a" }, "The rights of the key are not valid: there are none.")]
    [DataRow(new[] { "new-key", "a", "backup-reed" }, "The rights of the key are not valid: number 1 is not one of 'backup-read' and 'backup-write'.")]
    [DataRow(new[] { "newkey", "a", "backup-read" }, "There is no command with the name that was given.")]
    public void WrongCommands_FailAndSayWhy(string[] args, string expected)
    {
        var (exitCode, output, error) = Run(args);

        (exitCode, output).ShouldBe((1, string.Empty));
        error.ShouldStartWith(expected);
    }

    [TestMethod]
    [DataRow("help")]
    [DataRow("--help")]
    [DataRow("-h")]
    public void Help_ListsTheCommands(string arg)
    {
        var (exitCode, output, error) = Run(arg);

        (exitCode, error).ShouldBe((0, string.Empty));
        output.ShouldContain("new-key <id> <right>...");
    }

    [TestMethod]
    [DataRow(new string[0])]
    [DataRow(new[] { "--urls", "http://127.0.0.1:5001" })]
    [DataRow(new[] { "--urls=http://127.0.0.1:5001" })]
    [DataRow(new[] { "/urls", "http://127.0.0.1:5001" })]
    [DataRow(new[] { "urls=http://127.0.0.1:5001" })]
    public void Settings_AreNoCommand(string[] args)
    {
        HostCommands.TryRun(args, TextWriter.Null, TextWriter.Null, out int exitCode).ShouldBeFalse();
        exitCode.ShouldBe(0);
    }

    private static RemoteServerKeyOptions ReadEntry(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var options = new RemoteServerKeyOptions { Id = root.GetProperty("Id").GetString(), SecretHash = root.GetProperty("SecretHash").GetString() };

        foreach (var right in root.GetProperty("Rights").EnumerateArray())
            options.Rights.Add(right.GetString()!);

        return options;
    }

    private static (int ExitCode, string Output, string Error) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        HostCommands.TryRun(args, output, error, out int exitCode).ShouldBeTrue();
        return (exitCode, output.ToString(), error.ToString());
    }
}
