using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Journal;

namespace FulcrumFS;

// What the review of the backup's formats and of the refusal of a chain found, and what has to hold of it.
[PrefixTestClass]
public sealed class BackupFormatReviewTests
{
    private const string IdText = "c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8";
    private const string InfoText = "version=3\nread-compat-version=3\nclean-compat-version=3\nid=" + IdText + "\ncreated=2026-11-12T10:20:30.1234567Z\n";

    private static readonly BackupPolicy _policy = new(TimeSpan.FromDays(90), "local");

    public required TestContext TestContext { get; set; }

    // Without its mark the info file of a chain is that of a repository, and only the chain.info beside it tells.
    [TestMethod]
    [DataRow(InfoText)]
    [DataRow(InfoText + "backup-chaio=true\n")]
    public async Task ChainWhoseInfoFileLostItsMark_BesideItsChainInfo_IsNotServed(string infoText)
    {
        var h = CreateChain(infoText, out _);

        await using var reader = FileRepo.OpenReadOnly(h.BaseDirectory);
        await Should.ThrowAsync<Exception>(() => reader.EnsureInitializedAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(InfoText)]
    [DataRow(InfoText + "backup-chaio=true\n")]
    public async Task ChainWhoseInfoFileLostItsMark_BesideItsChainInfo_IsNotTakenOver(string infoText)
    {
        var h = CreateChain(infoText, out _);
        string before = Snapshot(h);

        await using (var repo = FileRepoTestHarness.NewRepo(h))
        {
            try
            {
                await repo.EnsureCreatedAsync(TestContext.CancellationToken);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
            }
        }

        (Snapshot(h) == before).ShouldBeTrue("something in the directory was created or changed");
    }

    [TestMethod]
    public async Task ChainMark_LostByOneChange_IsNeverLostByACut_AndTheChainIsRefusedAllTheSame()
    {
        byte[] content = Encoding.UTF8.GetBytes(InfoFile.CreateNewForBackupChain(Guid.Parse(IdText), DateTime.UnixEpoch).GetText());
        var h = CreateChain(null, out _);
        int cuts = 0;
        int flips = 0;

        for (int i = 0; i < content.Length; i++)
        {
            if (InfoFile.Parse(content.AsSpan(0, i)) is { Status: InfoFileReadStatus.Valid, File.IsBackupChain: false })
                cuts++;

            await ShouldBeRefusedWithAsync(content[..i], $"cut at {i}");

            for (int bit = 0; bit < 8; bit++)
            {
                byte[] flipped = [.. content];
                flipped[i] ^= (byte)(1 << bit);

                if (InfoFile.Parse(flipped) is { Status: InfoFileReadStatus.Valid, File.IsBackupChain: false })
                    flips++;

                await ShouldBeRefusedWithAsync(flipped, $"bit {bit} of byte {i} flipped");
            }
        }

        TestContext.WriteLine($"{content.Length} bytes: the mark is lost, and the file valid, by {cuts} of the cuts and {flips} of the {content.Length * 8} bits");
        cuts.ShouldBe(0);

        async Task ShouldBeRefusedWithAsync(byte[] infoFile, string what)
        {
            File.WriteAllBytes(h.Layout.InfoFilePath.PathExport, infoFile);

            Should.Throw<Exception>(() => h.Layout.ReadAnyInfoFile(), what);
            Should.Throw<NotSupportedException>(() => h.Layout.PrepareForCreate(), what);
            await Should.ThrowAsync<Exception>(async () => await new RepoReadOnlyAccess(h.BaseDirectory).EnsureOpenAsync(default), what);
        }
    }

    // Every state of the info file of a chain in which it is refused, by every way to open the directory, with nothing changed in it.
    [TestMethod]
    [DataRow(InfoText)]
    [DataRow(InfoText + "backup-chaio=true\n")]
    [DataRow(InfoText + "backup-cha")]
    [DataRow(InfoText + "upgrading=true\n")]
    [DataRow("version=2\nread-compat-version=1\nclean-compat-version=2\n")]
    [DataRow("version=1\n")]
    [DataRow("version=4\nread-compat-version=3\nclean-compat-version=4\n")]
    [DataRow("version=4\nread-compat-version=3\nclean-compat-version=3\nbackup-chain=true\n")]
    [DataRow(InfoText + "backup-chain=true\n")]
    [DataRow(InfoText + "backup-chain=true\nbackup-policy=true\nupgrading=true\ndetaching=true\n")]
    [DataRow(InfoText + "BACKUP-Chain = TRUE\n")]
    [DataRow(InfoText + "backup-chain=true\nbackup-chain=true\n")]
    [DataRow(InfoText + "backup-chain=true\nbackup-chain=false\n")]
    [DataRow(InfoText + "backup-chain=false\n")]
    [DataRow(InfoText + "backup-chain\n")]
    [DataRow(InfoText + "# later\nlater=1\nbackup-chain=true\nother=a = b\n")]
    [DataRow("\uFEFFbackup-chain=true\r\n" + InfoText)]
    [DataRow("version=2\nread-compat-version=1\nclean-compat-version=2\nbackup-chain=true\n")]
    [DataRow("version=1\nbackup-chain=true\n")]
    [DataRow("version=4\nread-compat-version=4\nclean-compat-version=4\nbackup-chain=true\n")]
    [DataRow("")]
    [DataRow("\0\0\0\0\0\0\0\0")]
    [DataRow(null)]
    public async Task Chain_InAnyStateOfItsInfoFile_IsRefusedByEveryWayToOpenIt_AndNothingIsChanged(string? infoText)
    {
        var h = CreateChain(infoText, out var file);
        string before = Snapshot(h);

        foreach (bool allowUpgrade in new[] { false, true })
        {
            await using var repo = FileRepoTestHarness.NewRepo(h, configure: o =>
            {
                o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(1);

                if (allowUpgrade)
                    o.MinimumFormatVersion = RepoFormatVersion.Latest;
            });

            await ShouldBeRefusedAsync(() => repo.EnsureCreatedAsync(TestContext.CancellationToken));
            await ShouldBeRefusedAsync(() => repo.EnsureInitializedAsync(TestContext.CancellationToken));
            await ShouldBeRefusedAsync(async () => await repo.GetAsync(file, TestContext.CancellationToken));
            await ShouldBeRefusedAsync(async () => await repo.SetBackupPolicyAsync(_policy, cancellationToken: TestContext.CancellationToken));
        }

        await using (var reader = FileRepo.OpenReadOnly(h.BaseDirectory))
        {
            await ShouldBeRefusedAsync(() => reader.EnsureInitializedAsync(TestContext.CancellationToken));
            await ShouldBeRefusedAsync(async () => await reader.GetAsync(file, TestContext.CancellationToken));
        }

        await ShouldBeRefusedAsync(() => Task.FromResult(FileRepo.DryRunUpgrade(h.BaseDirectory)));

        (Snapshot(h) == before).ShouldBeTrue("something in the directory was created or changed");
    }

    // Its mark is not read, since the info file of a newer format is not interpreted beyond its versions. The chain.info beside it tells.
    [TestMethod]
    public async Task ChainOfANewerFormat_ThatVersion3MayRead_IsNotServedAsARepository()
    {
        var h = CreateChain("version=4\nread-compat-version=3\nclean-compat-version=4\nbackup-chain=true\n", out _);

        await using var reader = FileRepo.OpenReadOnly(h.BaseDirectory);
        (await Should.ThrowAsync<NotSupportedException>(() => reader.EnsureInitializedAsync(TestContext.CancellationToken))).Message.ShouldContain("'chain.info'");
    }

    // "A file of a newer version is refused, and nothing else in it is interpreted" (the plan's 9.2).
    [TestMethod]
    public void NewerVersion_WithALineOfAnotherForm_IsNotSupported()
    {
        byte[] content = "version=2\n[targets]\nlocal\n"u8.ToArray();

        BackupPolicyFile.Parse(content).Status.ShouldBe(BackupFileReadStatus.NotSupported);
        BackupSequenceFile.Parse(content).Status.ShouldBe(BackupFileReadStatus.NotSupported);
        BackupCursorFile.Parse(content).Status.ShouldBe(BackupFileReadStatus.NotSupported);
        BackupBaseFile.Parse(content).Status.ShouldBe(BackupFileReadStatus.NotSupported);
        BackupChainInfoFile.Parse(content).Status.ShouldBe(BackupFileReadStatus.NotSupported);
    }

    // Without a date it would be one of the day on which it is read.
    [TestMethod]
    [DataRow("02:00:00Z")]
    [DataRow("02:00Z")]
    [DataRow("2am Z")]
    [DataRow("2026-11-13")]
    [DataRow("2026-11-13T02:00:00")]
    [DataRow("2026-11-13 02:00:00Z")]
    [DataRow("2026-11-13T02:00Z")]
    [DataRow("2026-11-13T02:00:00.5Z")]
    [DataRow("2026-11-13T02:00:00+02:00")]
    public void ChainInfo_TimeInAnotherFormThanTheOneThatIsWritten_IsRefused(string time)
    {
        AssertRefused($"closed=true\nclosed-at={time}\n", "closed-at");
        AssertRefused($"as-of=0000000042 {IdText}\nfirst-restorable-run=0000000012\ntrimmed-through=0000000020 {time}\n", "trimmed-through");
        AssertRefused($"as-of=0000000042 {IdText}\nfirst-restorable-run=0000000012\nsealed-before=0000000020 {time}\n", "sealed-before");

        static void AssertRefused(string lines, string key)
        {
            var result = ParseChainInfoWith(lines);
            result.Status.ShouldBe(BackupFileReadStatus.Malformed);
            result.Problem.ShouldNotBeNull().ShouldContain($"the value of '{key}' is not");
        }
    }

    // The offset is the last key of the policy, and what is left of it must not be another time.
    [TestMethod]
    public void KeyFile_CutShortInItsLastLine_IsNotReadAsAnotherValue()
    {
        var policy = _policy with { AllowedClockOffset = TimeSpan.FromMinutes(15) };
        byte[] policyContent = new BackupPolicyFile(policy).GetContent();
        byte[] chainContent = new BackupChainInfoFile(Guid.NewGuid(), Guid.NewGuid(), BackupTargetContent.AllFiles, policy).GetContent(Guid.NewGuid());
        var wrong = new List<string>();

        for (int cut = 1; cut < policyContent.Length; cut++)
        {
            if (BackupPolicyFile.Parse(policyContent.AsSpan(0, policyContent.Length - cut)).File is { } file && file.Policy != policy)
                wrong.Add($"policy less {cut} bytes: {file.Policy.AllowedClockOffset}");
        }

        for (int cut = 1; cut < chainContent.Length; cut++)
        {
            if (BackupChainInfoFile.Parse(chainContent.AsSpan(0, chainContent.Length - cut)).File is { } file && file.AllowedClockOffset != policy.AllowedClockOffset)
                wrong.Add($"chain.info less {cut} bytes: {file.AllowedClockOffset}");
        }

        wrong.ShouldBeEmpty();
    }

    // A key that is not known is harmless by the rules, so without the checksum the record would not be there any more.
    [TestMethod]
    public void ChainInfo_OneBitChangedInTheKeyOfTheTrim_DoesNotAllowASpanThatWasTrimmed()
    {
        var chain = NewChainInfo() with
        {
            FirstRestorableRun = 12,
            AsOf = BackupTestSupport.Reference,
            TrimmedThrough = new BackupRunBound(20, new DateTime(2026, 8, 11, 2, 0, 0, DateTimeKind.Utc)),
        };

        RestoreSpanCheck.Check(chain, [], 15, 42).ShouldBe(RestoreSpanProblem.Trimmed);

        byte[] content = chain.GetContent(Guid.NewGuid());
        content[content.AsSpan().IndexOf("trimmed-through"u8)] ^= 1;
        var result = BackupChainInfoFile.Parse(content);

        result.Status.ShouldBe(BackupFileReadStatus.Malformed);
        result.Problem.ShouldNotBeNull().ShouldContain("'crc32c'");
    }

    [TestMethod]
    [DataRow("90")]
    [DataRow("90.0:0")]
    [DataRow("90.00:00")]
    [DataRow("90.0:00:00")]
    [DataRow("90.00:00:0")]
    [DataRow("90:00:00:00")]
    [DataRow("90.00:00:00.")]
    [DataRow("90.00:00:00.5")]
    public void Retention_InAnotherFormThanDaysAndATime_IsRefused(string retention)
    {
        string text = Encoding.UTF8.GetString(new BackupPolicyFile(_policy).GetContent()).Replace("90.00:00:00", retention, StringComparison.Ordinal);
        BackupPolicyFile.Parse(Encoding.UTF8.GetBytes(text)).Problem.ShouldNotBeNull().ShouldContain("the value of 'retention' is not");
    }

    // A later version that lists a key in "requires" of a cursor, a base file or seq is not heard by this one, and the key is carried on.
    [TestMethod]
    public void Requires_InACursor_IsIgnoredAndCarriedOver_AsThePlanSays()
    {
        var cursor = new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.AllFiles, BackupTestSupport.Reference);
        byte[] content = [.. cursor.GetContent(), .. "requires=lane\nlane=2\n"u8];

        var file = BackupCursorFile.Parse(content).File.ShouldNotBeNull();
        (file with { AsOf = new ChangeSetReference(43, Guid.NewGuid()) }).UnknownLines.ShouldBe(["requires=lane", "lane=2"]);
    }

