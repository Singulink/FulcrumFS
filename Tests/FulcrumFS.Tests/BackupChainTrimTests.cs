using System.Text;
using FulcrumFS.Backup;
using static FulcrumFS.BackupTrimTestHarness;

namespace FulcrumFS;

// The trim of one chain: what it deletes and records, in which order, and what keeps it from doing more. What it leaves where something ends it is in
// BackupChainTrimInterruptionTests, and what has expired in BackupTrimDecisionTests.
[PrefixTestClass]
public sealed class BackupChainTrimTests
{
    private const string InfoKey = BackupChainLayout.ChainInfoFileKey;

    public required TestContext TestContext { get; set; }

    private static BackupTrimTestHarness NewHarness(FakeBackupTarget target) => new(new FakeBackupTargetTestHost(target, null));

    private static BackupTrimTestHarness NewHarness() => new(NewHost("fake"));

    // --- What expires ---

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    [DataRow("file system with checksums")]
    [DataRow("S3")]
    public async Task Trim_RemovesTheRunsThatHaveExpired_OneAfterAnother(string kind)
    {
        await using var h = new BackupTrimTestHarness(NewHost(kind));
        h.Chain.SetGroup("y", ("$main.txt", "content of y"), ("thumb.png", "a variant"));
        await h.Chain.BaseAsync(1, ["keep", "x", "y", "z"]);
        await h.Chain.ApplyAsync(2, "D x, A n");
        await h.Chain.ApplyAsync(3, "D y");
        await h.Chain.ApplyAsync(4, "D z");
        var before = await h.RestoreAllAsync(4);
        long bytes = h.Chain.Info.Bytes;

        // A moment before the third run has expired.
        var result = await h.TrimAsync(DueOf(3).AddTicks(-1));
        (result.TrimmedManifests, result.TrimmedBytes).ShouldBe((2, 12));
        result.Chain.TrimmedThrough.ShouldBe(new BackupRunBound(2, RestoreTestHarness.Hour(2)));
        (await h.ShowAsync()).ShouldBe(("keep n y z", "3 4"));

        result = await h.TrimAsync(DueOf(3));
        (result.TrimmedManifests, result.TrimmedBytes).ShouldBe((1, 21));
        (await h.ShowAsync()).ShouldBe(("keep n z", "4"));

        result = await h.TrimAsync(DueOf(100));
        (await h.ShowAsync()).ShouldBe(("keep n", string.Empty));
        await h.CheckAsync(before, 4, ["keep", "n"], "the end");

        var info = await h.ReadInfoAsync();
        info.TrimmedThrough.ShouldBe(new BackupRunBound(4, RestoreTestHarness.Hour(4)));
        info.Bytes.ShouldBe(bytes - 12 - 21 - 12);
        info.ShouldBe(result.Chain);
        result.ShouldBe(new BackupTrimResult { Chain = info, TrimmedManifests = 1, TrimmedBytes = 12, DeletedGroups = 1, DamagedRuns = result.DamagedRuns });
        result.DamagedRuns.ShouldBeEmpty();
    }

    // The order that an interruption rests on: the commit before the first deletion, a flush before a manifest goes, also where the run
    // has deleted nothing, and one at the end. Nothing else is written.
    [TestMethod]
    public async Task Trim_WritesInAnOrderThatNeverClaimsTooMuch()
    {
        var target = new FakeBackupTarget(1);
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3);
        await h.Chain.ApplyAsync(4, "D y");
        var writes = new List<string>();

