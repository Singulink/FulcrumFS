using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The key=value files of the backup: the policy, the last change set, a cursor, a base file and chain.info.
[PrefixTestClass]
public sealed class BackupKeyFileTests
{
    private const string ChainIdText = "c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8";
    private const string RepositoryIdText = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string WriteIdText = "3f0c9d5e-7a41-4c88-b2d6-1e9f5a7b3c20";
    private const string ReferenceText = "0000000042 " + BackupTestSupport.IdText;

    private const string PolicyText =
        "version=1\n" +
        "targets=local,offsite\n" +
        "retention=90.00:00:00\n" +
        "time-validation=reference-source\n" +
        "allowed-clock-offset=00:05:00\n";

    private const string SequenceText = "version=1\nlast=" + ReferenceText + "\n";
    private const string CursorText = "version=1\nchain=" + ChainIdText + "\ncontent=deleted-files-only\nas-of=" + ReferenceText + "\n";
    private const string BaseHead = "version=1\nchain=" + ChainIdText + "\ncontent=all-files\n";
    private const string BaseText = BaseHead + "run=" + ReferenceText + "\n";
    private const string PreviousWriteIdsText = "b8d1f2a6-05c3-4e97-9a7b-6c2e8d4f1035,5e3a7c10-92d4-4f6b-8b1e-0d7c6a95f428";
    private const string BegunBaseText =
        BaseHead + "write-id=" + WriteIdText + "\nprevious-write-id=" + PreviousWriteIdsText + "\nrun=" + ReferenceText + "\n";

    private const string ChainInfoHead =
        "version=1\nchain=" + ChainIdText + "\nrepository=" + RepositoryIdText + "\ncontent=all-files\nwrite-id=" + WriteIdText + "\n";

    private const string ChainInfoTail = "retention=90.00:00:00\ntime-validation=reference-source\nallowed-clock-offset=00:05:00\n";

    // What comes before the checksum of a chain.info.
    private const string NewChainInfoText = ChainInfoHead + "bytes=0\n" + ChainInfoTail;

    private const string FullChainInfoText = ChainInfoHead +
        "first-restorable-run=0000000012\n" +
        "as-of=" + ReferenceText + "\n" +
        "trimmed-through=0000000020 2026-08-11T02:00:00Z\n" +
        "sealed-before=0000000042 2026-11-12T02:00:00Z\n" +
        "closed=true\n" +
        "closed-run=0000000042\n" +
        "closed-at=2026-11-13T02:00:00Z\n" +
        "deleting=true\n" +
        "bytes=183421177\n" +
        ChainInfoTail;

    // The checksums of the two, computed by another program.
    private const string NewChainInfoChecksum = "crc32c=4e7d9ee6\n";
    private const string FullChainInfoChecksum = "crc32c=f06eebcc\n";

    private static readonly Guid _chainId = Guid.Parse(ChainIdText);
    private static readonly Guid _repositoryId = Guid.Parse(RepositoryIdText);
    private static readonly Guid _writeId = Guid.Parse(WriteIdText);
    private static readonly BackupPolicy _policy = new(TimeSpan.FromDays(90), "offsite", "local");

    private static readonly BackupBaseFile _begunBase = new(_chainId, BackupTargetContent.AllFiles, BackupTestSupport.Reference)
    {
        WriteId = _writeId,
        PreviousWriteIds = [.. PreviousWriteIdsText.Split(',').Select(Guid.Parse)],
    };

    private static readonly BackupChainInfoFile _fullChainInfo = new(_chainId, _repositoryId, BackupTargetContent.AllFiles, _policy)
    {
        WriteId = _writeId,
        FirstRestorableRun = 12,
        AsOf = BackupTestSupport.Reference,
        TrimmedThrough = new BackupRunBound(20, new DateTime(2026, 8, 11, 2, 0, 0, DateTimeKind.Utc)),
        SealedBefore = new BackupRunBound(42, new DateTime(2026, 11, 12, 2, 0, 0, DateTimeKind.Utc)),
        Closing = new BackupChainClosing(42, new DateTime(2026, 11, 13, 2, 0, 0, DateTimeKind.Utc)),
        IsBeingDeleted = true,
        Bytes = 183421177,
    };

    // Each file: a name, its canonical text, and its reader, which gives the status, the problem and what a rewrite of the file writes. For chain.info it is all
    // about what comes before the checksum, which is made to fit.
    private static readonly (string Name, string Text, Func<byte[], Outcome> Read)[] _files =
    [
        ("policy", PolicyText, c => GetOutcome(BackupPolicyFile.Parse(c), f => f.GetContent())),
        ("seq", SequenceText, c => GetOutcome(BackupSequenceFile.Parse(c), f => f.GetContent())),
        ("cursor", CursorText, c => GetOutcome(BackupCursorFile.Parse(c), f => f.GetContent())),
        ("base", BaseText, c => GetOutcome(BackupBaseFile.Parse(c), f => f.GetContent())),
        ("begun base", BegunBaseText, c => GetOutcome(BackupBaseFile.Parse(c), f => f.GetContent())),
        ("new chain.info", NewChainInfoText, ReadChainInfo),
        ("full chain.info", FullChainInfoText, ReadChainInfo),
    ];

