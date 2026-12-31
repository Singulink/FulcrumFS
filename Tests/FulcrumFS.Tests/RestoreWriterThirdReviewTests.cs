using FulcrumFS.Backup;

namespace FulcrumFS;

// The third review of the restore writer. A test whose name begins with "Finding" says what should hold and fails as long as it does not.
[PrefixTestClass]
public sealed class RestoreWriterThirdReviewTests
{
    public required TestContext TestContext { get; set; }

    private static RestoreEnd Lost => RestoreEnd.LiveRepositoryIsLost;

    // --- The plan in the place of its manifest ---

    // The plan of an attempt that another change set has taken the place of. The next manifest, or chain.info, names the change set of the run, and it is not that
    // of the plan. What the plan says is not what the run did.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Finding_PlanOfAnotherChangeSet_IsTakenForTheManifest(bool hasLaterRun)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["live", "other"]);
        var previous = h.Chain.Info.AsOf;
        await h.Chain.ApplyAsync(2, "A added");

        if (hasLaterRun)
            await h.Chain.ApplyAsync(3);

        var header = new ManifestHeader(h.Chain.Address.ChainId, new ChangeSetReference(2, Guid.NewGuid()), 2, previous, RestoreTestHarness.Times(2));
        byte[] stale = RestoreTestHarness.Write(header, [ManifestLine.Deleted(2, h.Chain["live"], 1)], isPlan: true);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetPlanKey(2), stale);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), []);

        var result = await h.RestoreAsync(hasLaterRun ? 4 : 3, Lost);
        Describe(result);
        h.RestoredFiles().ShouldBe(["added", "live", "other"]);
        result.Gaps.Select(g => (g.ThroughRun, g.IsDamaged)).ShouldBe([(2, true)]);
    }

    // The right one: whatever the run did is known.
    [TestMethod]
    public async Task Restore_PlanInThePlaceOfItsManifest_SaysAllThatTheRunDid()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "deleted", "resolved"], ["resolved"]);
        await h.Chain.ApplyAsync(2, "A added, D deleted, R resolved, I unresolved", BackupTestApplyStep.ManifestCommitted);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), []);

        var result = await h.RestoreAsync(2, Lost);
        h.RestoredFiles().ShouldBe(["added", "deleted", "old", "resolved", "unresolved"]);
        h.IndeterminateFiles().Files.ShouldBe(["added", "deleted", "resolved", "unresolved"]);
        (result.LastRun, result.Gaps.Count, result.SizeCheck).ShouldBe((2, 0, RestoreSizeCheck.NotCheckedDamagedRecord));

        h.UseNewDestination();
        await h.RestoreAsync(3, Lost);
        h.RestoredFiles().ShouldBe(["added", "old", "resolved", "unresolved"]);
    }

    // --- When nothing could be restored ---

    // Chains without damage that come to an empty repository.
    [TestMethod]
    [DataRow("empty base")]
    [DataRow("all deleted")]
    [DataRow("all added later")]
    [DataRow("deleted twice and trimmed")]
    public async Task Restore_RepositoryThatWasEmpty_Succeeds(string what)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, what is "empty base" or "all added later" ? [] : ["x"]);
        await h.Chain.ApplyAsync(2, what is "all deleted" or "deleted twice and trimmed" ? "D x" : string.Empty);
        await h.Chain.ApplyAsync(3, what switch { "all added later" => "A x", "deleted twice and trimmed" => "D x", _ => string.Empty });

        if (what is "deleted twice and trimmed")
            await h.Chain.TrimAsync(2);

        var result = what is "all added later" ? await h.RestoreAsync(2, 2) : await h.RestoreAsync(3, Lost);
        Describe(result);
        (result.RestoredFiles, result.MissingFiles.Count, result.SizeCheck).ShouldBe((0, 0, RestoreSizeCheck.Passed));
        h.Layout.IsRepository.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Restore_RepositoryWithIndeterminateFilesOnly_Succeeds()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, []);
        await h.Chain.ApplyAsync(2, "A x, I y");

        var result = await h.RestoreAsync(2, Lost);
        (result.RestoredFiles, result.IndeterminateFiles, result.SizeCheck).ShouldBe((2, 2, RestoreSizeCheck.Passed));
    }

    // No manifest names a file, and every group is gone.
    [TestMethod]
    public async Task Finding_ChainThatHasLostEveryGroupWithoutARecord_GivesAnEmptyRepository()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.LoseGroupAsync("x");
        await h.Chain.LoseGroupAsync("y");

        RestoreResult? result = null;

        try
        {
            result = await h.RestoreAsync(2, 1);
            Describe(result);
        }
        catch (BackupTargetException)
        {
        }

        result.ShouldBeNull();
    }

    // --- A target that comes and goes ---

    // Every reading of a file fails for a while, and chain.info can be read in between. The files could all be read once the target is steady again.
    [TestMethod]
    [DataRow(12, 3)]
    public async Task Finding_TargetThatComesAndGoes_LeavesOutFilesThatItHas(int files, int readable)
    {
        await using var h = CreateHarness();
        string[] names = [.. Enumerable.Range(0, files).Select(i => $"f{i:D2}")];
        await h.Chain.BaseAsync(1, names);
        var opened = new HashSet<string>();
        bool isSteady = false;

        h.Target.Calling = (operation, key) =>
        {
            if (operation is not "OpenRead" || key?.StartsWith("files/", StringComparison.Ordinal) is not true)
                return;

            opened.Add(key);
            isSteady |= opened.Count > files - readable;

            if (!isSteady)
                throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The connection was reset.");
        };

        RestoreResult result;

        try
        {
            result = await h.RestoreAsync(2, 1);
        }
        catch (BackupTargetException ex)
        {
            // To stop would be right as well.
            ex.Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
            return;
        }

        Describe(result);
        isSteady.ShouldBeTrue();
        result.RestoredFiles.ShouldBe(files);
    }

    // --- The size ---

    // Something has been put into a group that is left out. Nobody says so, and its bytes stand for those of a file that is lost.
    [TestMethod]
    public async Task Finding_ForeignEntryInAGroupThatIsLeftOut_HidesALostFile()
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("lost", ("$main.txt", "12345"));
        await h.Chain.BaseAsync(1, ["old", "deleted", "lost"]);
        await h.Chain.ApplyAsync(2, "D deleted");
        await h.Chain.LoseGroupAsync("lost");

        await using (var writer = await h.TryOpenWriterAsync())
        {
            await writer.PutAsync(h.Chain.KeyOf("deleted", "notes~of somebody"), BackupContent.FromBytes("abcde"u8.ToArray()), default);
            await writer.FlushAsync(default);
        }

        var result = await h.RestoreAsync(3, Lost);
        Describe(result);
        (result.SizeCheck is not RestoreSizeCheck.Passed || result.FileProblems.Count > 0).ShouldBeTrue();
    }

    private static RestoreWriterTestHarness CreateHarness()
    {
        return new(new FakeBackupTargetTestHost(new FakeBackupTarget(1) { KeepsChecksums = true }, null), hasChecksums: true);
    }

    private void Describe(RestoreResult result)
    {
        TestContext.WriteLine(
            $"restored {result.RestoredFiles}, left out {result.LeftOutFiles}, missing {result.MissingFiles.Count}, possibly {result.PossiblyMissingFiles.Count}, " +
            $"gaps {string.Join(' ', result.Gaps.Select(g => $"{g.AfterRun}-{g.ThroughRun} damaged {g.IsDamaged}"))}, size {result.SizeCheck} {result.MissingBytes}, " +
            $"problems [{string.Join("; ", result.FileProblems.GroupBy(p => p.Kind).Select(p => $"{p.Key} {p.Count()}"))}]");
    }
}
