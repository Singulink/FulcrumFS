using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// The public call that suggests the runs of a restore: what it reads of a chain and what it gives. The rule itself is that of RestoreSpanTests. Run n of these
// chains finished reading at the hour n, by a clock that a reference source validated, which is taken for up to an hour later.
[PrefixTestClass]
public sealed class FileRepoBackupSuggestSpanTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggest_RunsThatFinishedInTime_AreLeftOut_AndNothingIsWrittenOrHeld(bool isFileSystem)
    {
        await using var host = isFileSystem ? new FileSystemBackupTargetTestHost(BackupChecksum.None) : null;
        var target = host?.GetTarget() ?? new FakeBackupTarget(0);
        var chain = await CreateAsync(target, runs: 5);
        string[] before = await chain.GetSnapshotAsync();

        // A backup goes on meanwhile.
        await using (await target.OpenWriterAsync(chain.Address, BackupChainOpenMode.Existing, Token))
        {
            await ShouldBeAsync(4.5, margin: 0.5, 4);
            await ShouldBeAsync(4.5, margin: 0, 4);
            await ShouldBeAsync(4.5, margin: 1, 3);
            await ShouldBeAsync(5.9, margin: 0, 5);

            // Every run finished in time, so the span is empty.
            await ShouldBeAsync(6, margin: 0, 6);
        }

        (await chain.GetSnapshotAsync()).ShouldBe(before);

        async Task ShouldBeAsync(double point, double margin, long firstRun)
        {
            // The point is a moment, whatever offset it is written with.
            var local = new DateTimeOffset(Hour(point)).ToOffset(TimeSpan.FromHours(-7));
            var span = await FileRepoBackup.SuggestSpanAsync(target, chain.Description, local, TimeSpan.FromHours(margin), Token);

            (span.Refusal, span.FirstRun, span.LastRun).ShouldBe((null, firstRun, 5), $"{point} {margin}");
            span.RunsSteppedOver.ShouldBeEmpty();
            span.Gaps.ShouldBeEmpty();
        }
    }

    [TestMethod]
    public async Task Suggest_RunsWithoutAValidatedTime_AreNamed_AndGoByTheNextThatHasOne()
    {
        var target = new FakeBackupTarget(0);
        var chain = await CreateAsync(target, runs: 5);
        await ChangeHeaderAsync(chain, 3, h => new ManifestHeader(h.ChainId, h.Newest, h.FirstRun, h.Previous, Times(3, validatedBy: null)));

        var span = await SuggestAsync(target, chain, 4.5);
        (span.FirstRun, span.LastRun).ShouldBe((3, 5));
        var stepped = span.RunsSteppedOver.ShouldHaveSingleItem();
        (stepped.FirstRun, stepped.LastRun, stepped.Reason).ShouldBe((3, 3, RestoreStepOverReason.NotValidated));

        // The run after it finished in time, and so did this one.
        span = await SuggestAsync(target, chain, 5.5);
        span.FirstRun.ShouldBe(5);
        span.RunsSteppedOver.ShouldBeEmpty();
    }

    // The restore may read a record that this call could not, and then leave out what was deleted in the run. So such a run is one without a time.
    [TestMethod]
    public async Task Suggest_RecordThatIsDamaged_BelongsToARunWithoutATime_AndOneThatIsMissingToNone()
    {
        var target = new FakeBackupTarget(0);
        var chain = await CreateAsync(target, runs: 5);
        string key = BackupChainLayout.GetManifestKey(3);

        // Damage at the end, where the header can still be read.
        await chain.ReplaceAsync(key, chain.GetManifest(3)[..^3]);
        var span = await SuggestAsync(target, chain, 4.5);
        (span.FirstRun, span.LastRun).ShouldBe((3, 5));
        span.RunsSteppedOver.ShouldHaveSingleItem().Reason.ShouldBe(RestoreStepOverReason.NoManifest);
        var gap = span.Gaps.ShouldHaveSingleItem();
        (gap.AfterRun, gap.ThroughRun, gap.IsDamaged).ShouldBe((2, 3, true));

        await chain.LoseAsync(key);
        span = await SuggestAsync(target, chain, 4.5);
        span.FirstRun.ShouldBe(4);
        span.RunsSteppedOver.ShouldBeEmpty();
        gap = span.Gaps.ShouldHaveSingleItem();
        (gap.AfterRun, gap.ThroughRun, gap.IsDamaged).ShouldBe((2, 3, false));
    }

    // A merged record has the name of its last run, and when it cannot be read nothing else says which runs it is of.
    [TestMethod]
    public async Task Suggest_MergedRecordThatIsDamaged_CanBeOfEveryRunSinceTheOneBeforeIt()
    {
        var target = new FakeBackupTarget(0);
        var chain = await CreateAsync(target, runs: 6);
        await chain.MergeAsync(3, 4);
        await chain.ReplaceAsync(BackupChainLayout.GetManifestKey(4), [1, 2, 3]);

        var span = await SuggestAsync(target, chain, 5.5);
        span.FirstRun.ShouldBe(3);
        var stepped = span.RunsSteppedOver.ShouldHaveSingleItem();
        (stepped.FirstRun, stepped.LastRun, stepped.Reason).ShouldBe((3, 4, RestoreStepOverReason.NoManifest));
        span.Gaps.ShouldHaveSingleItem().ThroughRun.ShouldBe(4);

        // One that an interrupted merge left beside the merged record, which has its run.
        chain = await CreateAsync(target, runs: 6);
        await chain.MergeAsync(3, 5, isInterrupted: true);
        await chain.ReplaceAsync(BackupChainLayout.GetManifestKey(4), [1, 2, 3]);

        span = await SuggestAsync(target, chain, 6.5);
        span.FirstRun.ShouldBe(6);
        span.RunsSteppedOver.ShouldBeEmpty();
        span.Gaps.ShouldBeEmpty();
    }

    // The newest run has no record that can be used. Its span is one that the restore accepts, whichever run that takes for the newest.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggest_NewestRecordIsDamaged_GivesRunsThatTheRestoreAccepts(bool isAheadOfChainInfo)
    {
        await using var h = new RestoreWriterTestHarness(new FakeBackupTargetTestHost(new FakeBackupTarget(0), null), hasChecksums: true);
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "A y");
        await h.Chain.ApplyAsync(3, "A z", isAheadOfChainInfo ? BackupTestApplyStep.PlanDeleted : BackupTestApplyStep.Completed);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(3), [1, 2, 3]);

        var span = await FileRepoBackup.SuggestSpanAsync(h.Target, h.Chain.Description, Hour(100), TimeSpan.Zero, Token);
        (span.FirstRun, span.LastRun).ShouldBe((3, isAheadOfChainInfo ? 2 : 3));
        (await h.RestoreAsync(span.FirstRun, RestoreEnd.LiveRepositoryIsLost)).LastRun.ShouldBe(span.LastRun);
    }

    // A trim that comes in between takes records away of which the description that was read first says nothing. To go by it would begin after runs that count.
    [TestMethod]
    public async Task Suggest_ChainThatIsTrimmedMeanwhile_IsReadAgain()
    {
        var target = new FakeBackupTarget(0);
        var chain = await CreateAsync(target, runs: 6);
        (await SuggestAsync(target, chain, 3.5)).FirstRun.ShouldBe(3);
        bool isTrimmed = false;

        target.Calling = async call =>
        {
            if (call.Operation is FakeBackupOperation.List && !isTrimmed)
            {
                isTrimmed = true;
                await chain.TrimAsync(4);
            }
        };

        (await SuggestAsync(target, chain, 3.5)).Refusal.ShouldBe(RestoreSpanRefusal.Trimmed);
        isTrimmed.ShouldBeTrue();
        (await SuggestAsync(target, chain, 6.5)).FirstRun.ShouldBe(6);
    }

    [TestMethod]
    public async Task Suggest_ChainThatCannotServeThePoint_SaysWhy_AndGivesNoRun()
    {
        var target = new FakeBackupTarget(0);
        var unfinished = new BackupTestChain(target);
        await unfinished.BaseAsync(1, [], isCompleted: false);
        await ShouldRefuseAsync(unfinished, 10, RestoreSpanRefusal.FirstBackupNotCompleted, "has not completed");

        var chain = await CreateAsync(target, runs: 5);
        await ShouldRefuseAsync(chain, 1.5, RestoreSpanRefusal.BeforeFirstRestorableRun, "is before the first one");
        (await SuggestAsync(target, chain, 2)).Refusal.ShouldBeNull();

        var tooEarly = await FileRepoBackup.SuggestSpanAsync(target, chain.Description, DateTimeOffset.MinValue, TimeSpan.FromHours(1), Token);
        tooEarly.Refusal.ShouldBe(RestoreSpanRefusal.PointTooEarly);

        await chain.TrimAsync(3);
        await ShouldRefuseAsync(chain, 3.5, RestoreSpanRefusal.Trimmed, "has been trimmed");
        (await SuggestAsync(target, chain, 4)).FirstRun.ShouldBe(4);

        await ChangeHeaderAsync(chain, 5, h => new ManifestHeader(Guid.NewGuid(), h.Newest, h.FirstRun, h.Previous, h.Times));
        await ShouldRefuseAsync(chain, 10, RestoreSpanRefusal.RecordOfAnotherChain, "another chain");

        await chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(5, null), IsBeingDeleted = true });
        await ShouldRefuseAsync(chain, 10, RestoreSpanRefusal.BeingDeleted, "is being deleted");

        async Task ShouldRefuseAsync(BackupTestChain refused, double point, RestoreSpanRefusal refusal, string message)
        {
            var span = await SuggestAsync(target, refused, point);
            span.Refusal.ShouldBe(refusal);
            Should.Throw<InvalidOperationException>(() => span.FirstRun).Message.ShouldContain(message);
            Should.Throw<InvalidOperationException>(() => span.LastRun).Message.ShouldContain($"{refused.Address}");
        }
    }

    [TestMethod]
    public async Task Suggest_WhatItCannotBeAskedFor_Throws()
    {
        var target = new FakeBackupTarget(0);
        var chain = await CreateAsync(target, runs: 2);
        var deletedOnly = new BackupTestChain(target, BackupTargetContent.DeletedFilesOnly);
        await deletedOnly.BaseAsync(1, []);

        (await Should.ThrowAsync<NotSupportedException>(() => SuggestAsync(target, deletedOnly, 10))).Message.ShouldContain("deleted files only");

        (await Should.ThrowAsync<BackupTargetException>(() => SuggestAsync(target, new BackupTestChain(target), 10))).Kind
            .ShouldBe(BackupTargetErrorKind.NotFound);

        await Should.ThrowAsync<ArgumentNullException>(() => FileRepoBackup.SuggestSpanAsync(null!, chain.Description, Hour(1), TimeSpan.Zero, Token));
        await Should.ThrowAsync<ArgumentNullException>(() => FileRepoBackup.SuggestSpanAsync(target, null!, Hour(1), TimeSpan.Zero, Token));

        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => FileRepoBackup.SuggestSpanAsync(target, chain.Description, Hour(1), TimeSpan.FromTicks(-1), Token));

        await Should.ThrowAsync<OperationCanceledException>(
            () => FileRepoBackup.SuggestSpanAsync(target, chain.Description, Hour(1), TimeSpan.Zero, new CancellationToken(canceled: true)));
    }

    private static async Task<BackupTestChain> CreateAsync(BackupTarget target, int runs)
    {
        var chain = new BackupTestChain(target);
        await chain.BaseAsync(1, ["x"]);

        for (int run = 2; run <= runs; run++)
            await chain.ApplyAsync(run, $"A {run}");

        return chain;
    }

    private static async Task ChangeHeaderAsync(BackupTestChain chain, long run, Func<ManifestHeader, ManifestHeader> change)
    {
        using var reader = ManifestReader.Open(new MemoryStream(chain.GetManifest(run)));
        var lines = new List<ManifestLine>();

        while (reader.TryRead(out var line))
            lines.Add(line);

        await chain.ReplaceAsync(BackupChainLayout.GetManifestKey(run), Write(change(reader.Header), lines, bytes: reader.BytesChange));
    }

    private Task<SuggestedRestoreSpan> SuggestAsync(BackupTarget target, BackupTestChain chain, double point)
    {
        return FileRepoBackup.SuggestSpanAsync(target, chain.Description, Hour(point), TimeSpan.Zero, Token);
    }
}