        target.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Commit or FakeBackupOperation.Delete or FakeBackupOperation.Flush or FakeBackupOperation.Put)
            {
                var info = BackupChainInfoFile.Parse(target.GetObjects(h.Chain.Address)[InfoKey]).File!;
                writes.Add($"{call.Operation} {info.TrimmedThrough?.Run ?? 0}");
            }

            return Task.CompletedTask;
        };

        await h.TrimAsync(DueOf(4));

        writes.ShouldBe(
        [
            "Commit 0", "Flush 1", "Delete 1",
            "Commit 1", "Delete 2", "Flush 2", "Delete 2",
            "Commit 2", "Flush 3", "Delete 3",
            "Commit 3", "Delete 4", "Flush 4", "Delete 4", "Flush 4",
        ]);
    }

    // A run that follows an interrupted one reports its deletions again. A merged manifest has both lines, and a merge that was interrupted leaves each twice.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GroupThatIsNamedMoreThanOnce_IsSubtractedOnce(bool isMergeInterrupted)
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["keep", "x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D x, D y");
        await h.Chain.ApplyAsync(4, "D y");
        await h.Chain.ApplyAsync(5);
        await h.Chain.MergeAsync(2, 4, isMergeInterrupted);
        var before = await h.RestoreAllAsync(5);

        for (long run = 1; run <= 5; run++)
        {
            await h.TrimAsync(DueOf(run));
            await h.CheckAsync(before, 5, ["keep"], $"through {run}");
        }

        (await h.ReadInfoAsync()).Bytes.ShouldBe("content of keep".Length);
        (await h.ShowAsync()).ShouldBe(("keep", string.Empty));
    }

    // The size in a D record can be that of the group before a later run changed it.
    [TestMethod]
    public async Task Bytes_AreThoseOfTheListing_AndNotOfTheRecord()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["keep", "x"]);
        await h.Chain.ApplyAsync(2, "D x");

        await using (var writer = await h.Host.GetTarget().OpenWriterAsync(h.Chain.Address, BackupChainOpenMode.Existing, default))
        {
            await writer.PutAsync(h.Chain.KeyOf("x", "late.png"), BackupContent.FromBytes(new byte[1000]), default);
            await writer.FlushAsync(default);
        }

        await h.Chain.SetInfoAsync(i => i with { Bytes = i.Bytes + 1000 });
        (await h.TrimAsync(DueOf(2))).TrimmedBytes.ShouldBe(1012);
        (await h.ReadInfoAsync()).Bytes.ShouldBe("content of keep".Length);
    }

    // It belongs to an apply that has not finished its steps, however old it is.
    [TestMethod]
    public async Task ManifestAboveTheRunOfTheChain_IsNotTrimmed()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y", BackupTestApplyStep.ManifestCommitted);
        var before = await h.RestoreAllAsync(3);

        await h.TrimAsync(DueOf(1000));
        (await h.ShowAsync()).ShouldBe(("y", "3"));
        await h.CheckAsync(before, 3, [], "after the trim");
    }

    [TestMethod]
    public async Task ManyKeys_AreDeletedInCallsThatEveryTargetTakes()
    {
        var target = new FakeBackupTarget(3) { PageLength = 500 };
        await using var h = NewHarness(target);
        h.Chain.SetGroup("x", [("$main.txt", "x"), .. Enumerable.Range(0, 2100).Select(i => ($"v{i:d4}.png", string.Empty))]);
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "D x");
        int deletions = 0;

        target.Calling = call =>
        {
            deletions += call.Operation is FakeBackupOperation.Delete ? 1 : 0;
            return Task.CompletedTask;
        };

        await h.TrimAsync(DueOf(2));
        deletions.ShouldBe(3 + 2);
        (await h.ShowAsync()).ShouldBe((string.Empty, string.Empty));
    }

    // --- The time ---

    // The chain says already that the runs have expired, so what an interrupted trim has left goes without a look at an age. Nothing else does.
    [TestMethod]
    public async Task WithoutAValidatedTime_OnlyWhatAnInterruptedTrimLeftIsFinished()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");
        await h.Chain.SetInfoAsync(i => i with { TrimmedThrough = new BackupRunBound(2, RestoreTestHarness.Hour(2)), Bytes = i.Bytes - 12 });

        h.ValidatedBy = null;
        var result = await h.TrimAsync(DueOf(1000));

        result.IsSkipped.ShouldBeTrue();
        result.NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.Failed);
        (result.TrimmedManifests, h.Looks).ShouldBe((0, 1));
        (await h.ShowAsync()).ShouldBe(("y", "3"));
        (await h.ReadInfoAsync()).ShouldBe(h.Chain.Info with { WriteId = result.Chain.WriteId });
    }

    // The values of the chain decide, in their places: the offset is a minute and the age an hour.
    [TestMethod]
    public async Task LookForATrim_GoesByTheValuesOfTheChain_AndAcceptsAnAnswerOfAnHour()
    {
        var clock = new ManualTimeProvider(RepoOwnerTestHarness.StartTime);
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromMinutes(2) };
        var validation = new ReferenceTimeValidation(clock, clock.ManualTimers);
        var chain = NewReferenceChain(TimeSpan.FromMinutes(3));

        (await validation.LookForTrimAsync(chain, source, default)).ValidatedBy.ShouldBe(BackupTimeValidation.ReferenceSource);
        clock.Advance(TimeSpan.FromMinutes(59));
        (await validation.LookForTrimAsync(chain, source, default)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(1);

        clock.Advance(TimeSpan.FromMinutes(2));
        (await validation.LookForTrimAsync(chain, source, default)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(2);

        (await validation.LookForTrimAsync(NewReferenceChain(TimeSpan.FromMinutes(1)), source, default)).NotValidated!.Reason
            .ShouldBe(TimeNotValidatedReason.OffsetNotAllowed);

        (await validation.LookForTrimAsync(chain, null, default)).NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.NoSource);

        static BackupChainInfoFile NewReferenceChain(TimeSpan offset) => new(
            Guid.NewGuid(), Guid.NewGuid(), BackupTargetContent.AllFiles, new BackupPolicy(TimeSpan.FromDays(90), "target") { AllowedClockOffset = offset });
    }

    // Nothing comes after the newest run of an idle repository that would give it a time. The record is kept until its runs have been trimmed, and is counted from.
    [TestMethod]
    public async Task RunsWithoutATime_GetARecord_AndExpireByIt()
    {
        await using var h = NewHarness();
        h.Chain.Times = run => RestoreTestHarness.Times(run, validatedBy: null);
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");

        var first = RestoreTestHarness.Hour(10);
        var record = new BackupRunBound(2, first);
        (await h.TrimAsync(first)).Chain.SealedBefore.ShouldBe(record);
        (await h.TrimAsync(first.AddDays(90))).Chain.SealedBefore.ShouldBe(record);
        (await h.ShowAsync()).ShouldBe(("x y", "1 2"));

        var result = await h.TrimAsync(first.AddDays(90).AddHours(1));
        (result.TrimmedManifests, result.Chain.TrimmedThrough).ShouldBe((2, record));
        (await h.ShowAsync()).ShouldBe(("y", string.Empty));
        (await h.ReadInfoAsync()).ShouldBe(result.Chain);
    }

    // The plan of an unfinished apply cannot be read, so the runs that have expired by the record stay. So does the record, though a later run has no time either: with a
    // new one they would look new.
    [TestMethod]
    public async Task RecordOfRunsThatAreHeldByAnApply_IsNotReplaced()
    {
        await using var h = NewHarness();
        h.Chain.Times = run => RestoreTestHarness.Times(run, validatedBy: null);
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3);
        var recorded = RestoreTestHarness.Hour(10);
        await h.TrimAsync(recorded);
        await h.Chain.RefreshAsync();
        await h.Chain.ApplyAsync(4);
        await h.Chain.ApplyAsync(5, "D x", BackupTestApplyStep.PlanCommitted);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetPlanKey(5), Encoding.UTF8.GetBytes("damaged"));

        var result = await h.TrimAsync(recorded.AddDays(91));
        (result.TrimmedManifests, result.RunHeldByApply).ShouldBe((0, 1));
        result.Chain.SealedBefore.ShouldBe(new BackupRunBound(3, recorded));

        // The next apply replaces the plan.
        await h.Chain.LoseAsync(BackupChainLayout.GetPlanKey(5));
        result = await h.TrimAsync();
        (result.TrimmedManifests, result.RunHeldByApply).ShouldBe((3, null));
        result.Chain.SealedBefore.ShouldBe(new BackupRunBound(4, h.Now));
        (await h.ShowAsync()).ShouldBe(("y", "4"));
    }

    [TestMethod]
    public async Task TimeBeforeThatOfTheNewestRun_IsReported_AndTrimsNothing()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "D x");
        var result = await h.TrimAsync(RestoreTestHarness.Hour(-100));

        result.ShouldBe(new BackupTrimResult { Chain = await h.ReadInfoAsync(), IsTimeBeforeNewestRun = true, DamagedRuns = result.DamagedRuns });
    }

    // --- A closed chain ---

    // A close that had no validated time has none. The first trim that has one records it, and the retention counts from there.
    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    [DataRow("S3")]
    public async Task ClosedChain_GetsATime_AndIsRemovedOnceThatIsOldEnough(string kind)
    {
        await using var h = new BackupTrimTestHarness(NewHost(kind));
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(2, null) });

        var closed = RestoreTestHarness.Hour(100);
        (await h.TrimAsync(closed)).Chain.Closing.ShouldBe(new BackupChainClosing(2, closed));

        // The runs of a closed chain expire like those of an open one.
        await h.TrimAsync(DueOf(2));
        (await h.ShowAsync()).ShouldBe(("y", string.Empty));

        (await h.TrimAsync(closed.AddDays(90).AddHours(1).AddTicks(-1))).IsChainRemoved.ShouldBeFalse();
        (await h.ShowAsync()).ShouldBe(("y", string.Empty));

        var result = await h.TrimAsync(closed.AddDays(90).AddHours(1));
        result.IsChainRemoved.ShouldBeTrue();
        result.Chain.IsBeingDeleted.ShouldBeTrue();
        (await h.ReadAsync()).ShouldBeEmpty();
        (await h.TryTrimAsync()).ShouldBeNull();
    }

    // The clock was still back when the chain was closed, and the last run was sealed under it: the newest manifest agrees with the clock, so the close records its
    // time. An older run shows that both are wrong, and keeps the chain, and itself, until it is old enough as well.
    [TestMethod]
    public async Task Close_WithAClockThatWasSetBackBeforeTheLastRun_DoesNotLetTheChainGoBeforeItsRunsAreOldEnough()
    {
        await using var h = NewHarness();
        var right = new DateTime(2026, 11, 13, 2, 0, 0, DateTimeKind.Utc);
        var wrong = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        h.Chain.Times = run => new BackupRunTimes(
            (run is 3 ? wrong : right).AddMinutes(-2), (run is 3 ? wrong : right).AddMinutes(-1), run is 3 ? wrong : right, BackupTimeValidation.SystemClock);

        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");

        (await BackupChainClose.CloseAsync(h.Host.GetTarget(), h.Chain.Address, new ManualTimeProvider(wrong.AddMinutes(15)), default)).ShouldBeTrue();
        (await h.ReadInfoAsync()).Closing.ShouldBe(new BackupChainClosing(3, wrong.AddMinutes(15)));

        // The clock is right again.
        var result = await h.TrimAsync(right.AddDays(1));
        (result.IsChainRemoved, result.TrimmedManifests, result.TimeThatKeepsChain).ShouldBe((false, 0, right));
        (await h.ShowAsync()).ShouldBe(("x y", "1 2 3"));

        (await h.TrimAsync(right.AddDays(90).AddMinutes(59))).IsChainRemoved.ShouldBeFalse();
        (await h.TrimAsync(right.AddDays(90).AddHours(1))).IsChainRemoved.ShouldBeTrue();
        (await h.ReadAsync()).ShouldBeEmpty();
    }

    // The time of the run cannot count, so nothing shows that it is old enough. A manifest that an interrupted trim has left is of a run that was.
    [TestMethod]
    public async Task ClosedChainWithADamagedManifest_IsNotRemoved_BeforeThatIsRepaired()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(2, RestoreTestHarness.Hour(5)) });
        string key = BackupChainLayout.GetManifestKey(2);
        await h.Chain.ReplaceAsync(key, h.Chain.GetManifest(2)[..^1]);

        var result = await h.TrimAsync(DueOf(1000));
        result.IsChainRemoved.ShouldBeFalse();
        result.DamagedRuns.Select(r => r.Run).ShouldBe([2L]);
        (await h.ShowAsync()).Groups.ShouldBe("x y");

        await h.Chain.ReplaceAsync(key, h.Chain.GetManifest(2));
        (await h.TrimAsync()).IsChainRemoved.ShouldBeTrue();
        (await h.ReadAsync()).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ClosedChainWithoutACompleteBase_IsRemovedAsWell()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["x"], isCompleted: false);
        await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(null, null) });
        var closed = RestoreTestHarness.Hour(5);
        (await h.TrimAsync(closed)).Chain.Closing.ShouldBe(new BackupChainClosing(null, closed));
        (await h.TrimAsync(closed.AddDays(91))).IsChainRemoved.ShouldBeTrue();
        (await h.ReadAsync()).ShouldBeEmpty();
    }

    // --- A chain that a base may still go on with ---

    // It names nothing that could go, and a chain.info that the base has not written stops the target.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OpenChainThatGotNothingSinceItsBase_IsLeftAsItIs(bool isCompleted)
    {
        await using var h = NewHarness();
        h.Chain.Times = run => RestoreTestHarness.Times(run, validatedBy: null);
        await h.Chain.BaseAsync(1, ["x"], isCompleted: isCompleted);
        string[] before = await h.Chain.GetSnapshotAsync();

        (await h.TrimAsync(DueOf(1000))).TrimmedManifests.ShouldBe(0);
        (await h.Chain.GetSnapshotAsync()).ShouldBe(before);
        h.Looks.ShouldBe(0);

        if (!isCompleted)
            return;

        // With a run after it the repository has its cursor.
        await h.Chain.ApplyAsync(2);
        (await h.TrimAsync(DueOf(1000))).Chain.SealedBefore.ShouldNotBeNull();
    }

    // --- What cannot be used ---

    [TestMethod]
    [DataRow("damaged")]
    [DataRow("of another run")]
    [DataRow("of another chain")]
    [DataRow("cannot be read")]
    public async Task ManifestThatCannotBeUsed_EndsTheTrimBeforeIt_AndIsReported(string what)
    {
        var target = new FakeBackupTarget(5);
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["x", "y", "z"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");
        await h.Chain.ApplyAsync(4, "D z");
        string key = BackupChainLayout.GetManifestKey(3);
        byte[] manifest = h.Chain.GetManifest(3);

        var failure = new FakeBackupFailure(FakeBackupOperation.OpenRead, BackupTargetErrorKind.Unreachable) { Key = key, Times = int.MaxValue };

        if (what is "cannot be read")
            target.Fail(failure);
        else
            await h.Chain.ReplaceAsync(key, what switch
            {
                "of another run" => h.Chain.GetManifest(4),
                "of another chain" => RestoreTestHarness.Write(RestoreTestHarness.Header(3), []),
                _ => manifest[..^1],
            });

        var result = await h.TrimAsync(DueOf(1000));
        target.Stop(failure);
        result.DamagedRuns.Select(r => r.Run).ShouldBe([3L]);
        (await h.ShowAsync()).Groups.ShouldBe("y z");
        result.Chain.TrimmedThrough!.Value.Run.ShouldBe(2);

        // Once it is repaired the trim goes on.
        await h.Chain.ReplaceAsync(key, manifest);
        (await h.TrimAsync()).TrimmedManifests.ShouldBe(2);
        (await h.ShowAsync()).ShouldBe((string.Empty, string.Empty));
    }

    // One that an interrupted trim has left says which groups are not in the bytes. It stays, and later runs are trimmed all the same.
    [TestMethod]
    public async Task DamagedManifestThatAnInterruptedTrimLeft_Stays_AndTheTrimGoesOn()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");
        await h.Chain.ApplyAsync(4);
        await h.Chain.SetInfoAsync(i => i with { TrimmedThrough = new BackupRunBound(2, RestoreTestHarness.Hour(2)), Bytes = i.Bytes - 12 });
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), h.Chain.GetManifest(2)[..^1]);

        var result = await h.TrimAsync(DueOf(3));
        result.DamagedRuns.Select(r => r.Run).ShouldBe([2L]);
        result.TrimmedManifests.ShouldBe(1);
        (await h.ShowAsync()).ShouldBe(("x", "2 4"));
    }

    // Nobody knows which groups it says are not in the bytes, and a moment later it can be read: nothing more is trimmed, and that is said.
    [TestMethod]
    public async Task ManifestThatAnInterruptedTrimLeft_AndThatCannotBeReached_EndsTheTrim()
    {
        var target = new FakeBackupTarget(6);
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D x, D y");
        await h.Chain.SetInfoAsync(i => i with { TrimmedThrough = new BackupRunBound(2, RestoreTestHarness.Hour(2)), Bytes = i.Bytes - 12 });
        string[] before = await h.Chain.GetSnapshotAsync();

        var failure = new FakeBackupFailure(FakeBackupOperation.OpenRead, BackupTargetErrorKind.Unreachable)
        {
            Key = BackupChainLayout.GetManifestKey(2), Times = int.MaxValue,
        };

        target.Fail(failure);
        (await Should.ThrowAsync<BackupTargetException>(() => h.TrimAsync(DueOf(3)))).Message.ShouldContain(BackupChainLayout.GetManifestKey(2));
        target.Stop(failure);

        // But for the manifest of the base, which comes first.
        (await h.Chain.GetSnapshotAsync()).ShouldBe(before.Where(o => !o.Contains(BackupChainLayout.GetManifestKey(1), StringComparison.Ordinal)));
        await h.TrimAsync();
        (await h.ReadInfoAsync()).Bytes.ShouldBe(0);
        (await h.ShowAsync()).ShouldBe((string.Empty, string.Empty));
    }

    // The manifest names what is left. Until that is gone it is not in the bytes, also if a later run names it again, and the next trim tries once more.
    [TestMethod]
    [DataRow(BackupTargetErrorKind.AccessDenied, false)]
    [DataRow(BackupTargetErrorKind.Unreachable, false)]
    [DataRow(BackupTargetErrorKind.Unreachable, true)]
    public async Task KeyThatCannotBeDeleted_KeepsItsManifest_AndIsSubtractedOnce(BackupTargetErrorKind kind, bool isCarriedOut)
    {
        var target = new FakeBackupTarget(7);
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["keep", "x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D x, D y");
        await h.Chain.ApplyAsync(4);
        var before = await h.RestoreAllAsync(4);
        string key = h.Chain.KeyOf("x", "$main.txt");

        for (int trim = 0; trim < 2; trim++)
        {
            var failure = new FakeBackupFailure(FakeBackupOperation.DeleteKey, kind) { Key = key, IsCarriedOut = isCarriedOut, Times = int.MaxValue };
            target.Fail(failure);
            var result = await h.TrimAsync(DueOf(3));
            target.Stop(failure);

            (result.FailedDeletions, result.FirstFailedDeletion?.Key).ShouldBe(isCarriedOut && trim > 0 ? (0, null) : (1, key));
            result.Chain.Bytes.ShouldBe("content of keep".Length);
            await h.CheckAsync(before, 4, ["keep"], $"trim {trim}");

            if (!isCarriedOut)
                (await h.ShowAsync()).ShouldBe(("keep x", "2 3 4"));
        }

        (await h.TrimAsync()).FailedDeletions.ShouldBe(0);
        (await h.ShowAsync()).ShouldBe(("keep", "4"));
        (await h.ReadInfoAsync()).Bytes.ShouldBe("content of keep".Length);
        await h.CheckAsync(before, 4, ["keep"], "the end");
    }

    // The manifest of a run that added a file stays, and that of the later run which deleted it goes. What is left of the two is no sign of a loss.
    [TestMethod]
    public async Task ManifestThatStays_WithTheAddOfAFileThatWasTrimmedSince_IsNoLossToARestore()
    {
        var target = new FakeBackupTarget(11);
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["keep", "x"]);
        await h.Chain.ApplyAsync(2, "D x, A n, I u");
        await h.Chain.ApplyAsync(3, "D n, R u");
        await h.Chain.ApplyAsync(4, "D u");
        await h.Chain.ApplyAsync(5);
        var before = await h.RestoreAllAsync(5);

        foreach (string name in new[] { "x", "n" })
            target.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = h.Chain.KeyOf(name, "$main.txt") });

        await h.TrimAsync(DueOf(4));
        (await h.ShowAsync()).ShouldBe(("keep n x", "2 3 5"));
        await h.CheckAsync(before, 5, ["keep"], "two keys are left");
        target.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = h.Chain.KeyOf("x", "$main.txt") });
        await h.TrimAsync();
        (await h.ShowAsync()).ShouldBe(("keep x", "2 5"));
        await h.CheckAsync(before, 5, ["keep"], "one is left");
    }

    // The same while the chain is trimmed further, by a trim that meets the group again in a later run.
    [TestMethod]
    public async Task KeyThatAnEarlierTrimCouldNotDelete_IsNotSubtractedWithALaterRun()
    {
        var target = new FakeBackupTarget(8);
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["keep", "x"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D x");
        await h.Chain.ApplyAsync(4);

        target.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = h.Chain.KeyOf("x", "$main.txt"), Times = 3 });
        await h.TrimAsync(DueOf(2));
        await h.TrimAsync(DueOf(3));
        (await h.ReadInfoAsync()).Bytes.ShouldBe("content of keep".Length);
        (await h.ShowAsync()).ShouldBe(("keep x", "2 3 4"));

        await h.TrimAsync();
        (await h.ReadInfoAsync()).Bytes.ShouldBe("content of keep".Length);
        (await h.ShowAsync()).ShouldBe(("keep", "4"));
    }

    // Somebody else has written chain.info: nothing more is done.
    [TestMethod]
    public async Task ChainInfoOfAnotherWriter_EndsTheTrim_BeforeAnythingIsDeleted()
    {
        var target = new FakeBackupTarget(9);
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "D x");

        target.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Commit)
                target.SetObject(h.Chain.Address, InfoKey, h.Chain.Info.GetContent(Guid.NewGuid()));

            return Task.CompletedTask;
        };

        (await Should.ThrowAsync<BackupTargetException>(() => h.TrimAsync(DueOf(2)))).Kind.ShouldBe(BackupTargetErrorKind.Conflict);
        (await h.ShowAsync()).ShouldBe(("x", "1 2"));

        // And where what is there is none, a chain-level call says that, as it does at its start.
        target.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Commit)
                target.SetObject(h.Chain.Address, InfoKey, Encoding.UTF8.GetBytes("version=1\n"));

            return Task.CompletedTask;
        };

        await Should.ThrowAsync<InvalidDataException>(() => h.TrimAsync(DueOf(2)));
        target.Calling = null;
        target.SetObject(h.Chain.Address, InfoKey, h.Chain.Info.GetContent(Guid.NewGuid()));
        (await h.ShowAsync()).ShouldBe(("x", "1 2"));
        (await h.ReadInfoAsync()).ShouldBe(h.Chain.Info with { WriteId = (await h.ReadInfoAsync()).WriteId });
    }

    // --- The caller ---

    [TestMethod]
    public async Task Caller_IsAskedBeforeEachCommit_AndEndsTheTrimThere()
    {
        for (int allowed = 0; allowed <= 4; allowed++)
        {
            var target = new FakeBackupTarget(allowed);
            await using var h = NewHarness(target);
            h.Chain.Times = run => RestoreTestHarness.Times(run, run < 4 ? BackupTimeValidation.ReferenceSource : null);
            await h.Chain.BaseAsync(1, ["x", "y"]);
            await h.Chain.ApplyAsync(2, "D x");
            await h.Chain.ApplyAsync(3, "D y");
            await h.Chain.ApplyAsync(4);
            var steps = new List<BackupTrimStep>();

            var result = await h.TrimAsync(DueOf(3), o => o with
            {
                CanGoOn = (step, _) =>
                {
                    // It is not in the chain yet.
                    if (step.Expired is { } expired)
                        (BackupChainInfoFile.Parse(target.GetObjects(h.Chain.Address)[InfoKey]).File!.TrimmedThrough?.Run ?? 0).ShouldBe(expired.Run - 1);

                    steps.Add(step);
                    return new(steps.Count <= allowed);
                },
            });

            BackupTrimStep[] all =
            [
                .. new[] { 1, 2, 3 }.Select(r => new BackupTrimStep(BackupTrimStepKind.TrimRun, new BackupRunBound(r, RestoreTestHarness.Hour(r)))),
                new(BackupTrimStepKind.RecordTimes, null),
            ];

            steps.ShouldBe(all.Take(allowed + 1));
            (result.IsEndedByCaller, result.TrimmedManifests).ShouldBe((allowed < 4, Math.Min(allowed, 3)));
            var info = await h.ReadInfoAsync();
            (info.TrimmedThrough?.Run ?? 0, info.SealedBefore is null).ShouldBe((Math.Min(allowed, 3), allowed < 4));
            info.ShouldBe(result.Chain);
        }
    }

    [TestMethod]
    public async Task Caller_IsAskedBeforeAChainIsRemoved()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(1, RestoreTestHarness.Hour(5)) });
        string[] before = await h.Chain.GetSnapshotAsync();
        var steps = new List<BackupTrimStep>();

        var result = await h.TrimAsync(DueOf(1000), o => o with
        {
            CanGoOn = (step, _) =>
            {
                steps.Add(step);
                return new(false);
            },
        });

        result.IsEndedByCaller.ShouldBeTrue();
        steps.ShouldBe([new BackupTrimStep(BackupTrimStepKind.RemoveChain, null)]);
        (await h.Chain.GetSnapshotAsync()).ShouldBe(before);
    }

    // A service goes by its own record as well. What the chain alone says was trimmed is decided by its age again, and its bytes are not subtracted a second time.
    [TestMethod]
    public async Task Service_WithALowerRunOfItsOwn_DeletesARunOnlyOnceItIsOldEnough()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["keep", "x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");
        await h.Chain.ApplyAsync(4);
        await h.Chain.SetInfoAsync(i => i with { TrimmedThrough = new BackupRunBound(3, RestoreTestHarness.Hour(3)), Bytes = "content of keep".Length });
        long own = 0;

        // The runs before the third have no time that counts, since the chain says that they had finished reading by that of the third.
        await TrimAsync(DueOf(3).AddTicks(-1));
        own.ShouldBe(0);
        (await h.ShowAsync()).ShouldBe(("keep x y", "1 2 3 4"));

        await TrimAsync(DueOf(3));
        own.ShouldBe(3);
        (await h.ShowAsync()).ShouldBe(("keep", "4"));
        (await h.ReadInfoAsync()).ShouldBe(h.Chain.Info with { WriteId = (await h.ReadInfoAsync()).WriteId });

        await TrimAsync(DueOf(4));
        (own, (await h.ReadInfoAsync()).TrimmedThrough!.Value.Run).ShouldBe((4, 4));

        Task TrimAsync(DateTime now) => h.TrimAsync(now, o => o with
        {
            Limits = new BackupTrimLimits { TrimmedThroughRun = own },
            CanGoOn = (step, _) =>
            {
                own = step.Expired?.Run ?? own;
                return new(true);
            },
        });
    }

    // The times of receiving and the minimum retention reach the decision.
    [TestMethod]
    public async Task Service_CountsARunAsNoOlderThanItWasReceived_AndKeepsToItsMinimumRetention()
    {
        await using var h = NewHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "D x");
        var received = RestoreTestHarness.Hour(1000);

        (await TrimAsync(received.AddDays(90).AddHours(1).AddTicks(-1), TimeSpan.Zero)).TrimmedManifests.ShouldBe(1);
        (await TrimAsync(received.AddDays(100).AddHours(1).AddTicks(-1), TimeSpan.FromDays(100))).TrimmedManifests.ShouldBe(0);
        (await TrimAsync(received.AddDays(100).AddHours(1), TimeSpan.FromDays(100))).TrimmedManifests.ShouldBe(1);
        (await h.ShowAsync()).ShouldBe((string.Empty, string.Empty));

        Task<BackupTrimResult> TrimAsync(DateTime now, TimeSpan minimum) => h.TrimAsync(now, o => o with
        {
            Limits = new BackupTrimLimits { MinimumRetention = minimum, RequiresTimesOfReceiving = true },
            GetTimeReceived = m => m.LastRun is 1 ? RestoreTestHarness.Hour(1) : received,
        });
    }

    // --- The chain-level entry ---

    [TestMethod]
    public async Task TargetThatTrimsItself_IsRefused()
    {
        await using var h = NewHarness(new FakeBackupTarget(1) { IsTrimmingItself = true });
        await h.Chain.BaseAsync(1, ["x"]);
        await Should.ThrowAsync<NotSupportedException>(() => h.TrimAsync());
        h.Looks.ShouldBe(0);
    }

    [TestMethod]
    public async Task DamagedChainInfo_IsSaidAsWhatItIs()
    {
        var target = new FakeBackupTarget(1);
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["x"]);
        target.SetObject(h.Chain.Address, InfoKey, Encoding.UTF8.GetBytes("version=1\n"));
        await Should.ThrowAsync<InvalidDataException>(() => h.TrimAsync());
        target.SetObject(h.Chain.Address, InfoKey, Encoding.UTF8.GetBytes("version=2\n"));
        await Should.ThrowAsync<NotSupportedException>(() => h.TrimAsync());
    }

    // For a caller that has no next time, as a close and a restore do. A run does not wait.
    [TestMethod]
    public async Task HeldLease_IsWaitedForOnce_IfTheCallerAsksForThat()
    {
        var time = new ManualTimeProvider(RepoOwnerTestHarness.StartTime);
        var target = new FakeBackupTarget(1, time) { LeasePeriod = TimeSpan.FromMinutes(1) };
        await using var h = NewHarness(target);
        await h.Chain.BaseAsync(1, ["x"]);
        await target.OpenWriterAsync(h.Chain.Address, BackupChainOpenMode.Existing, default);
        target.CrashWriter(h.Chain.Address);
        var options = new BackupTrimOptions { LookAtTime = (_, _) => throw new InvalidOperationException("No look is needed.") };

        (await Should.ThrowAsync<BackupTargetException>(() => TrimAsync(false))).Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);

        var trim = TrimAsync(true);
        await RepoOwnerTestHarness.WaitUntilAsync(() => time.ManualTimersSet is 1);
        time.Advance(TimeSpan.FromMinutes(1));
        trim.IsCompleted.ShouldBeFalse();
        time.Advance(BackupChainLease.Margin);
        (await trim.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).ShouldNotBeNull();

        // The local files are in the directory of the system for such files, if there is no other.
        Task<BackupTrimResult?> TrimAsync(bool waitsForLease)
        {
            return BackupChainTrim.TrimChainAsync(target, h.Chain.Address, options, waitsForLease, time.ManualTimers, workDirectory: null, default);
        }
    }
}