    [TestMethod]
    public void Write_GivesTheTextOfTheFormat()
    {
        ToText(new BackupPolicyFile(_policy).GetContent()).ShouldBe(PolicyText);
        ToText(new BackupSequenceFile(BackupTestSupport.Reference).GetContent()).ShouldBe(SequenceText);
        ToText(new BackupCursorFile(_chainId, BackupTargetContent.DeletedFilesOnly, BackupTestSupport.Reference).GetContent()).ShouldBe(CursorText);
        ToText(new BackupBaseFile(_chainId, BackupTargetContent.AllFiles, BackupTestSupport.Reference).GetContent()).ShouldBe(BaseText);
        ToText(_begunBase.GetContent()).ShouldBe(BegunBaseText);
        ToText(new BackupChainInfoFile(_chainId, _repositoryId, BackupTargetContent.AllFiles, _policy).GetContent(_writeId))
            .ShouldBe(NewChainInfoText + NewChainInfoChecksum);
        ToText(_fullChainInfo.GetContent(_writeId)).ShouldBe(FullChainInfoText + FullChainInfoChecksum);
    }

    [TestMethod]
    public void RoundTrip_GivesAnEqualValue()
    {
        var policy = _policy with
        {
            Retention = TimeSpan.MaxValue,
            TimeValidation = BackupTimeValidation.SystemClock,
            AllowedClockOffset = TimeSpan.FromHours(1),
        };

        BackupPolicyFile.Parse(new BackupPolicyFile(policy).GetContent()).File.ShouldNotBeNull().Policy.ShouldBe(policy);

        policy = policy with { Retention = new TimeSpan(1, 2, 3, 4) + new TimeSpan(5), AllowedClockOffset = TimeSpan.FromMilliseconds(1500) };
        BackupPolicyFile.Parse(new BackupPolicyFile(policy).GetContent()).File.ShouldNotBeNull().Policy.ShouldBe(policy);

        policy = new(TimeSpan.FromDays(1), new string('z', 64), "-") { AllowedClockOffset = TimeSpan.FromSeconds(1) };
        BackupPolicyFile.Parse(new BackupPolicyFile(policy).GetContent()).File.ShouldBe(new BackupPolicyFile(policy));

        foreach (long run in (long[])[1, 9_999_999_999])
        {
            var reference = new ChangeSetReference(run, Guid.NewGuid());
            BackupSequenceFile.Parse(new BackupSequenceFile(reference).GetContent()).File.ShouldBe(new BackupSequenceFile(reference));

            foreach (var content in Enum.GetValues<BackupTargetContent>())
            {
                var cursor = new BackupCursorFile(_chainId, content, reference);
                var baseFile = new BackupBaseFile(_chainId, content, reference);

                BackupCursorFile.Parse(cursor.GetContent()).File.ShouldBe(cursor);
                BackupBaseFile.Parse(baseFile.GetContent()).File.ShouldBe(baseFile);
                (cursor.Content, baseFile.Content).ShouldBe((content, content));
            }
        }

        foreach (var begun in (BackupBaseFile[])[_begunBase, _begunBase with { PreviousWriteIds = [_writeId] }, _begunBase with { PreviousWriteIds = [] }])
            BackupBaseFile.Parse(begun.GetContent()).File.ShouldBe(begun);

        // Nothing writes this one: a base that has begun one write has begun the write before it too, or there was none.
        var outcome = BackupBaseFile.Parse((_begunBase with { WriteId = null }).GetContent());
        outcome.Status.ShouldBe(BackupFileReadStatus.Malformed);
        outcome.Problem.ShouldBe("The file has a 'previous-write-id' key without a 'write-id' key.");

        var largest = new BackupRunBound(9_999_999_999, new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc));

        BackupChainInfoFile[] chains =
        [
            new(_chainId, _repositoryId, BackupTargetContent.AllFiles, policy),
            new(_chainId, _repositoryId, BackupTargetContent.DeletedFilesOnly, policy),
            _fullChainInfo,

            // Closed before its base completed, and closed while no validated time was to be had.
            new(_chainId, _repositoryId, BackupTargetContent.DeletedFilesOnly, policy) { Closing = new BackupChainClosing(null, null) },
            _fullChainInfo with { Closing = new BackupChainClosing(42, null) },
            _fullChainInfo with { IsBeingDeleted = false },
            new(_chainId, _repositoryId, BackupTargetContent.DeletedFilesOnly, policy)
            {
                FirstRestorableRun = 9_999_999_999,
                AsOf = new ChangeSetReference(9_999_999_999, _chainId),
                TrimmedThrough = largest,
                SealedBefore = largest,
                Closing = new BackupChainClosing(largest.Run, largest.Time),
                Bytes = long.MaxValue,
            },
        ];