    // A close records the run that the chain is as of. A trim's record of sealed runs is not held to it: see BackupChainInfoChecksumTests.
    [TestMethod]
    [DataRow("closed=true\nclosed-run=0000000042\n", "closed at a run")]
    [DataRow("as-of=0000000042 " + IdText + "\nfirst-restorable-run=0000000012\nclosed=true\nclosed-run=0000000043\n", "closed at a run")]
    public void ChainInfo_RunsThatContradictAsOf_AreRefused(string lines, string problem)
    {
        var result = ParseChainInfoWith(lines);
        result.Status.ShouldBe(BackupFileReadStatus.Malformed);
        result.Problem.ShouldNotBeNull().ShouldContain(problem);
    }

    // An apply that ended between its manifest and chain.info leaves a manifest after as-of, which is the newest run that a trim can record.
    [TestMethod]
    [DataRow("sealed-before=0000000043 2026-11-12T02:00:00Z\n")]
    [DataRow("closed=true\nclosed-run=0000000042\n")]
    [DataRow("closed=true\nclosed-run=0000000041\n")]
    public void ChainInfo_RunsThatCanBeWritten_AreRead(string lines)
    {
        ParseChainInfoWith("as-of=0000000042 " + IdText + "\nfirst-restorable-run=0000000012\n" + lines).Status.ShouldBe(BackupFileReadStatus.Valid);
    }

