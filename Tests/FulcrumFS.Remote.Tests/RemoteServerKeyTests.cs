using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace FulcrumFS.Remote;

// A key, its hash, and what the service makes of an Authorization header. What a client is told is for RemoteHostTests.
[PrefixTestClass]
public sealed class RemoteServerKeyTests
{
    // --- New keys ---

    [TestMethod]
    public void Create_MakesAKeyAndItsConfiguration()
    {
        var key = RemoteServerKey.Create("Node-1", "backup-read", "backup-write");
        string secret = GetSecret(key);

        key.Id.ShouldBe("node-1");
        key.Key.ShouldBe($"node-1.{secret}");
        secret.Length.ShouldBe(43);
        Convert.FromBase64String(secret.Replace('-', '+').Replace('_', '/') + "=").Length.ShouldBe(32);

        // The hash is that of the text, so an operator can check it with any tool.
        key.SecretHash.ShouldBe("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret))));

        // The right to write includes the other.
        key.ConfigurationEntry.ShouldBe($$"""{ "Id": "node-1", "SecretHash": "{{key.SecretHash}}", "Rights": [ "backup-write" ] }""");
        key.ToString().ShouldBe("node-1");

        RemoteServerKey.Create("Node-1", "backup-read").ConfigurationEntry.ShouldEndWith("\"Rights\": [ \"backup-read\" ] }");
    }

    [TestMethod]
    public void Create_MakesAnotherSecretEachTime()
    {
        Enumerable.Range(0, 100).Select(_ => GetSecret(RemoteServerKey.Create("a", "backup-read"))).Distinct().Count().ShouldBe(100);
    }

    [TestMethod]
    public void Create_RefusesWhatTheConfigurationWouldRefuse()
    {
        Should.Throw<ArgumentException>(() => RemoteServerKey.Create("a.b", "backup-read")).Message.ShouldStartWith("The ID of the key can contain only");
        Should.Throw<ArgumentException>(() => RemoteServerKey.Create(string.Empty, "backup-read")).Message.ShouldBe("The ID of the key is not set.");
        Should.Throw<ArgumentException>(() => RemoteServerKey.Create("a")).Message.ShouldBe("The rights of the key are not valid: there are none.");
        Should.Throw<ArgumentException>(() => RemoteServerKey.Create("a", "read")).Message.ShouldContain("number 1 is not one of 'backup-read'");
        Should.Throw<ArgumentException>(() => RemoteServerKey.Create(new string('A', 43), "backup-read")).Message.ShouldContain("has the form of a secret");
    }

    // --- Checking a header ---

    [TestMethod]
    public void TryAuthenticate_TakesAKeyThatWasMade()
    {
        var writer = RemoteServerKey.Create("writer", "backup-write");
        var reader = RemoteServerKey.Create("reader", "backup-read");
        var keys = CreateKeys(("Group-A", writer, "backup-write"), ("group-b", reader, "backup-read"));

        foreach (string header in (string[])[$"Bearer {writer.Key}", $"bearer {writer.Key}", $"Bearer   {writer.Key} ", $"Bearer WRITER.{GetSecret(writer)}"])
        {
            keys.TryAuthenticate(header, out var entry, out _, out _).ShouldBeTrue(header);
            (entry.Id, entry.Scope, entry.Rights).ShouldBe(("writer", "backups/group-a", RemoteServerRights.BackupRead | RemoteServerRights.BackupWrite));
        }

        keys.TryAuthenticate($"Bearer {reader.Key}", out var readerEntry, out _, out _).ShouldBeTrue();
        (readerEntry.Id, readerEntry.Scope, readerEntry.Rights).ShouldBe(("reader", "backups/group-b", RemoteServerRights.BackupRead));
    }

    [TestMethod]
    public void TryAuthenticate_RefusesEverythingElse()
    {
        var key = RemoteServerKey.Create("node1", "backup-write");
        var other = RemoteServerKey.Create("node2", "backup-write");
        var keys = CreateKeys(("a", key, "backup-write"), ("b", other, "backup-write"));
        string secret = GetSecret(key);

        Check(StringValues.Empty, RemoteKeyRefusal.Missing);

        Check(string.Empty, RemoteKeyRefusal.Malformed);
        Check("Bearer", RemoteKeyRefusal.Malformed);
        Check("Bearer ", RemoteKeyRefusal.Malformed);
        Check(key.Key, RemoteKeyRefusal.Malformed);
        Check($"Basic {key.Key}", RemoteKeyRefusal.Malformed);
        Check("Bearer node1", RemoteKeyRefusal.Malformed);
        Check("Bearer node1.", RemoteKeyRefusal.Malformed);
        Check($"Bearer .{secret}", RemoteKeyRefusal.Malformed);
        Check($"Bearer {secret}", RemoteKeyRefusal.Malformed);
        Check($"Bearer {key.Key}A", RemoteKeyRefusal.Malformed);
        Check($"Bearer {key.Key[..^1]}", RemoteKeyRefusal.Malformed);
        Check($"Bearer {key.Key[..^1]}+", RemoteKeyRefusal.Malformed);
        Check($"Bearer {key.Key[..^1]}\u00e9", RemoteKeyRefusal.Malformed);
        Check($"Bearer {new string('a', 100_000)}.{secret}", RemoteKeyRefusal.Malformed);
        Check($"Bearer {key.Key}, Bearer {key.Key}", RemoteKeyRefusal.Malformed);
        Check(new StringValues([$"Bearer {key.Key}", $"Bearer {key.Key}"]), RemoteKeyRefusal.Malformed);

        Check($"Bearer node3.{secret}", RemoteKeyRefusal.UnknownId);
        Check($"Bearer {secret}.{secret}", RemoteKeyRefusal.UnknownId);

        Check($"Bearer node2.{secret}", RemoteKeyRefusal.WrongSecret, "node2");
        Check($"Bearer NODE1.{GetSecret(other)}", RemoteKeyRefusal.WrongSecret, "node1");

        // The hash is in the configuration and is no secret.
        Check($"Bearer node1.{key.SecretHash["sha256:".Length..]}", RemoteKeyRefusal.Malformed);

        void Check(StringValues header, RemoteKeyRefusal expected, string? expectedId = null)
        {
            keys.TryAuthenticate(header, out var entry, out var refusal, out string? knownId).ShouldBeFalse(header.ToString());
            (entry, refusal, knownId).ShouldBe((null, expected, expectedId), header.ToString());
        }
    }

    [TestMethod]
    public void TryAuthenticate_AnswersTheSame_WhereverTheSecretDiffers()
    {
        var key = RemoteServerKey.Create("node1", "backup-write");
        var keys = CreateKeys(("a", key, "backup-write"));

        // The last character holds only 4 bits of the secret, so the ones it can be are every fourth of the alphabet: A and Q are two of them.
        for (int i = "node1.".Length; i < key.Key.Length; i++)
        {
            char[] text = key.Key.ToCharArray();
            text[i] = text[i] is 'A' ? 'Q' : 'A';

            keys.TryAuthenticate($"Bearer {new string(text)}", out _, out var refusal, out string? knownId).ShouldBeFalse();
            (refusal, knownId).ShouldBe((RemoteKeyRefusal.WrongSecret, "node1"));
        }
    }

    [TestMethod]
    public void TryAuthenticate_RefusesASecretThatWasNotGenerated_WhateverItsHash()
    {
        const string Secret = "correct horse battery staple";

        var options = new RemoteServerOptions { Backups = new() };
        options.Backups.Areas["a"] = new() { Keys = { new() { Id = "node1", SecretHash = RemoteKeySecret.GetHashText(Secret), Rights = { "backup-read" } } } };

        new RemoteServerKeys(Options.Create(options)).TryAuthenticate($"Bearer node1.{Secret}", out _, out var refusal, out _).ShouldBeFalse();
        refusal.ShouldBe(RemoteKeyRefusal.Malformed);
    }

    [TestMethod]
    public void TryAuthenticate_ChecksASecret_WhetherOrNotTheIdIsKnown()
    {
        // The answer takes as long for an ID that no key has, so that it cannot be told by the time. That the check itself takes the same time wherever the
        // secret differs has no test.
        var key = RemoteServerKey.Create("node1", "backup-write");
        var options = new RemoteServerOptions { Backups = new() };
        options.Backups.Areas["a"] = new() { Keys = { new() { Id = key.Id, SecretHash = key.SecretHash, Rights = { "backup-write" } } } };
        int checks = 0;

        var keys = new RemoteServerKeys(Options.Create(options)) {
            MatchesSecret = (secret, hash) => {
                checks++;
                return RemoteKeySecret.Matches(secret, hash);
            },
        };

        keys.TryAuthenticate($"Bearer {key.Key}", out _, out _, out _).ShouldBeTrue();
        checks.ShouldBe(1);

        keys.TryAuthenticate($"Bearer nobody.{GetSecret(key)}", out _, out var refusal, out _).ShouldBeFalse();
        (refusal, checks).ShouldBe((RemoteKeyRefusal.UnknownId, 2));
    }

    // --- Helpers ---

    private static string GetSecret(RemoteServerKey key) => key.Key[(key.Id.Length + 1)..];

    private static RemoteServerKeys CreateKeys(params (string Area, RemoteServerKey Key, string Right)[] keys)
    {
        var options = new RemoteServerOptions { Backups = new() };

        foreach (var (area, key, right) in keys)
            options.Backups.Areas[area] = new() { Keys = { new() { Id = key.Id, SecretHash = key.SecretHash, Rights = { right } } } };

        return new RemoteServerKeys(Options.Create(options));
    }
}
