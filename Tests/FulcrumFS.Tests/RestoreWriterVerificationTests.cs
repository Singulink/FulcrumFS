using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The second review of the restore writer: what a restore says of a chain that is damaged or half written, against what the restored repository gives. A test
// whose name begins with "Finding" says what should hold and fails as long as it does not.
[PrefixTestClass]
public sealed class RestoreWriterVerificationTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    private static RestoreEnd Lost => RestoreEnd.LiveRepositoryIsLost;

    // --- A committed manifest that is damaged while its plan is still there ---

    // The apply ended between its manifest and the deletion of its plan, and the manifest was damaged later. The run is committed, so the database can reference
    // what it added, and a gap leaves out nothing that the chain holds.
    [TestMethod]
    [DataRow("nothing")]
    [DataRow("mismatch")]
    public async Task Finding_DamagedManifestBesideItsPlan_LeavesOutWhatItsRunAdded(string what)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old"]);
        await h.Chain.ApplyAsync(2, "A added", BackupTestApplyStep.ManifestCommitted);
        string key = BackupChainLayout.GetManifestKey(2);

        if (what is "nothing")
            await h.Chain.ReplaceAsync(key, []);
        else
            h.Target.Opened = (info, _) => info.Key == key ? info with { Crc32C = 1 } : info;

        var result = await h.RestoreAsync(2, Lost);
        Describe(result);
        h.RestoredFiles().ShouldContain("added");
    }

    // --- What shows when something is left out ---

    // The chain keeps the first generation of a variant because an alias names it. With the second left out, the first is what a reader gets for the variant.
    [TestMethod]
    public async Task Finding_DamagedVariantWithAnOlderGeneration_ReadsAsTheOldContent()
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup(
            "x", ("$main.txt", "main"), ("thumb.txt", "old thumb"), ("thumb@1.txt", "new thumb"),
            (RepoGroupEntryName.Alias("same", 0, "thumb", 0, ".txt"), string.Empty));

        await h.Chain.BaseAsync(1, ["x"]);
        Damage(h, h.Chain.KeyOf("x", "thumb@1.txt"));

        Describe(await h.RestoreAsync(2, 1));
        (await ReadAsync(h, "x", "same")).ShouldBe("old thumb");
        (await ReadAsync(h, "x", "thumb")).ShouldNotBe("old thumb");
    }

    // Somebody has put a second main file into the group. If the chain's own is left out, the other one is the file.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Finding_DamagedMainFileBesideAnotherOne_ReadsAsTheOther(bool isIndeterminate)
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("x", ("$main.jpg", "foreign"), ("$main.txt", "main"), ("thumb.txt", "thumb"));
        await h.Chain.BaseAsync(1, ["old", "x"], isIndeterminate ? ["x"] : []);
        Damage(h, h.Chain.KeyOf("x", "$main.txt"));

        var result = await h.RestoreAsync(2, 1);
        Describe(result);

        (await ReadAsync(h, "x", null)).ShouldBeNull();
        h.RestoredFiles().ShouldBe(isIndeterminate ? ["old"] : ["old", "x"]);

        if (!isIndeterminate)
            h.Layout.GetGroupDirectory(h.Chain["x"]).GetChildFiles().Select(f => f.Name).ShouldBe(["thumb.txt"]);

        result.MissingFiles.ShouldBe([new FileId(h.Chain["x"])]);
        (result.RestoredFiles, result.RestoredBytes).ShouldBe((1, "content of old".Length + (isIndeterminate ? 0 : "thumb".Length)));

        result.FileProblems.Select(p => (p.Kind, p.EntryName, p.OtherEntryName)).ShouldBe(
            [(RestoreFileProblemKind.DamagedContent, "$main.txt", null), (RestoreFileProblemKind.DuplicateEntry, "$main.jpg", "$main.txt")]);
    }

    // --- The size ---

    // An interrupted trim has left the group of a file that was deleted, and an old file of the same length is lost.
    [TestMethod]
    [DataRow("lost!")]
    [DataRow("lost")]
    public async Task Finding_LostFile_IsHiddenByWhatAnInterruptedTrimHasLeft(string content)
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("deleted", ("$main.txt", "12345"));
        h.Chain.SetGroup("lost", ("$main.txt", content));
        await h.Chain.BaseAsync(1, ["old", "deleted", "lost"]);
        await h.Chain.ApplyAsync(2, "D deleted");
        await h.Chain.ApplyAsync(3);

        await h.Chain.SetInfoAsync(i => i with { TrimmedThrough = new BackupRunBound(2, RestoreTestHarness.Hour(2)), Bytes = i.Bytes - 5 });
        (await h.RestoreAsync(3, 3)).SizeCheck.ShouldBe(RestoreSizeCheck.Passed);
        h.UseNewDestination();

        await h.Chain.LoseGroupAsync("lost");
        var result = await h.RestoreAsync(3, 3);
        Describe(result);
        h.RestoredFiles().ShouldBe(["old"]);

        // What the trim has subtracted is known: its manifest is still there for as long as a group of it is.
        result.SizeCheck.ShouldBe(RestoreSizeCheck.BytesMissing);
        result.MissingBytes.ShouldBe(content.Length);

        // If the manifest is damaged that says what the trim has left, nothing can be compared but a loss that is larger than that.
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), []);
        h.UseNewDestination();
        (await h.RestoreAsync(3, 3)).SizeCheck.ShouldBe(RestoreSizeCheck.NotCheckedDamagedRecord);

        await h.Chain.LoseGroupAsync("deleted");
        h.UseNewDestination();
        result = await h.RestoreAsync(3, 3);
        (result.SizeCheck, result.MissingBytes).ShouldBe((RestoreSizeCheck.BytesMissing, content.Length));
    }

    // What the size is on chains that nothing is wrong with: applies that ended at each of their calls and were gone on with.
    [TestMethod]
    public async Task Note_SizeAfterAppliesThatWereGoneOnWith()
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=base 1", "a.png=one");
        var deleted = h.AddToBase(2, "$main.txt=base 2");
        var changed = h.AddToBase(3, "$main.txt=base 3", "a.png=one");
        var added = BackupTestSupport.MakeFile(4, 4);

        h.SetGroup(changed, RepoGroupPlace.Files, "$main.txt=base 3", "a@1.png=longer than one");
        h.SetGroup(added, RepoGroupPlace.Files, "$main.txt=added", "a.png=thumb");
        h.Seal(ChangeSetLine.Added(added), ChangeSetLine.Deleted(deleted), ChangeSetLine.VariantChanged(changed, "a"));

        var checks = new List<RestoreSizeCheck>();

        for (int end = 1; ; end++)
        {
            await h.MakeBaseAsync(new FakeBackupTarget(end));
            await h.OpenOwnerAsync();
            int calls = await PassWithCrashAsync(h, 2, end);
            await h.OpenOwnerAsync();
            await h.ShouldSucceedAsync(because: $"call {end}");

            var owners = new RepoOwnerTestHarness(createDirectory: false);
            var result = await new RestoreWriter(h.Target, h.Address, 2, Lost, RestoreIdentity.Replace, owners.BaseDirectory).RunAsync(Token);
            checks.Add(result.SizeCheck);
            result.FileProblems.ShouldBeEmpty();
            result.MissingFiles.ShouldBeEmpty();
            owners.Root.Delete(recursive: true);

            if (calls < end)
                break;
        }

        TestContext.WriteLine(string.Join(", ", checks.GroupBy(c => c).Select(g => $"{g.Key} {g.Count()}")));
        checks[^1].ShouldBe(RestoreSizeCheck.Passed);
    }

    // --- One file that cannot be read ---

    // A bad sector: the file cannot be read, every time, and the rest of the chain can.
    [TestMethod]
    [DataRow(nameof(BackupTargetErrorKind.Unreachable))]
    [DataRow(nameof(BackupTargetErrorKind.AccessDenied))]
    public async Task Finding_OneFileThatCannotBeRead_KeepsEveryOtherFileFromBeingRestored(string kind)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x", "y", "z"]);
        string key = h.Chain.KeyOf("y", "$main.txt");

        h.Target.Calling = (operation, k) =>
        {
            if (operation is "Read" && k == key)
                throw new BackupTargetException(Enum.Parse<BackupTargetErrorKind>(kind), "The device reports a CRC error.");
        };

        var result = await h.RestoreAsync(2, 1);
        result.MissingFiles.ShouldBe([new FileId(h.Chain["y"])]);
        h.RestoredFiles().ShouldBe(["x", "z"]);
        var problem = result.FileProblems.ShouldHaveSingleItem();
        problem.Kind.ShouldBe(RestoreFileProblemKind.UnreadableContent);
        problem.Message.ShouldContain("CRC error");
    }

    // A second reading for which the target has no checksum does not make the content right that failed the first.
    [TestMethod]
    public async Task Finding_SecondCopyWithoutAChecksum_IsTakenForGood()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "x"]);
        string key = h.Chain.KeyOf("x", "$main.txt");
        h.Target.Opened = (info, openings) => info.Key == key ? info with { Crc32C = openings is 1 ? 1 : null } : info;

        var result = await h.RestoreAsync(2, 1);
        Describe(result);
        result.FileProblems.ShouldNotBeEmpty();

        // Content that has the checksum that was given first is right, and was checked.
        uint? checksum = null;
        h.UseNewDestination();
        h.Target.Opened = (info, openings) =>
        {
            if (info.Key != key)
                return info;

            checksum ??= info.Crc32C;
            return openings is 1 ? info with { Length = 1 } : info with { Crc32C = null };
        };

        result = await h.RestoreAsync(2, 1);
        checksum.ShouldNotBeNull();
        (result.RestoredFiles, result.FilesWithoutChecksum, result.FileProblems.Count).ShouldBe((2, 0, 0));
    }

    // Nothing that the target gives is what it says it is.
    [TestMethod]
    public async Task Finding_ChainOfWhichNothingCanBeRestored_IsASuccess()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x", "y", "z"]);
        h.Target.Opened = (info, _) => info.Key.StartsWith("files/", StringComparison.Ordinal) ? info with { Crc32C = 1 } : info;
        RestoreResult? result = null;

        try
        {
            result = await h.RestoreAsync(2, 1);
        }
        catch (BackupTargetException)
        {
        }

        if (result is not null)
            Describe(result);

        result.ShouldBeNull();
        h.ShouldBeNoRepository();
    }

    // --- Entries that are skipped ---

    [TestMethod]
    [DataRow("$deleted", false)]
    [DataRow("$deleted", true)]
    [DataRow("notes~later", true)]
    [DataRow("a.b.rebase", true)]
    public async Task Restore_GroupOfSkippedEntriesOnly_IsMissing(string name, bool isIndeterminate)
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("x", (name, string.Empty));
        await h.Chain.BaseAsync(1, ["old", "x"], isIndeterminate ? ["x"] : []);

        var result = await h.RestoreAsync(2, 1);
        Describe(result);
        result.MissingFiles.ShouldBe([new FileId(h.Chain["x"])]);
        h.RestoredFiles().ShouldBe(["old"]);
        h.IndeterminateFiles().Files.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Restore_DeletionMarkerBesideLiveVariantsOfAnIndeterminateFile_IsPutToTheResolver()
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("x", ("$deleted", string.Empty), ("$main.txt", "main"), ("thumb.txt", "thumb"));
        await h.Chain.BaseAsync(1, ["x"], ["x"]);
        var result = await h.RestoreAsync(2, 1);
        result.FileProblems.ShouldHaveSingleItem().Kind.ShouldBe(RestoreFileProblemKind.DeletionMarker);

        var resolver = new TestFileResolver();

        await using (var repo = FileRepoTestHarness.NewRepo(h.Owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver))
            await repo.RunHousekeepingAsync(Token);

        resolver.Asked.ShouldBe([h.Chain["x"]]);
        (await ReadAsync(h, "x", null)).ShouldBe("main");
        (await ReadAsync(h, "x", "thumb")).ShouldBe("thumb");
    }

    // --- Variants that an apply was changing, for changes of every kind ---

    // Groups changed at random by the variant operations and the tidy, and an apply that ends at each of its calls. A variant that was live before and after can
    // read as either, as one that it was between the two if an alias keeps that, can be missing, which the result says of an unfinished backup, or is named.
    [TestMethod]
    [DataRow(1, 3)]
    public async Task Restore_ApplyThatEndedWhileVariantsChangedAtRandom_NeverGivesOtherContent(int firstSeed, int seeds)
    {
        var problems = new List<string>();
        int restores = 0, missing = 0, named = 0, same = 0, between = 0;

        for (int seed = firstSeed; seed < firstSeed + seeds; seed++)
        {
            await using var h = await CreateAsync();
            var random = new Random(seed);
            var files = new List<(Guid Id, BackupGroupModel Before, BackupGroupModel After)>();
            var lines = new List<ChangeSetLine>();

            for (ushort i = 1; i <= 12; i++)
            {
                var before = BackupGroupModel.Create("$main.txt=main");

                for (int k = 0; k < 6; k++)
                    BackupGroupHistory.Change(before, [], random, withDamage: false);

                before = BackupGroupHistory.Tidied(before);
                var after = before.Clone();
                var changed = new HashSet<string>();

                for (int k = random.Next(4, 24); k > 0; k--)
                    BackupGroupHistory.Change(after, changed, random, withDamage: false);

                var id = h.AddToBase(i, [.. before.Files.Select(f => $"{f.Key}={f.Value}")]);
                files.Add((id, before, after));
                lines.AddRange(changed.Select(v => ChangeSetLine.VariantChanged(id, v)));
                h.SetGroup(id, RepoGroupPlace.Files, after);
            }

            h.Seal(lines);

            for (int end = 1; ; end += 3)
            {
                await h.MakeBaseAsync(new FakeBackupTarget(end));
                await h.OpenOwnerAsync();

                if (await PassWithCrashAsync(h, 2, end) < end)
                    break;

                var owners = new RepoOwnerTestHarness(createDirectory: false);
                var result = await new RestoreWriter(h.Target, h.Address, 2, Lost, RestoreIdentity.Replace, owners.BaseDirectory).RunAsync(Token);
                restores++;

                await using (var repo = FileRepoTestHarness.NewRepo(owners))
                {
                    await repo.EnsureInitializedAsync(Token);

                    foreach (var (id, before, after) in files)
                    {
                        foreach (string variant in new[] { "a", "b", "c" })
                        {
                            string? read = await ReadAsync(repo, id, variant);
                            bool isNamed = result.FileProblems.Any(p => p.FileId.Guid == id && p.VariantId == variant);

                            if (isNamed)
                                named++;
                            else if (read == before.Read(variant) || read == after.Read(variant))
                                same++;
                            else if (read is null && result.SizeCheck is RestoreSizeCheck.NotCheckedUnfinishedBackup)
                                missing++;
                            else if (after.Files.Any(f => f.Value == read && RepoGroupEntry.Parse(f.Key).VariantId == variant))
                                between++;
                            else
                                problems.Add(
                                    $"seed {seed}, call {end}, {result.SizeCheck}, {string.Join(' ', before.Names)} -> {string.Join(' ', after.Names)}: {variant} was " +
                                    $"{before.Read(variant)}, is {after.Read(variant)}, reads as {read} in " +
                                    $"[{string.Join(' ', owners.Layout.GetGroupDirectory(id).GetChildFiles().Select(f => f.Name))}]");
                        }
                    }
                }

                owners.Root.Delete(recursive: true);
            }
        }

        TestContext.WriteLine($"{restores} restores: {same} as before or after, {named} named, {between} as in between, {missing} missing and not named, {problems.Count} other");
        TestContext.WriteLine(string.Join("\n", problems.Take(8)));
        problems.ShouldBeEmpty();
        named.ShouldBeGreaterThan(5);
    }

    private static RestoreWriterTestHarness CreateHarness()
    {
        return new(new FakeBackupTargetTestHost(new FakeBackupTarget(1) { KeepsChecksums = true }, null), hasChecksums: true);
    }

    private static void Damage(RestoreWriterTestHarness h, string key)
    {
        h.Target.Opened = (info, _) => info.Key == key ? info with { Crc32C = 1 } : info;
    }

    private static async Task<int> PassWithCrashAsync(BackupApplyTestHarness h, long run, int end)
    {
        int calls = 0;

        h.Fake.Calling = _ =>
        {
            if (++calls == end)
                h.Fake.CrashWriter(h.Address);

            return Task.CompletedTask;
        };

        await h.PassAsync(run);
        h.Fake.Calling = null;

        return calls;
    }

    private async Task<string?> ReadAsync(RestoreWriterTestHarness h, string name, string? variant)
    {
        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        return await ReadAsync(repo, h.Chain[name], variant);
    }

    private async Task<string?> ReadAsync(FileRepo repo, Guid file, string? variant)
    {
        try
        {
            await using var stream = variant is null
                ? await repo.OpenAsync(new FileId(file), FileAccessPattern.Sequential, Token)
                : await repo.OpenVariantAsync(new FileId(file), variant, FileAccessPattern.Sequential, Token);

            return await new StreamReader(stream).ReadToEndAsync(Token);
        }
        catch (Exception ex) when (ex is IOException or RepoCorruptedException)
        {
            return null;
        }
    }

    private void Describe(RestoreResult result)
    {
        TestContext.WriteLine(
            $"restored {result.RestoredFiles}, left out {result.LeftOutFiles}, missing {result.MissingFiles.Count}, possibly {result.PossiblyMissingFiles.Count}, " +
            $"gaps {string.Join(' ', result.Gaps.Select(g => $"{g.AfterRun}-{g.ThroughRun} damaged {g.IsDamaged}"))}, size {result.SizeCheck} {result.MissingBytes}, " +
            $"problems [{string.Join("; ", result.FileProblems.Select(p => $"{p.Kind} {p.EntryName}"))}], unchecked {result.FilesWithoutChecksum}");
    }
}