    // The line that slice P0 took out of the record format: what a record that holds one is read as.
    [TestMethod]
    public void RecordWithTheRemovedLine_IsDamaged_AndItsOtherLinesAreRead()
    {
        var first = Guid.CreateVersion7();
        var last = Guid.CreateVersion7();
        byte[] content = Encoding.ASCII.GetBytes($"FULCRUMFS RECORD 1\nD {first:D}\nS {Guid.CreateVersion7():D} 0000000042\nD {last:D}\n");

        var reader = new JournalRecordReader(content);
        reader.IsDamaged.ShouldBeTrue();

        var lines = new List<JournalLine>();

        while (reader.MoveNext())
            lines.Add(reader.Current);

        lines.ShouldBe([JournalLine.Delete(first), JournalLine.Delete(last)]);
    }

    private static BackupChainInfoFile NewChainInfo() => new(Guid.Parse(IdText), Guid.NewGuid(), BackupTargetContent.AllFiles, _policy);

    // The chain.info of a new chain with more lines and the checksum that belongs to it.
    private static BackupFileReadResult<BackupChainInfoFile> ParseChainInfoWith(string lines)
    {
        string text = Encoding.UTF8.GetString(NewChainInfo().GetContent(Guid.NewGuid()));
        text = text.Insert(text.LastIndexOf("crc32c=", StringComparison.Ordinal), lines);

        return BackupChainInfoFile.Parse(BackupTestSupport.WithChecksum(text));
    }

