using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote;

// The configuration of the service, read from JSON as the host program reads it: what is accepted, and each thing that keeps the service from starting, with the
// place of the problem in its message.
[PrefixTestClass]
public sealed class RemoteServerOptionsTests
{
    private const string Hash = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789ABCDEF";

    private readonly RemoteTestDirectory _directory = new();

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    // --- What is accepted ---

    [TestMethod]
    public void Configuration_IsRead()
    {
        var options = Read($$"""
            {
              "Logging": { "Other": "section" },
              "Backups": {
                "Areas": {
                  "group-a": {
                    "Directory": {{Dir("a")}},
                    "MinimumRetention": null,
                    "Keys": [
                      { "Id": "node1", "SecretHash": "{{Hash}}", "Rights": [ "backup-write" ] },
                      { "Id": "node_2", "SecretHash": "{{Hash}}", "Rights": [ "backup-read", "backup-write" ] }
                    ]
                  },
                  "GROUP_B": { "Directory": {{Dir("b")}} }
                }
              }
            }
            """);

        options.Repositories.ShouldBeNull();

        var areas = options.Backups.ShouldNotBeNull().Areas;
        areas.Keys.ShouldBe(["group-a", "GROUP_B"], ignoreOrder: true);

        var a = areas["Group-A"];
        a.Keys.Select(k => (k.Id, k.SecretHash, string.Join(",", k.Rights))).ShouldBe([("node1", Hash, "backup-write"), ("node_2", Hash, "backup-read,backup-write")]);

        areas["group_b"].Keys.ShouldBeEmpty();

        foreach (var area in areas.Values)
            (area.MinimumRetention, area.QuotaBytes).ShouldBe((null, null));
    }

    [TestMethod]
    public void Areas_CanBeBesideEachOther_WithNamesThatBeginAlike()
    {
        Read(Areas($$""" "a": { "Directory": {{Dir("x")}} }, "b": { "Directory": {{Dir("x1")}} } """)).Backups!.Areas.Count.ShouldBe(2);
    }

    [TestMethod]
    public void SetInCode_IsCheckedToo()
    {
        var services = new ServiceCollection().AddFulcrumFSRemoteServer(o => {
            o.Backups = new();
            o.Backups.Areas["a"] = new() { Directory = "relative" };
        });

        using var provider = services.BuildServiceProvider();

        // By what the host calls when it starts.
        Should.Throw<OptionsValidationException>(provider.GetRequiredService<IStartupValidator>().Validate)
            .Failures.Single().ShouldStartWith("Backups:Areas:a:Directory: ");
    }