        foreach (var chain in chains)
            BackupChainInfoFile.Parse(chain.GetContent(_writeId)).File.ShouldBe(chain with { WriteId = _writeId });
    }

    // The rules of the info file, for every one of the files.
    [TestMethod]
    public void Read_TolerantForms_AreReadAsTheCanonicalFile()
    {
        foreach (var (name, text, read) in _files)
        {
            AssertCanonical(text, "as written");
            AssertCanonical(text.Replace("\n", "\r\n", StringComparison.Ordinal), "CRLF");
            AssertCanonical(text.TrimEnd('\n'), "no line feed at the end");
            AssertCanonical("\uFEFF" + text, "byte order mark");
            AssertCanonical("\n \t\n" + text.Replace("\n", "\n\n", StringComparison.Ordinal), "blank lines");
            AssertCanonical(" " + text.Replace("=", "\t = ", StringComparison.Ordinal).Replace("\n", " \n\t", StringComparison.Ordinal), "blanks");
            AssertCanonical(text.ToUpperInvariant(), "upper case");
            AssertCanonical(text + text, "every key twice");
            AssertCanonical(string.Join('\n', text.TrimEnd('\n').Split('\n').Reverse()), "another order");

            void AssertCanonical(string content, string what)
            {
                var outcome = read(Encoding.UTF8.GetBytes(content));
                outcome.Problem.ShouldBeNull($"{name}: {what}");
                outcome.Rewritten.ShouldBe(text, $"{name}: {what}");
            }
        }
    }

    [TestMethod]
    public void Rewrite_CarriesUnknownKeysAndCommentsOverInTheirOrder()
    {
        foreach (var (name, text, read) in _files)
        {
            string content = "# first \r\n" + text + " Later-Key =  a = b \nother=1\nother=2\n";
            read(Encoding.UTF8.GetBytes(content)).Rewritten.ShouldBe(text + "# first\nLater-Key=a = b\nother=1\nother=2\n", name);
        }

        // Through a change of the value too.
        var policy = BackupPolicyFile.Parse(Encoding.UTF8.GetBytes(PolicyText + "later=1\n")).File!;
        var changed = policy with { Policy = policy.Policy with { Retention = TimeSpan.FromDays(30) } };
        ToText(changed.GetContent()).ShouldBe(PolicyText.Replace("90.", "30.", StringComparison.Ordinal) + "later=1\n");
    }

    [TestMethod]
    public void Read_NewerVersion_IsNotSupported()
    {
        foreach (var (name, text, read) in _files)
        {
            // Nothing else in it is interpreted.
            AssertRefused(text.Replace("version=1", "version=2", StringComparison.Ordinal), "version 2");
            AssertRefused("version=2\nanything=at all\n", "version 2");

            // Not even its form, whichever line comes first.
            AssertRefused("version=2\n[targets]\nlocal\n", "version 2");
            AssertRefused("{\n=\nversion=3", "version 3");
            read([.. "version=2\nx="u8, 0xFF]).Status.ShouldBe(BackupFileReadStatus.NotSupported);

            void AssertRefused(string content, string problem)
            {
                var outcome = read(Encoding.UTF8.GetBytes(content));
                outcome.Status.ShouldBe(BackupFileReadStatus.NotSupported, name);
                outcome.Problem.ShouldNotBeNull().ShouldContain(problem);
                outcome.Rewritten.ShouldBeNull();
            }
        }
    }

    [TestMethod]
    public void Requires_RefusesAKeyThatIsNotKnown_InThePolicyAndTheChainInfo()
    {
        foreach (var (name, text, read) in _files)
        {
            // The key is refused before a value it may have changed the meaning of is looked at.
            string changed = text.Replace("retention=90.00:00:00", "retention=forever", StringComparison.Ordinal);
            var outcome = read(Encoding.UTF8.GetBytes(changed + "forever=allowed\nrequires=bytes-per-day, forever\n"));
            var known = read(Encoding.UTF8.GetBytes("Requires= Version ,CHAIN\n" + text));

            if (name is "policy" || name.EndsWith("chain.info", StringComparison.Ordinal))
            {
                outcome.Status.ShouldBe(BackupFileReadStatus.NotSupported, name);
                outcome.Problem.ShouldNotBeNull().ShouldContain("'bytes-per-day'");
                read(Encoding.UTF8.GetBytes(text + "requires=\n")).Status.ShouldBe(BackupFileReadStatus.Malformed);
                read(Encoding.UTF8.GetBytes(text + "requires=version,\n")).Status.ShouldBe(BackupFileReadStatus.Malformed);
            }
            else
            {
                // In the others the key means nothing, as in the info file.
                outcome.Status.ShouldBe(BackupFileReadStatus.Valid, name);
                known.Status.ShouldBe(BackupFileReadStatus.Valid, name);
            }

            // One that is known is no reason to refuse, and stays in the file.
            if (name.EndsWith("chain.info", StringComparison.Ordinal))
                known.Rewritten.ShouldBe(text.Replace("version=1\n", "version=1\nrequires=version,chain\n", StringComparison.Ordinal), name);
            else if (name is "policy")
                known.Problem.ShouldNotBeNull().ShouldContain("'chain'");
        }
    }

    [TestMethod]
    public void Read_ContentThatIsNoSuchFile_IsMalformed()
    {
        foreach (var (name, text, read) in _files)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);

            AssertMalformed([], "'version'");
            AssertMalformed("\n\n"u8.ToArray(), "'version'");
            AssertMalformed(new byte[512], "not blank");
            AssertMalformed([.. bytes, .. "x="u8, 0xFF, (byte)'\n'], "UTF-8");
            AssertMalformed([.. bytes, .. Enumerable.Repeat((byte)'\n', BackupKeyReader.MaxFileLength)], "larger");
            AssertMalformed([.. bytes, .. "garbage\n"u8], "('garbage') is not blank");
            AssertMalformed([.. bytes, .. "=value\n"u8], "('=value') is not blank");
            AssertMalformed([.. bytes, .. "version=0\n"u8], "('version=0')");
            AssertMalformed([.. bytes, .. "version=2\n"u8], "appears again with a different value");

            void AssertMalformed(byte[] content, string problem)
            {
                var outcome = read(content);
                outcome.Status.ShouldBe(BackupFileReadStatus.Malformed, name);
                outcome.Problem.ShouldNotBeNull().ShouldContain(problem);
            }
        }
    }

    [TestMethod]
    public void Read_KeyThatIsMissing_IsNamed()
    {
        string[] optional = ["first-restorable-run", "as-of", "trimmed-through", "sealed-before", "closed", "closed-run", "closed-at", "deleting"];

        foreach (var (name, text, read) in _files)
        {
            string[] lines = text.TrimEnd('\n').Split('\n');

            for (int i = 0; i < lines.Length; i++)
            {
                string key = lines[i][..lines[i].IndexOf('=')];

                if (name is "full chain.info" && optional.Contains(key))
                    continue;

                // RoundTrip_GivesAnEqualValue has these.
                if (name is "begun base" && key is "write-id" or "previous-write-id")
                    continue;

                var outcome = read(Encoding.UTF8.GetBytes(string.Join('\n', lines.Where((_, index) => index != i))));
                outcome.Status.ShouldBe(BackupFileReadStatus.Malformed, $"{name} without {key}");
                outcome.Problem.ShouldBe($"The file has no '{key}' key.");
            }
        }
    }

    [TestMethod]
    [DataRow("policy", "targets", "")]
    [DataRow("policy", "targets", "local,")]
    [DataRow("policy", "targets", "local,LOCAL")]
    [DataRow("policy", "targets", "local offsite")]
    [DataRow("policy", "targets", "loc.al")]
    [DataRow("policy", "targets", "local:")]
    [DataRow("policy", "targets", ":deleted-files-only")]
    [DataRow("policy", "targets", "local:everything")]
    [DataRow("policy", "targets", "local:0")]
    [DataRow("policy", "targets", "local:all-files:all-files")]
    [DataRow("policy", "targets", "local,local:deleted-files-only")]
    [DataRow("policy", "retention", "23:59:59")]
    [DataRow("policy", "retention", "-90.00:00:00")]
    [DataRow("policy", "retention", "48:00:00")]
    [DataRow("policy", "retention", "90 days")]
    [DataRow("policy", "time-validation", "none")]
    [DataRow("policy", "time-validation", "0")]
    [DataRow("policy", "allowed-clock-offset", "00:00:00")]
    [DataRow("policy", "allowed-clock-offset", "01:00:01")]
    [DataRow("policy", "allowed-clock-offset", "00:1")]
    [DataRow("policy", "allowed-clock-offset", "00:15")]
    [DataRow("policy", "allowed-clock-offset", "0:15:00")]
    [DataRow("policy", "allowed-clock-offset", "00:15:0")]
    [DataRow("policy", "allowed-clock-offset", "00:15:00.")]
    [DataRow("policy", "allowed-clock-offset", "00:15:00.500")]
    [DataRow("seq", "last", "0000000042")]
    [DataRow("seq", "last", BackupTestSupport.IdText)]
    [DataRow("seq", "last", "0000000000 " + BackupTestSupport.IdText)]
    [DataRow("seq", "last", "10000000000 " + BackupTestSupport.IdText)]
    [DataRow("seq", "last", "-1 " + BackupTestSupport.IdText)]
    [DataRow("seq", "last", "0000000042 00000000-0000-0000-0000-000000000000")]
    [DataRow("seq", "last", "42 " + BackupTestSupport.IdText)]
    [DataRow("seq", "last", "000000004 " + BackupTestSupport.IdText)]
    [DataRow("seq", "last", "none")]
    [DataRow("cursor", "chain", "00000000-0000-0000-0000-000000000000")]
    [DataRow("cursor", "chain", "")]
    [DataRow("cursor", "content", "")]
    [DataRow("cursor", "content", "all")]
    [DataRow("cursor", "as-of", "42")]
    [DataRow("cursor", "as-of", "42 " + BackupTestSupport.IdText)]
    [DataRow("base", "chain", "chain")]
    [DataRow("base", "content", "0")]
    [DataRow("base", "run", "42")]
    [DataRow("begun base", "write-id", "")]
    [DataRow("begun base", "write-id", "00000000-0000-0000-0000-000000000000")]
    [DataRow("begun base", "previous-write-id", "none")]
    [DataRow("begun base", "previous-write-id", "")]
    [DataRow("begun base", "previous-write-id", "3f0c9d5e-7a41-4c88-b2d6-1e9f5a7b3c20,")]
    [DataRow("full chain.info", "repository", "x")]
    [DataRow("full chain.info", "content", "")]
    [DataRow("full chain.info", "content", "everything")]
    [DataRow("full chain.info", "content", "1")]
    [DataRow("full chain.info", "content", "all-files,deleted-files-only")]
    [DataRow("full chain.info", "write-id", "")]
    [DataRow("full chain.info", "write-id", "00000000-0000-0000-0000-000000000000")]
    [DataRow("full chain.info", "first-restorable-run", "0")]
    [DataRow("full chain.info", "first-restorable-run", "0000000000")]
    [DataRow("full chain.info", "first-restorable-run", "000000001")]
    [DataRow("full chain.info", "as-of", "none")]
    [DataRow("full chain.info", "trimmed-through", "0000000020")]
    [DataRow("full chain.info", "trimmed-through", "0000000020 2026-08-11T02:00:00")]
    [DataRow("full chain.info", "sealed-before", "2026-11-12T02:00:00Z")]
    [DataRow("full chain.info", "sealed-before", "0000000042 9999-12-31T23:59:59.5Z")]
    [DataRow("full chain.info", "sealed-before", "0000000042 02:00Z")]
    [DataRow("full chain.info", "closed", "false")]
    [DataRow("full chain.info", "closed-run", "none")]
    [DataRow("full chain.info", "closed-at", "yesterday")]
    [DataRow("full chain.info", "deleting", "false")]
    [DataRow("full chain.info", "bytes", "-1")]
    [DataRow("full chain.info", "bytes", "9223372036854775808")]
    [DataRow("full chain.info", "retention", "00:00:01")]
    [DataRow("full chain.info", "allowed-clock-offset", "2")]
    public void Read_ValueThatCannotBeRight_IsRefusedAndNamed(string name, string key, string value)
    {
        var (_, text, read) = _files.Single(f => f.Name == name);
        string[] lines = text.TrimEnd('\n').Split('\n');
        int index = Array.FindIndex(lines, l => l.StartsWith(key + "=", StringComparison.Ordinal));
        lines[index] = $"{key}={value}";

        var outcome = read(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
        outcome.Status.ShouldBe(BackupFileReadStatus.Malformed);
        outcome.Problem.ShouldNotBeNull().ShouldStartWith($"Line {index + 1} ('{lines[index]}'): the value of '{key}' is not ");
    }

    // What chain.info can have as long as nothing has changed it: what was found, and each write that was begun since.
    [TestMethod]
    public void BaseFile_NamesEveryWriteThatCanStillArrive_AndNoOther()
    {
        const int Max = BackupBaseFile.MaxPreviousWriteIds;
        Guid[] ids = [.. Enumerable.Range(0, Max + 10).Select(_ => Guid.NewGuid())];
        var file = new BackupBaseFile(_chainId, BackupTargetContent.AllFiles, BackupTestSupport.Reference);
        file.IsOwnWrite(ids[0]).ShouldBeFalse();

        // Without a chain.info.
        file = file.WithWrite(ids[0], null);
        (file.WriteId, file.PreviousWriteIds.Length).ShouldBe((ids[0], 0));
        file = file.WithWrite(ids[1], null).WithWrite(ids[2], null);
        file.PreviousWriteIds.ShouldBe([ids[0], ids[1]]);
        ids[..4].Select(file.IsOwnWrite).ShouldBe([true, true, true, false]);

        // The second one has arrived, so the others cannot any more. Then the last one that was begun.
        file = file.WithWrite(ids[3], ids[1]);
        file.PreviousWriteIds.ShouldBe([ids[1]]);
        file = file.WithWrite(ids[4], ids[3]);
        file.PreviousWriteIds.ShouldBe([ids[3]]);

        // None arrives. The one that was found stays, and the oldest of the others go.
        for (int i = 5; i < ids.Length; i++)
        {
            file = file.WithWrite(ids[i], ids[3]);
            file.PreviousWriteIds.ShouldBe([ids[3], .. ids[Math.Max(4, i - Max + 1)..i]]);
        }

        file.PreviousWriteIds.Length.ShouldBe(Max);
        BackupBaseFile.Parse(file.GetContent()).File.ShouldBe(file);

        // Where none is found, the oldest of all goes.
        var last = file.WithWrite(Guid.NewGuid(), null);
        last.PreviousWriteIds.ShouldBe([.. file.PreviousWriteIds.Skip(1), ids[^1]]);
    }

    [TestMethod]
    public void Read_ValuesInOtherForms_MeanTheSame()
    {
        string text = FullChainInfoText
            .Replace("bytes=183421177", "bytes=+0183421177", StringComparison.Ordinal)
            .Replace(ChainIdText, "{" + ChainIdText + "}", StringComparison.Ordinal);

        BackupChainInfoFile.Parse(BackupTestSupport.WithChecksum(text)).File.ShouldBe(_fullChainInfo);

        var policy = BackupPolicyFile.Parse(Encoding.UTF8.GetBytes(PolicyText.Replace("local,offsite", " Offsite ,\tLOCAL", StringComparison.Ordinal)));
        policy.File.ShouldNotBeNull().Policy.ShouldBe(_policy);
    }

    [TestMethod]
    public void ChainInfo_ValuesThatDoNotGoTogether_AreNeitherReadNorWritten()
    {
        BackupChainInfoFile[] files =
        [
            _fullChainInfo with { AsOf = null, TrimmedThrough = null },
            _fullChainInfo with { FirstRestorableRun = null },
            _fullChainInfo with { TrimmedThrough = new BackupRunBound(43, _fullChainInfo.TrimmedThrough!.Value.Time) },
            _fullChainInfo with { AsOf = null, FirstRestorableRun = null },
            _fullChainInfo with { Bytes = -1 },
            _fullChainInfo with { FirstRestorableRun = 0 },
            _fullChainInfo with { FirstRestorableRun = 10_000_000_000 },
            _fullChainInfo with { SealedBefore = default(BackupRunBound) },
            _fullChainInfo with { Closing = null },
            _fullChainInfo with { Closing = new BackupChainClosing(43, null) },
            new(_chainId, _repositoryId, BackupTargetContent.AllFiles, _policy) { Closing = new BackupChainClosing(1, null) },
        ];

        foreach (var file in files)
            Should.Throw<InvalidOperationException>(() => file.GetContent(_writeId));

        foreach (string line in (string[])["as-of=" + ReferenceText + "\n", "first-restorable-run=0000000012\n"])
            AssertMalformed(NewChainInfoText + line, "come together");

        AssertMalformed(NewChainInfoText + "trimmed-through=0000000020 2026-08-11T02:00:00Z\n", "trimmed through");
        AssertMalformed(FullChainInfoText.Replace("through=0000000020", "through=0000000043", StringComparison.Ordinal), "trimmed through");
        AssertMalformed(FullChainInfoText.Replace("closed=true\n", string.Empty, StringComparison.Ordinal), "without the 'closed' key");
        AssertMalformed(NewChainInfoText + "deleting=true\n", "being deleted");

        static void AssertMalformed(string text, string problem)
        {
            var result = BackupChainInfoFile.Parse(BackupTestSupport.WithChecksum(text));
            result.Status.ShouldBe(BackupFileReadStatus.Malformed);
            result.Problem.ShouldNotBeNull().ShouldContain(problem);
        }
    }

    // The last line is the checksum of every byte before it, in the one form in which it is written.
    [TestMethod]
    public void ChainInfo_WhoseLastLineIsNotItsChecksum_IsMalformed()
    {
        const string valid = FullChainInfoText + FullChainInfoChecksum;
        BackupChainInfoFile.Parse(Encoding.UTF8.GetBytes(valid)).File.ShouldBe(_fullChainInfo);

        AssertMalformed(FullChainInfoText, "has no 'crc32c' key");
        AssertMalformed(FullChainInfoText + NewChainInfoChecksum, "does not end with");
        AssertMalformed(valid + "later=1\n", "does not end with");
        AssertMalformed(valid + "\n", "does not end with");
        AssertMalformed(valid + "# later\n", "does not end with");
        AssertMalformed(valid.TrimEnd('\n'), "does not end with");
        AssertMalformed(valid.TrimEnd('\n') + "\r\n", "does not end with");
        AssertMalformed(FullChainInfoText + " " + FullChainInfoChecksum, "does not end with");
        AssertMalformed(FullChainInfoText + FullChainInfoChecksum.ToUpperInvariant(), "does not end with");
        AssertMalformed(FullChainInfoText + FullChainInfoChecksum.Replace("=", "= ", StringComparison.Ordinal), "does not end with");
        AssertMalformed("\uFEFF" + valid, "does not end with");
        AssertMalformed(valid + FullChainInfoChecksum, "appears again");

        // One more that fits, after the first.
        AssertMalformed(valid + $"crc32c={Crc32C.Compute(Encoding.UTF8.GetBytes(valid)):x8}\n", "appears again");

        // A byte that means nothing is covered as well.
        AssertMalformed("\n" + valid, "does not end with");
        AssertMalformed(valid.Replace("content=all-files", "content=ALL-files", StringComparison.Ordinal), "does not end with");

        static void AssertMalformed(string text, string problem)
        {
            var result = BackupChainInfoFile.Parse(Encoding.UTF8.GetBytes(text));
            result.Status.ShouldBe(BackupFileReadStatus.Malformed, text);
            result.Problem.ShouldNotBeNull().ShouldContain(problem);
        }
    }

    [TestMethod]
    public void ChainInfo_LinesThatAreNotKnown_ComeBeforeTheChecksum()
    {
        byte[] content = BackupTestSupport.WithChecksum(FullChainInfoText + "later=1\n# later\n");
        ToText(BackupChainInfoFile.Parse(content).File.ShouldNotBeNull().GetContent(_writeId)).ShouldBe(ToText(content));

        // In the other files the key is not known.
        BackupPolicyFile.Parse(Encoding.UTF8.GetBytes(PolicyText + "crc32c=00000000\n")).File.ShouldNotBeNull().UnknownLines.ShouldBe(["crc32c=00000000"]);
    }

    [TestMethod]
    public void ChainInfo_WithPolicyValues_ChangesNothingElseButAnUnvalidatedRecord_AndIsEqualIfTheyAreTheSame()
    {
        // The targets are no part of what a chain records.
        _fullChainInfo.WithPolicyValues(new BackupPolicy(_policy.Retention, "another")).ShouldBe(_fullChainInfo);

        var policy = _policy with
        {
            Retention = TimeSpan.FromDays(365),
            TimeValidation = BackupTimeValidation.SystemClock,
            AllowedClockOffset = TimeSpan.FromMinutes(1),
        };

        var changed = _fullChainInfo.WithPolicyValues(policy);

        changed.ShouldNotBe(_fullChainInfo);
        changed.GetContent(_writeId).ShouldBe(BackupTestSupport.WithChecksum(FullChainInfoText.Replace(
            ChainInfoTail, "retention=365.00:00:00\ntime-validation=system-clock\nallowed-clock-offset=00:01:00\n", StringComparison.Ordinal)));

        // The record and the time of the close do not say which clock they are from, and a reference source does not take one of the system clock.
        changed.WithPolicyValues(_policy).ShouldBe(_fullChainInfo with { SealedBefore = null, Closing = new BackupChainClosing(42, null) });
        changed.WithPolicyValues(policy with { Retention = TimeSpan.FromDays(30) }).SealedBefore.ShouldBe(_fullChainInfo.SealedBefore);
    }

    [TestMethod]
    public void Policy_NamesWhatATargetHolds_OnlyIfItIsNotAllFiles()
    {
        const string text = "version=1\ntargets=a:deleted-files-only,b,c:deleted-files-only\nretention=90.00:00:00\n" +
            "time-validation=reference-source\nallowed-clock-offset=00:05:00\n";

        var a = new BackupPolicyTarget("a") { Content = BackupTargetContent.DeletedFilesOnly };
        var c = new BackupPolicyTarget("c") { Content = BackupTargetContent.DeletedFilesOnly };
        var policy = new BackupPolicy(TimeSpan.FromDays(90), c, new BackupPolicyTarget("b"), a);

        ToText(new BackupPolicyFile(policy).GetContent()).ShouldBe(text);
        AssertRead(text, policy);
        AssertRead(text.Replace("targets=a:deleted-files-only,b,", "targets= B : All-Files , A\t:\tDELETED-files-only,", StringComparison.Ordinal), policy);

        // Such targets alone, one and several.
        AssertRead(text.Replace(",b,c:deleted-files-only", string.Empty, StringComparison.Ordinal), new BackupPolicy(TimeSpan.FromDays(90), a));
        AssertRead(text.Replace(",b", string.Empty, StringComparison.Ordinal), new BackupPolicy(TimeSpan.FromDays(90), a, c));

        // The same target with something else is another meaning of the key.
        var result = BackupPolicyFile.Parse(Encoding.UTF8.GetBytes(text + "targets=a,b,c:deleted-files-only\n"));
        result.Problem.ShouldNotBeNull().ShouldContain("appears again with a different value");

        static void AssertRead(string text, BackupPolicy policy)
        {
            var file = BackupPolicyFile.Parse(Encoding.UTF8.GetBytes(text)).File.ShouldNotBeNull();
            file.Policy.ShouldBe(policy);
            BackupPolicyFile.Parse(file.GetContent()).File.ShouldBe(file);
        }
    }

    [TestMethod]
    public void ChainInfo_SaysWhatTheChainHolds()
    {
        var file = new BackupChainInfoFile(_chainId, _repositoryId, BackupTargetContent.DeletedFilesOnly, _policy);
        string text = NewChainInfoText.Replace("content=all-files", "content=deleted-files-only", StringComparison.Ordinal);

        file.GetContent(_writeId).ShouldBe(BackupTestSupport.WithChecksum(text));
        BackupChainInfoFile.Parse(BackupTestSupport.WithChecksum(text)).File.ShouldNotBeNull().Content.ShouldBe(BackupTargetContent.DeletedFilesOnly);
        file.ShouldNotBe(new BackupChainInfoFile(_chainId, _repositoryId, BackupTargetContent.AllFiles, _policy));

        // The values of a policy leave it as it is.
        file.WithPolicyValues(_policy with { Retention = TimeSpan.FromDays(1) }).Content.ShouldBe(BackupTargetContent.DeletedFilesOnly);

        Should.Throw<ArgumentException>(() => new BackupChainInfoFile(_chainId, _repositoryId, (BackupTargetContent)2, _policy));
    }

    [TestMethod]
    public void ChainInfo_EveryWrite_IsGivenAnIdOfItsOwn()
    {
        var file = BackupChainInfoFile.Parse(BackupTestSupport.WithChecksum(FullChainInfoText)).File.ShouldNotBeNull();
        var writeId = Guid.NewGuid();
        byte[] content = file.GetContent(writeId);

        // The ID that was read is not written again, and nothing else is changed.
        content.ShouldBe(BackupTestSupport.WithChecksum(FullChainInfoText.Replace(WriteIdText, writeId.ToString("D"), StringComparison.Ordinal)));
        BackupChainInfoFile.Parse(content).File.ShouldBe(file with { WriteId = writeId });

        Should.Throw<ArgumentException>(() => file.GetContent(Guid.Empty));
        new BackupChainInfoFile(_chainId, _repositoryId, BackupTargetContent.AllFiles, _policy).WriteId.ShouldBe(Guid.Empty);
    }

    [TestMethod]
    public void Policy_TooLargeForAFile_IsNotWritten()
    {
        string[] ids = [.. Enumerable.Range(0, 1100).Select(i => $"{i:D64}")];
        var file = new BackupPolicyFile(new BackupPolicy(TimeSpan.FromDays(1), ids[0], ids[1..]));

        Should.Throw<InvalidOperationException>(() => file.GetContent());
    }

    [TestMethod]
    public void EmptyIds_AndUndefinedContent_AreRefused()
    {
        Should.Throw<ArgumentException>(() => new BackupCursorFile(Guid.Empty, BackupTargetContent.AllFiles, BackupTestSupport.Reference));
        Should.Throw<ArgumentException>(() => new BackupCursorFile(_chainId, (BackupTargetContent)2, BackupTestSupport.Reference));
        Should.Throw<ArgumentException>(() => new BackupBaseFile(Guid.Empty, BackupTargetContent.AllFiles, BackupTestSupport.Reference));
        Should.Throw<ArgumentException>(() => new BackupBaseFile(_chainId, (BackupTargetContent)2, BackupTestSupport.Reference));
        Should.Throw<ArgumentException>(() => new BackupChainInfoFile(Guid.Empty, _repositoryId, BackupTargetContent.AllFiles, _policy));
        Should.Throw<ArgumentException>(() => new BackupChainInfoFile(_chainId, Guid.Empty, BackupTargetContent.AllFiles, _policy));
    }

    // The outcome for the lines before the checksum, which is made to fit. A rewrite must have one that does.
    private static Outcome ReadChainInfo(byte[] body)
    {
        return GetOutcome(BackupChainInfoFile.Parse(BackupTestSupport.WithChecksum(body)), f =>
        {
            byte[] content = f.GetContent(f.WriteId);
            int length = content.AsSpan().LastIndexOf("crc32c="u8);
            content.ShouldBe(BackupTestSupport.WithChecksum(content[..length]));

            return content[..length];
        });
    }

    private static string ToText(byte[] content) => Encoding.UTF8.GetString(content);

    private static Outcome GetOutcome<T>(BackupFileReadResult<T> result, Func<T, byte[]> getContent) where T : class
    {
        (result.File is null).ShouldBe(result.Status is not BackupFileReadStatus.Valid);
        (result.Problem is null).ShouldBe(result.Status is BackupFileReadStatus.Valid);

        return new(result.Status, result.Problem, result.File is { } file ? ToText(getContent(file)) : null);
    }

    private sealed record Outcome(BackupFileReadStatus Status, string? Problem, string? Rewritten);
}