    // What a chain of a file-system target has: the info file, chain.info, the directories and one group.
    private static RepoOwnerTestHarness CreateChain(string? infoText, out FileId file)
    {
        var h = new RepoOwnerTestHarness();
        string directory = h.BaseDirectory.PathExport;

        file = FileId.CreateSequential();
        RepoOwnerTestHarness.CreateGroup(h.Layout, file.Guid);
        File.WriteAllBytes(Path.Combine(directory, "chain.info"), NewChainInfo().GetContent(Guid.NewGuid()));

        foreach (string name in (string[])["indeterminate", "backups", "temp"])
            Directory.CreateDirectory(Path.Combine(directory, name));

        if (infoText is not null)
            File.WriteAllText(h.Layout.InfoFilePath.PathExport, infoText);

        return h;
    }

    private static async Task ShouldBeRefusedAsync(Func<Task> open)
    {
        var ex = await Should.ThrowAsync<Exception>(open);

        // An operation that finds no info file tries again until its wait runs out.
        (ex is NotSupportedException or InvalidDataException or InvalidOperationException or DirectoryNotFoundException or TimeoutException)
            .ShouldBeTrue(ex.ToString());
    }

    // The files with their content, and the times of files and directories, that of the base directory included.
    private static string Snapshot(RepoOwnerTestHarness h)
    {
        string directory = h.BaseDirectory.PathExport;
        var times = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories).Append(directory).Order(StringComparer.Ordinal)
            .Select(d => $"{Path.GetRelativePath(directory, d)} {Directory.GetLastWriteTimeUtc(d).Ticks} {Directory.GetCreationTimeUtc(d).Ticks}");

        return RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory) + "\n" + string.Join("\n", times);
    }
}