    // --- Roles ---

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{ "Backup": { "Areas": {} } }""")]
    public void NoRole_IsRefused(string json) => GetProblems(json).ShouldBe(["The service has no role: the configuration has no section 'Backups'."]);

    [TestMethod]
    public void Repositories_AreRefused_AndTheSectionIsChecked()
    {
        const string NotAvailable = "Repositories: Serving repositories is not available in this version. Remove the section.";

        GetProblems($$"""{ "Repositories": { "Directory": {{Dir("r")}} } }""").ShouldBe([NotAvailable]);
        GetProblems($$"""{ "Repositories": { "Directory": {{Dir("r")}}, "Unknown": 1 } }""").ShouldBe([NotAvailable]);
        GetProblems("""{ "Repositories": { "Directory": "relative" } }""").ShouldMatch(NotAvailable, "Repositories:Directory: The value is not a valid");

        // Also beside a role that is there.
        GetProblems($$"""{ "Repositories": { "Directory": {{Dir("r")}} }, "Backups": { "Areas": { "a": { "Directory": {{Dir("r")}} } } } }""")
            .ShouldMatch(NotAvailable, "Backups:Areas:a:Directory: ");
    }

    [TestMethod]
    public void Backups_WithoutAreas_AreRefused()
    {
        GetProblems("""{ "Backups": { "Areas": {} } }""").ShouldMatch("Backups:Areas: There are no areas.");
    }

    // --- Names, limits and what cannot be read ---

    [TestMethod]
    [DataRow("a.b", "can contain only ASCII letters, digits, hyphens and underscores")]
    [DataRow("a b", "can contain only ASCII letters, digits, hyphens and underscores")]
    [DataRow("a/b", "can contain only ASCII letters, digits, hyphens and underscores")]
    [DataRow("\u00e9", "can contain only ASCII letters, digits, hyphens and underscores")]
    [DataRow("a23456789b123456789c123456789d123456789e123456789f123456789g12345", "can have at most 64 characters, and this one has 65")]
    public void Names_ThatAreNotValid_AreRefused(string name, string problem)
    {
        GetProblems(Areas($$""" "{{name}}": { "Directory": {{Dir("a")}} } """))
            .ShouldBe([$"Backups:Areas:(not shown): The name of an area {problem}."]);
        GetProblems(Key(name, Hash, "\"backup-read\"")).ShouldBe([$"Backups:Areas:a:Keys:0:Id: The ID of a key {problem}."]);
    }

    [TestMethod]
    public void Limits_AreRefused_WhateverTheirValue()
    {
        const string NoRetention = "Backups:Areas:a:MinimumRetention: A minimum retention is not available in this version. Remove the setting.";
        const string NoQuota = "Backups:Areas:a:QuotaBytes: A quota is not available in this version. Remove the setting.";

        GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "MinimumRetention": "30.00:00:00" } """)).ShouldBe([NoRetention]);
        GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "QuotaBytes": 4000000000000 } """)).ShouldBe([NoQuota]);
        GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "QuotaBytes": 1, "MinimumRetention": "1" } """)).ShouldBe([NoRetention, NoQuota]);
    }

    [TestMethod]
    public void Limits_ThatAreEmpty_AreRefused_AsEmpty()
    {
        // This stays when the limits are there.
        GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "MinimumRetention": "", "QuotaBytes": "" }, "b": { "QuotaBytes": "" } """)).ShouldMatch(
            "Backups:Areas:a:MinimumRetention: The value is empty.", "Backups:Areas:a:QuotaBytes: The value is empty.",
            "Backups:Areas:b:QuotaBytes: The value is empty.");
    }

    [TestMethod]
    public void MinimumRetention_MustBePositive()
    {
        foreach (string value in (string[])["00:00:00", "-1.00:00:00"])
        {
            GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "MinimumRetention": "{{value}}" } """))
                .Last().ShouldStartWith("Backups:Areas:a:MinimumRetention: The time must be positive");
        }
    }

    [TestMethod]
    public void QuotaBytes_MustBePositive()
    {
        foreach (long value in (long[])[0, -1])
        {
            GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "QuotaBytes": {{value}} } """))
                .Last().ShouldBe($"Backups:Areas:a:QuotaBytes: The number must be positive, and it is {value}.");
        }
    }

    [TestMethod]
    [DataRow("\"MinimumRetention\": \"a month\"", "Backups:Areas:a:MinimumRetention")]
    [DataRow("\"QuotaBytes\": \"4 TB\"", "Backups:Areas:a:QuotaBytes")]
    [DataRow("\"MinimumRetenton\": \"30.00:00:00\"", "MinimumRetenton")]
    [DataRow("\"Keys\": [ { \"Id\": \"a\", \"Secret\": \"b\" } ]", "Secret")]
    public void ValuesThatCannotBeRead_AndUnknownKeys_AreRefused(string setting, string expected)
    {
        string problem = GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, {{setting}} } """)).Single();

        problem.ShouldStartWith("The section 'Backups' cannot be read: ");
        problem.ShouldContain(expected);

        // The value of any setting can be a key that was put in the wrong place.
        problem.ShouldNotContain("a month");
        problem.ShouldNotContain("4 TB");
    }

    [TestMethod]
    [DataRow("\"QuotaBytes\": \"4 TB\"", ":QuotaBytes'")]
    [DataRow("\"QuotaBytes\": \"\"", ":QuotaBytes: The value is empty")]
    [DataRow("\"QuotaBytes\": 0", ":QuotaBytes: The number must be positive")]
    public void NamesOfAreas_ThatAreNotValid_AreNotInAnyMessage(string setting, string expected)
    {
        string problems = string.Join('\n', GetProblems(Areas($$""" "a.secret": { "Directory": {{Dir("a")}}, {{setting}} } """)));

        problems.ShouldContain($"Backups:Areas:(not shown){expected}");
        problems.ShouldNotContain("a.secret");
    }

    // --- Directories ---

    [TestMethod]
    public void Directory_MustBeAnAbsolutePathThatExists()
    {
        GetProblems(Areas(""" "a": { "Keys": [] } """)).ShouldBe(["Backups:Areas:a:Directory: The directory is not set."]);
        GetProblems(Areas(""" "a": { "Directory": "" } """)).Last().ShouldBe("Backups:Areas:a:Directory: The directory is not set.");
        GetProblems(Areas(""" "a": { "Directory": "backups/a" } """)).ShouldMatch("Backups:Areas:a:Directory: The value is not a valid absolute path");
        GetProblems(Areas($$""" "a": { "Directory": {{Quote(_directory.Path.PathDisplay + "/a ")}} } """)).ShouldMatch("Backups:Areas:a:Directory: ");

        // It is not created.
        var missing = _directory.Path.CombineDirectory("missing");
        GetProblems(Areas($$""" "a": { "Directory": {{Quote(missing.PathDisplay)}} } """))
            .ShouldBe([$"Backups:Areas:a:Directory: The directory '{missing.PathDisplay}' does not exist, or cannot be reached. The service does not create it."]);
        missing.Exists.ShouldBeFalse();

        // A file is not a directory.
        File.WriteAllText(_directory.Path.CombineFile("missing").PathExport, "file");
        GetProblems(Areas($$""" "a": { "Directory": {{Quote(missing.PathDisplay)}} } """)).ShouldMatch("Backups:Areas:a:Directory: The directory");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void Directory_CannotBeANetworkPath()
    {
        // Of this machine, so it is there if the administrative shares are, and it is refused either way.
        string path = $@"\\localhost\{_directory.Path.PathDisplay.Replace(':', '$')}";

        GetProblems(Areas($$""" "a": { "Directory": {{Quote(path)}} } """))
            .ShouldBe([$"Backups:Areas:a:Directory: '{path}' is a network path. The directory must be on a local file system."]);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void Directory_CannotBeOnANetworkDrive()
    {
        // A test cannot map a drive, so this one says that the drive of the directory is one.
        var options = new RemoteServerOptions { Backups = new() };
        options.Backups.Areas["a"] = new() { Directory = _directory.Create("a") };

        new RemoteServerOptionsValidator().Validate(null, options).Succeeded.ShouldBeTrue();
        new RemoteServerOptionsValidator { GetDriveType = _ => DriveType.Network }.Validate(null, options).Failures.ShouldNotBeNull()
            .Single().ShouldEndWith("is on a network drive. The directory must be on a local file system.");
    }

    [TestMethod]
    public void Directories_CannotBeSharedOrInsideEachOther()
    {
        string outer = Dir("x");
        string inner = Dir("x/y/z");

        Check(outer, outer);
        Check(outer, inner);
        Check(inner, outer);

        if (!OperatingSystem.IsLinux())
            Check(outer, Dir("X"));

        void Check(string first, string second)
        {
            string problem = GetProblems(Areas($$""" "a": { "Directory": {{first}} }, "b": { "Directory": {{second}} } """)).Single();
            problem.ShouldStartWith("Backups:Areas:b:Directory: ");
            problem.ShouldContain("'Backups:Areas:a:Directory'");
        }
    }

    // --- Keys ---

    [TestMethod]
    public void KeyIds_MustBeSet_AndBelongToOneKeyOfTheService()
    {
        GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "Keys": [ { "SecretHash": "{{Hash}}", "Rights": [ "backup-read" ] } ] } """))
            .ShouldBe(["Backups:Areas:a:Keys:0:Id: The ID of a key is not set."]);

        string first = $$"""{ "Id": "node1", "SecretHash": "{{Hash}}", "Rights": [ "backup-read" ] }""";
        string second = first.Replace("node1", "Node1");

        GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "Keys": [ {{first}}, {{second}} ] } """))
            .ShouldMatch("Backups:Areas:a:Keys:1:Id: The key at 'Backups:Areas:a:Keys:0' has the same ID.");

        GetProblems(Areas($$""" "a": { "Directory": {{Dir("a")}}, "Keys": [ {{first}} ] }, "b": { "Directory": {{Dir("b")}}, "Keys": [ {{second}} ] } """))
            .ShouldMatch("Backups:Areas:b:Keys:0:Id: The key at 'Backups:Areas:a:Keys:0' has the same ID.");

        // Its ID would be in the log. This one can be the secret of a key.
        GetProblems(Key(new string('A', 43), Hash, "\"backup-read\"")).ShouldMatch("Backups:Areas:a:Keys:0:Id: The ID of a key has the form of a secret");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("the-secret-itself")]
    [DataRow("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [DataRow("sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
    [DataRow("sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdefa")]
    [DataRow("sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
    [DataRow("sha512:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void SecretHash_MustBeAHash_AndIsNotRepeated(string value)
    {
        GetProblems(Key("node1", value, "\"backup-read\""))
            .ShouldBe(["Backups:Areas:a:Keys:0:SecretHash: The value must be 'sha256:' and 64 hexadecimal digits, as it was given when the key was made."]);
    }

    [TestMethod]
    [DataRow("", "there are none")]
    [DataRow("\"backup-delete\"", "number 1 is not one of 'backup-read' and 'backup-write'")]
    [DataRow("\"backup-read\", \"Backup-Write\"", "number 2 is not one of 'backup-read' and 'backup-write'")]
    public void Rights_MustBeKnown_AndThereMustBeOne(string rights, string problem)
    {
        GetProblems(Key("node1", Hash, rights)).ShouldBe([$"Backups:Areas:a:Keys:0:Rights: The rights are not valid: {problem}."]);
    }

    [TestMethod]
    public void EveryProblem_IsListed()
    {
        GetProblems("""
            { "Backups": { "Areas": {
              "a": { "Directory": "x", "QuotaBytes": -1, "MinimumRetention": "00:00", "Keys": [ { "Id": "a.b", "SecretHash": "c", "Rights": [ "d" ] } ] },
              "b": { "Directory": "y" }
            } } }
            """).Count.ShouldBe(9);
    }

    // --- Helpers ---

    private static string Quote(string text) => $"\"{text.Replace("\\", "\\\\")}\"";

    private static string Areas(string areas) => $$"""{ "Backups": { "Areas": { {{areas}} } } }""";

    private static RemoteServerOptions Read(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

        using var provider = new ServiceCollection().AddFulcrumFSRemoteServer(configuration).BuildServiceProvider();
        return provider.GetRequiredService<IOptions<RemoteServerOptions>>().Value;
    }

    private static List<string> GetProblems(string json) => [.. Should.Throw<OptionsValidationException>(() => Read(json)).Failures];

    // Creates the directory.
    private string Dir(string name) => Quote(_directory.Create(name));

    private string Key(string id, string hash, string rights) =>
        Areas($$""" "a": { "Directory": {{Dir("a")}}, "Keys": [ { "Id": "{{id}}", "SecretHash": "{{hash}}", "Rights": [ {{rights}} ] } ] } """);
}

file static class ProblemAssertions
{
    /// <summary>
    /// Asserts that there is one problem for each of the texts, which begins with it.
    /// </summary>
    public static void ShouldMatch(this List<string> problems, params string[] beginnings)
    {
        problems.Count.ShouldBe(beginnings.Length, string.Join('\n', problems));

        foreach (var (problem, beginning) in problems.Zip(beginnings))
            problem.ShouldStartWith(beginning);
    }
}
