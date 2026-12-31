using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The second step of a run, resolve (the plan's 5.6 and 7.1 step 2): the lost files that are old enough are put to the resolver, each as a whole
// or not at all, unless a file that one lists can still come to be referenced, and the answers become a waiting file. And the map of unresolved
// files, whose job without a policy is to say which lost files wait and to tidy the lost files whose files have all gone.
[PrefixTestClass]
public sealed class RepoHousekeepingResolutionTests
{
    private const IndeterminateResolution Keep = IndeterminateResolution.Keep;
    private const IndeterminateResolution Delete = IndeterminateResolution.Delete;

    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    // Without a resolver

    [TestMethod]
    public async Task Resolve_WithoutAResolver_ListsAndReadsNoLostFile_AndSaysWhy()
    {
        await using var h = await CreateAsync();

        await h.LostAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.Time.Advance(Day);

        var steps = h.RecordSteps();
        var result = await h.RunToCompletionAsync(h.Due);

        (h.Run.HasResolver, result.ResolutionSkipped, result.LostFilesDue, result.LostFilesMapped).ShouldBe((false, ResolutionSkipReason.NoResolver, 0, 0));
        steps.ShouldNotContain(RepoHousekeepingStep.LostListed);
        steps.ShouldNotContain(RepoHousekeepingStep.LostFileMapping);
        h.LostFiles().Count.ShouldBe(1);
    }

    // When a lost file is old enough

    [TestMethod]
    public async Task Resolve_LostFileOfThisSession_IsOldEnoughByTheMonotonicClock_NotByTheSystemClock()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var wait = h.Journal.LongestDatabaseCommit;
        var tx = await h.LostAsync(adds: 1);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.LostFiles().Count.ShouldBe(1);

        // Just inside the wait by the monotonic clock, with a system clock that has jumped a day ahead: by the time in its name alone the lost
        // file would be old enough.
        h.Time.Advance(wait - Second);
        h.Time.UtcNow += Day;

        var inside = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (inside.ResolutionSkipped, inside.LostFilesDue, resolver.SizeAsked, resolver.Calls.Count).ShouldBe((ResolutionSkipReason.NothingDue, 0, 0, 0));

        // Just outside it.
        h.Time.Advance(Second);
        var outside = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (outside.ResolutionSkipped, outside.LostFilesDue, outside.LostFilesResolved, outside.FilesResolvedKept).ShouldBe((ResolutionSkipReason.None, 1, 1, 1));
        resolver.Asked.ShouldBe([tx.File]);
        h.LostFiles().ShouldBeEmpty();

        // The reading of when it became lost goes with its last lost file.
        h.Journal.TryGetLostTimestamp(tx.Id, out _).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Resolve_LostFileFromBeforeTheSession_IsOldEnoughByTheTimeInItsName_PlusTheSecondThatANameLeavesOut()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var wait = h.Journal.LongestDatabaseCommit;
        var file = h.CreateFile();

        // The time in a name is cut down to the second, so the wait from a name is one second longer: this one is a second short of it.
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - wait, false, JournalLine.Add(file));

        var inside = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (inside.ResolutionSkipped, inside.LostFilesDue, inside.LostFilesMapped, resolver.Calls.Count).ShouldBe((ResolutionSkipReason.NothingDue, 0, 0, 0));

        h.Time.Advance(Second);
        var outside = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (outside.LostFilesDue, outside.LostFilesMapped, outside.LostFilesResolved).ShouldBe((1, 1, 1));
        resolver.Asked.ShouldBe([file]);
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Resolve_NameDatedAheadOfTheClock_IsRenamedToTheCurrentTime_AndIsOldEnoughFromThen()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var wait = h.Journal.LongestDatabaseCommit;
        var tx = JournalTransactionId.Create();
        var file = h.CreateFile();

        h.WriteLost(tx, h.UtcNow + Day, false, JournalLine.Add(file));
        var renamedAt = h.UtcNow;

        var first = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (first.LostFilesRenamedFromAhead, first.LostFilesDue).ShouldBe((1, 0));
        h.LostFiles().ShouldBe([LostName(tx, renamedAt)]);

        h.Time.Advance(wait);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesDue.ShouldBe(0);

        h.Time.Advance(Second);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesResolved.ShouldBe(1);

        resolver.Asked.ShouldBe([file]);
    }

    [TestMethod]
    public async Task Resolve_LostFileThatTheResolverFailedOn_IsRememberedUnderTheNameThatAStepOfTheClockGivesIt()
    {
        var failure = new InvalidOperationException("No row can be read for this file.");
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var wait = h.Journal.LongestDatabaseCommit;
        var bad = h.CreateFile();
        var tx = new JournalTransactionId(1);

        resolver.Answer = id => id == bad ? throw failure : Keep;
        h.WriteLost(tx, h.UtcNow - Hour, false, JournalLine.Add(bad));
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).ResolverFailure.ShouldBeSameAs(failure);

        // The clock steps back past the time in the name.
        h.Time.UtcNow -= Day;
        var renamedAt = h.UtcNow;

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesRenamedFromAhead.ShouldBe(1);
        h.LostFiles().ShouldBe([LostName(tx, renamedAt)]);

        // Others on both sides of it, whatever order the volume lists names in. Each is asked about before the one that failed, which ends the asking.
        var good = h.CreateFiles(6);

        for (int i = 0; i < good.Length; i++)
        {
            ulong id = i % 2 is 0 ? (ulong)(i + 2) : ulong.MaxValue - (ulong)i;
            h.WriteLost(new JournalTransactionId(id), renamedAt, false, JournalLine.Add(good[i]));
        }

        h.Time.Advance(wait + Second);
        int askedBefore = resolver.Asked.Count;
        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.LostFilesResolved, result.ResolverFailure).ShouldBe((good.Length, failure));
        resolver.Asked[askedBefore..^1].ShouldBe(good, ignoreOrder: true);
        resolver.Asked[^1].ShouldBe(bad);
    }

    [TestMethod]
    public async Task Resolve_AfterARestart_CountsTheWaitFromTheWholeSecondOfTheName_AndNeverAsksBeforeTheWaitIsOver()
    {
        var resolver = new TestFileResolver();
        var h = await CreateAsync(resolver: resolver);

        try
        {
            var wait = h.Journal.LongestDatabaseCommit;

            // Lost nine tenths into a second: the name of the lost file holds the start of that second.
            h.Time.Advance(TimeSpan.FromMilliseconds(900));
            var lostAt = h.UtcNow;

            await h.LostAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            h.LostFiles().ShouldHaveSingleItem();

            // A new process has no monotonic reading, and goes by the name.
            h = await h.RestartAsync();

            h.Time.Advance(wait - TimeSpan.FromMilliseconds(500));
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesDue.ShouldBe(0);
            (h.UtcNow < lostAt + wait, resolver.Calls.Count).ShouldBe((true, 0));

            h.Time.Advance(Second);
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesResolved.ShouldBe(1);
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Resolve_NameThatAStepOfTheClockPutAhead_IsNotRenamed_ForATransactionThatThisSessionMadeLost()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var wait = h.Journal.LongestDatabaseCommit;

        // Made lost while the clock was right, and its lost file written under that time.
        var tx = await h.LostAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        string name = h.LostFiles().ShouldHaveSingleItem();

        // The clock steps back an hour: the name is ahead of it now. Renaming it would write the wrong time into the name, for a session after
        // the clock is put right to count a shorter wait from. The wait of this session goes by the monotonic clock in any case.
        h.Time.UtcNow -= Hour;

        var behind = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (behind.LostFilesRenamedFromAhead, behind.LostFilesDue).ShouldBe((0, 0));
        h.LostFiles().ShouldBe([name]);

        h.Time.Advance(wait);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesResolved.ShouldBe(1);
        resolver.Asked.ShouldBe([tx.File]);
    }

    [TestMethod]
    public async Task Resolve_StagedTransactionThatARunMadeLost_WaitsByTheMonotonicClock_WhateverTheSystemClockDoes()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var wait = h.Journal.LongestDatabaseCommit;
        var staged = new JournalTransactionId(51);
        var file = h.CreateFile();

        // The lines of an instance that had lost the lock: a staged transaction, whose database commit may be in flight. A run makes it lost.
        h.WriteSegment(2, JournalSegmentLine.Add(staged, file), JournalSegmentLine.Staged(staged));
        await h.OpenAsync(adds: 1);

        var made = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (made.AbandonedMadeLost, made.LostFilesWritten, h.Journal.TryGetLostTimestamp(staged, out _)).ShouldBe((1, 1, true));

        // The system clock jumps a day ahead, and the monotonic clock does not: the transaction has not been lost for the wait.
        h.Time.UtcNow += Day;

        var jumped = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (jumped.LostFilesDue, resolver.Calls.Count).ShouldBe((0, 0));

        h.Time.Advance(wait);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesResolved.ShouldBe(1);
        resolver.Asked.ShouldBe([file]);
    }

    // A resolver that fails on one lost file, a lost file that cannot be deleted, a file listed twice, and damage

    [TestMethod]
    public async Task Resolve_ResolverThatFailsOnOneLostFileEveryTime_IsStillAskedAboutTheOthers_AndFailsOnceARun()
    {
        var failure = new InvalidOperationException("No row can be read for this file.");
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);

        var (bad, good) = (h.CreateFile(), h.CreateFile());
        resolver.Answer = id => id == bad ? throw failure : Keep;

        string badName = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(bad));
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(good));

        // Whichever of the two the listing gives first: the one that fails goes after the others from the second run on.
        var first = await h.RunToCompletionAsync(RepoRunCutOff.None);
        var second = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (first.ResolverFailure, second.ResolverFailure).ShouldBe((failure, failure));
        (first.LostFilesResolved + second.LostFilesResolved).ShouldBe(1);
        h.LostFiles().ShouldBe([badName]);
        resolver.Asked.Count(id => id == good).ShouldBe(1);

        // Nothing but the one that fails is left, and it is asked about once a run.
        int calls = resolver.Calls.Count;
        var third = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (third.ResolverFailure, third.ResolutionSkipped, resolver.Calls.Count).ShouldBe((failure, ResolutionSkipReason.ResolverFailed, calls + 1));

        resolver.Answer = _ => Keep;
        var answered = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (answered.ResolverFailure, answered.LostFilesResolved, h.LostFiles().Count).ShouldBe((null, 1, 0));
    }

    [TestMethod]
    public async Task Resolve_LostFileThatCannotBeDeletedAfterItsResolution_IsNotResolvedAgainInTheSession_OnlyDeleted()
    {
        RepoOwnerTestHarness.RequireWindows("A handle that does not share deletion keeps a deletion out");

        var resolver = new TestFileResolver { Answer = _ => Delete };
        await using var h = await CreateAsync(resolver: resolver);
        var file = h.CreateFile();
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(file));

        FileStream? held = null;

        h.At(
            RepoHousekeepingStep.ResolutionMoving,
            () => held = File.Open(h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, FileMode.Open, FileAccess.Read, FileShare.Read));

        try
        {
            var first = await h.RunToCompletionAsync(RepoRunCutOff.None);

            (first.LostFilesResolved, first.ResolvedLostFilesNotDeleted, resolver.Calls.Count).ShouldBe((1, 1, 1));
            h.LostFiles().ShouldBe([name]);
            h.WaitingFiles().Count.ShouldBe(1);

            // While it is held, a run tries the deletion again and asks nothing: one waiting file, however many runs.
            for (int i = 0; i < 3; i++)
            {
                var again = await h.RunToCompletionAsync(RepoRunCutOff.None);

                (again.LostFilesResolved, again.ResolvedLostFilesNotDeleted, resolver.Calls.Count).ShouldBe((0, 1, 1));
            }

            h.LostFiles().ShouldBe([name]);
            h.WaitingFiles().Count.ShouldBe(1);
        }
        finally
        {
            held?.Dispose();
        }

        held.ShouldNotBeNull();

        var released = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (released.ResolvedLostFilesNotDeleted, resolver.Calls.Count, h.LostFiles().Count, h.WaitingFiles().Count).ShouldBe((0, 1, 0, 1));
    }

    [TestMethod]
    public async Task Resolve_LostFileThatListsAFileTwice_PutsItToTheResolverOnceInABlock()
    {
        var resolver = new TestFileResolver { Answer = _ => Delete };
        await using var h = await CreateAsync(resolver: resolver);
        var (twice, once) = (h.CreateFile(), h.CreateFile());

        // A transaction that deleted a file again after its deletions had been written out leaves two lines for it (the plan's 5.3).
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Delete(twice), JournalLine.Add(once), JournalLine.Delete(twice));

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.LostFilesResolved, result.FilesResolvedDeleted).ShouldBe((1, 2));
        resolver.Calls.ShouldHaveSingleItem().ShouldBe([twice, once]);
        h.WaitingDeletions().Order().ShouldBe(new[] { twice, once }.Order());
    }

    [TestMethod]
    public async Task Resolve_DamagedLostFileThatIsNotOldEnough_KeepsTheStepFromResolvingAnything_UntilItIsOldEnough()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var wait = h.Journal.LongestDatabaseCommit;
        var (shared, own) = (h.CreateFile(), h.CreateFile());

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(own), JournalLine.Delete(shared));
        string young = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, false, JournalLine.Add(shared));

        // Damage in the young one: content that a write cut short by a crash cannot explain. Its line that names the shared file could be among
        // what the damage took, so what it holds back is not known.
        File.WriteAllBytes(
            h.Directory.LostDirectory.CombineFile(young, PathOptions.None).PathExport,
            [.. RecordContent(JournalLine.Add(own)), .. "garbage\n"u8, .. RecordContent(JournalLine.Add(own))[^39..]]);

        var held = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (held.ResolutionSkipped, held.LostFilesDue, held.DamagedLostFiles, held.LostFilesResolved, resolver.Calls.Count)
            .ShouldBe((ResolutionSkipReason.LostFileUnreadable, 1, 1, 0, 0));

        // Once it is old enough no database commit of its transaction can land, and both are resolved, the damaged one by its well-formed lines.
        h.Time.Advance(wait + Second);
        var resolved = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (resolved.LostFilesDue, resolved.LostFilesResolved, h.LostFiles().Count).ShouldBe((2, 2, 0));
    }

    // The two conditions under which a lost file waits

    [TestMethod]
    [DataRow("open")]
    [DataRow("staged")]
    public async Task Resolve_LostFileListingAFileThatAnUnfinishedTransactionIsAdding_Waits_AndTheResolverIsNotAsked(string state)
    {
        var resolver = new TestFileResolver { Answer = _ => Delete };
        await using var h = await CreateAsync(resolver: resolver);
        var other = h.CreateFile();
        var adding = state is "open" ? await h.OpenAsync(adds: 1) : await h.StagedAsync(adds: 1);

        h.Time.Advance(Minute);
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(other), JournalLine.Add(adding.File));

        var waiting = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (waiting.LostFilesDue, waiting.LostFilesWaiting, waiting.LostFilesResolved, waiting.OldestBlockingTransactionAge).ShouldBe((1, 1, 0, Minute));
        (waiting.ResolutionSkipped, resolver.SizeAsked, resolver.Calls.Count).ShouldBe((ResolutionSkipReason.Waiting, 0, 0));
        h.WaitingFiles().ShouldBeEmpty();

        // Once the transaction has committed, nothing can come to reference the file any more than it does.
        if (state is "open")
            (await h.Journal.StageAndBeginAttemptAsync(adding.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        (await h.Journal.CommitAsync(adding.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        var resolved = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (resolved.LostFilesWaiting, resolved.LostFilesResolved, resolved.FilesResolvedDeleted, resolved.OldestBlockingTransactionAge).ShouldBe((0, 1, 2, null));
        resolver.Asked.ShouldBe([other, adding.File]);
    }

    [TestMethod]
    public async Task Resolve_LostFileSharingAFileWithOneThatIsNotOldEnough_Waits_UntilThatOneIs()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var wait = h.Journal.LongestDatabaseCommit;
        var (shared, own) = (h.CreateFile(), h.CreateFile());

        string old = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(own), JournalLine.Delete(shared));
        string young = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, false, JournalLine.Add(shared));

        var waiting = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (waiting.LostFilesDue, waiting.LostFilesWaiting, waiting.LostFilesMapped, waiting.LostFilesResolved).ShouldBe((1, 1, 2, 0));
        (waiting.OldestBlockingTransactionAge, resolver.Calls.Count).ShouldBe((null, 0));
        h.LostFiles().ShouldBe(new[] { old, young }.Order(StringComparer.Ordinal));

        // The young one's database commit can no longer land once it is old enough itself, and both are resolved.
        h.Time.Advance(wait + Second);
        var resolved = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (resolved.LostFilesDue, resolved.LostFilesWaiting, resolved.LostFilesResolved).ShouldBe((2, 0, 2));
        resolver.Asked.Order().ShouldBe(new[] { own, shared, shared }.Order());
        h.LostFiles().ShouldBeEmpty();
    }

    // Late commits

    [TestMethod]
    public async Task Resolve_LostTransactionWithALateCommitNoted_IsNotResolved_AndTheRunReadsItAsCommitted()
    {
        var resolver = new TestFileResolver { Answer = _ => Delete };
        await using var h = await CreateAsync(resolver: resolver);
        var tx = await h.LostAsync(adds: 1);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.Time.Advance(Day);
        await h.CommitLateAsync(tx);

        var result = await h.RunToCompletionAsync(h.Due);

        (result.LostFilesDue, result.ResolutionSkipped, resolver.Calls.Count).ShouldBe((0, ResolutionSkipReason.NothingDue, 0));
        (result.LostFilesReadAsCommitted, result.LostFilesDeleted).ShouldBe((1, 1));
        (h.WhereIs(tx.File), h.LostFiles().Count, h.WaitingFiles().Count).ShouldBe(("files", 0, 0));
    }

    [TestMethod]
    public async Task Resolve_LateCommitNotedBeforeTheMove_WritesNothing_LeavesTheLostFile_AndTheCommitStands()
    {
        var resolver = new TestFileResolver { Answer = _ => Delete };
        await using var h = await CreateAsync(resolver: resolver);
        var tx = await h.LostAsync(adds: 1);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.Time.Advance(Day);

        // The commit lands after the resolver has answered and before the hold that ends the resolution.
        h.At(RepoHousekeepingStep.ResolutionMoving, () => h.CommitLateAsync(tx).GetAwaiter().GetResult());

        var result = await h.RunToCompletionAsync(h.Due);

        (result.LostFilesDue, result.ResolutionsCrossedByLateCommit, result.LostFilesResolved, result.FilesResolvedDeleted).ShouldBe((1, 1, 0, 0));
        resolver.Asked.ShouldBe([tx.File]);

        // No waiting file, and no temporary file of it. The same run reads the lost file as committed and deletes it.
        (h.WaitingFiles().Count, h.JournalFiles().Count(f => f.EndsWith(".tmp", StringComparison.Ordinal))).ShouldBe((0, 0));
        (result.LostFilesReadAsCommitted, h.LostFiles().Count, h.WhereIs(tx.File)).ShouldBe((1, 0, "files"));
    }

    // The resolver's answers

    [TestMethod]
    public async Task Resolve_AsksOnlyAboutFilesThatAreThere_DeletesAMarkedOrMainlessGroupUnasked_AndDropsAFileWithNoGroup()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var tx = JournalTransactionId.Create();
        var (there, marked, mainless, gone) = (h.CreateFile(), h.CreateFile(), NewFileId(), NewFileId());

        File.WriteAllBytes(RepoLayout.GetDeletedMarker(h.Layout.GetGroupDirectory(marked)).PathExport, []);
        h.Layout.GetGroupDirectory(mainless).Create();

        h.WriteLost(tx, h.UtcNow - Day, false, JournalLine.Add(there), JournalLine.Add(marked), JournalLine.Delete(mainless), JournalLine.Add(gone));
        var resolvedAt = h.UtcNow;

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.LostFilesResolved, result.FilesResolvedKept, result.FilesResolvedDeleted).ShouldBe((1, 1, 0));
        (result.FilesDeletedUnasked, result.FilesDropped).ShouldBe((2, 1));
        resolver.Asked.ShouldBe([there]);

        h.WaitingFiles().ShouldBe([ResolutionName(resolvedAt, tx)]);
        h.ReadWaiting(ResolutionName(resolvedAt, tx)).ShouldBe([JournalLine.Delete(marked), JournalLine.Delete(mainless)]);
        h.LostFiles().ShouldBeEmpty();

        // The journal holds the day folder, so the run that finds the waiting file due is the next one that has a cut-off.
        h.HeldWaitingDays().ShouldBe([resolvedAt.Date]);
        h.Time.Advance(2 * Second);

        (await h.RunToCompletionAsync(h.Due)).WaitingFilesRead.ShouldBe(1);
        (h.WhereIs(there), h.WhereIs(marked), h.WhereIs(mainless), h.WaitingFiles().Count).ShouldBe(("files", "gone", "gone", 0));
    }

    [TestMethod]
    public async Task Resolve_AllAnswersKeep_WritesNoWaitingFile_AndDeletesTheLostFile()
    {
        var resolver = new TestFileResolver { Answer = _ => Keep };
        await using var h = await CreateAsync(resolver: resolver);
        var files = h.CreateFiles(3);

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, [.. files.Select(JournalLine.Add)]);

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.LostFilesResolved, result.FilesResolvedKept, result.FilesResolvedDeleted, result.ResolvedLostFilesNotDeleted).ShouldBe((1, 3, 0, 0));
        (h.LostFiles().Count, h.WaitingFiles().Count, h.WaitingDays().Count).ShouldBe((0, 0, 0));
        files.ShouldAllBe(file => h.WhereIs(file) == "files");
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(int.MaxValue)]
    public async Task Resolve_LostFileLargerThanABlock_IsAskedBlockByBlock_AndResolvedAsAWhole(int size)
    {
        var resolver = new TestFileResolver { Size = size, Answer = _ => Delete };
        await using var h = await CreateAsync(resolver: resolver);
        var tx = JournalTransactionId.Create();
        var files = h.CreateFiles(5);

        h.WriteLost(tx, h.UtcNow - Day, false, [.. files.Select(JournalLine.Add)]);
        var resolvedAt = h.UtcNow;

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        // A resolver that accepts any number is asked in blocks that the run holds in memory.
        int block = Math.Min(size, RepoHousekeeping.MaxResolverBlockSize);

        resolver.Calls.Select(call => call.Length).ShouldBe(files.Chunk(block).Select(chunk => chunk.Length));
        resolver.Asked.ShouldBe(files);
        resolver.SizeAsked.ShouldBe(1);
        (result.LostFilesResolved, result.FilesResolvedDeleted).ShouldBe((1, 5));
        h.ReadWaiting(ResolutionName(resolvedAt, tx)).ShouldBe([.. files.Select(JournalLine.Delete)]);
    }

    [TestMethod]
    public async Task Resolve_DeleteAnswer_IsHeldByTheRemovalRule_CountedFromTheResolution()
    {
        var resolver = new TestFileResolver { Answer = _ => Delete };
        await using var h = await CreateAsync(removalRule: DeletedFileRemoval.After(Hour), resolver: resolver);
        var tx = JournalTransactionId.Create();
        var file = h.CreateFile();

        // Lost for a week: the deletion counts from the answer, not from the transaction.
        h.WriteLost(tx, h.UtcNow - (7 * Day), false, JournalLine.Add(file));
        var resolvedAt = h.UtcNow;

        (await RunAsync(h)).LostFilesResolved.ShouldBe(1);
        h.WaitingFiles().ShouldBe([ResolutionName(resolvedAt, tx)]);
        h.WhereIs(file).ShouldBe("files");

        h.Time.Advance(Hour - Second);
        (await RunAsync(h)).FilesRemoved.ShouldBe(0);
        h.WhereIs(file).ShouldBe("files");

        h.Time.Advance(2 * Second);
        (await RunAsync(h)).FilesRemoved.ShouldBe(1);
        (h.WhereIs(file), h.WaitingFiles().Count).ShouldBe(("gone", 0));

        static async Task<RepoRunStepsResult> RunAsync(RepoHousekeepingTestHarness h)
        {
            var result = await h.Run.RunStepsAsync();
            result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, result.Error?.ToString());

            return result;
        }
    }

    // Failures of the resolver

    [TestMethod]
    [DataRow("throws")]
    [DataRow("unspecified")]
    [DataRow("no answer")]
    public async Task Resolve_ResolverThatFails_LeavesTheLostFileUntouched_DeletesItsTemporaryFile_AndTheRunGoesOn(string failure)
    {
        var thrown = new InvalidOperationException("The database is not there.");
        var resolver = new TestFileResolver { Size = 1 };
        var options = new RepoHousekeepingOptions { CarriedLineBufferSize = 1 };
        await using var h = await CreateAsync(options, resolver: resolver);
        var files = h.CreateFiles(3);
        var deleted = h.CreateFile();

        // The third call fails, after two Delete answers, of which the run has written the first out to the temporary file.
        resolver.Answer = file => (file == files[2], failure) switch
        {
            (false, _) => Delete,
            (true, "unspecified") => IndeterminateResolution.Unspecified,
            (true, "no answer") => (IndeterminateResolution)7,
            _ => throw thrown,
        };

        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, [.. files.Select(JournalLine.Add)]);
        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(h.Due);

        if (failure is "throws")
            result.ResolverFailure.ShouldBeSameAs(thrown);
        else
            result.ResolverFailure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(failure is "unspecified" ? "unspecified" : "no answer");

        (result.ResolutionSkipped, result.LostFilesResolved, result.FilesResolvedDeleted, resolver.Calls.Count)
            .ShouldBe((ResolutionSkipReason.ResolverFailed, 0, 0, 3));
        h.LostFiles().ShouldBe([name]);
        h.WaitingFiles().ShouldBeEmpty();
        h.JournalFiles().ShouldNotContain(f => f.EndsWith(".tmp", StringComparison.Ordinal));
        files.ShouldAllBe(file => h.WhereIs(file) == "files");

        // The rest of the run is made.
        (result.HasCut, result.FilesRemoved, h.WhereIs(deleted)).ShouldBe((true, 1, "gone"));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(null)]
    public async Task Resolve_ResolverThatNamesABlockSizeBelowOne_OrWhoseSizeThrows_IsAFailure_AndIsAskedNothing(int? size)
    {
        var resolver = new TestFileResolver { Size = size ?? 1, SizeFailure = size is null ? new InvalidOperationException("No size.") : null };
        await using var h = await CreateAsync(resolver: resolver);
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(h.CreateFile()));

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        var error = result.ResolverFailure.ShouldBeOfType<InvalidOperationException>();

        if (size is not null)
            error.Message.ShouldContain($"accepts {size} files at a time");

        (result.ResolutionSkipped, resolver.SizeAsked, resolver.Calls.Count).ShouldBe((ResolutionSkipReason.ResolverFailed, 1, 0));
        h.LostFiles().ShouldBe([name]);
    }

    [TestMethod]
    public async Task Resolve_FailureOfOneLostFile_StopsTheStep_AndKeepsWhatWasResolvedBefore()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var (first, second) = (h.CreateFile(), h.CreateFile());

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - (2 * Day), false, JournalLine.Add(first));
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(second));

        resolver.Inside = (call, _) => call is 2 ? Task.FromException(new IOException("The database went away.")) : Task.CompletedTask;

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        // Something was resolved, so the step is not said to have been skipped; the failure is reported all the same.
        (result.LostFilesResolved, result.ResolutionSkipped, resolver.Calls.Count).ShouldBe((1, ResolutionSkipReason.None, 2));
        result.ResolverFailure.ShouldBeOfType<IOException>();

        // The lost file that was asked about second is left as it was.
        string left = h.LostFiles().ShouldHaveSingleItem();
        h.ReadLost(left).ShouldBe([JournalLine.Add(resolver.Calls[1][0])]);
    }

    [TestMethod]
    public async Task Resolve_RunCancelledInsideTheResolver_EndsCanceled_LeavesTheLostFileUntouched_AndNoTemporaryFile()
    {
        var resolver = new TestFileResolver { Size = 1, Answer = _ => Delete };
        var options = new RepoHousekeepingOptions { CarriedLineBufferSize = 1 };
        await using var h = await CreateAsync(options, resolver: resolver);
        using var cancellation = new CancellationTokenSource();
        var files = h.CreateFiles(3);
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, [.. files.Select(JournalLine.Add)]);

        resolver.Inside = async (call, token) =>
        {
            if (call is not 3)
                return;

            await cancellation.CancelAsync();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        };

        var result = await h.RunAsync(RepoRunCutOff.None, cancellation.Token);

        (result.Outcome, result.ResolverFailure, result.LostFilesResolved).ShouldBe((RepoRunStepsOutcome.Canceled, null, 0));
        h.LostFiles().ShouldBe([name]);
        h.WaitingFiles().ShouldBeEmpty();
        h.JournalFiles().ShouldNotContain(f => f.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Resolve_LostFileThatCannotBeRead_KeepsTheStepFromResolvingAnything()
    {
        RepoOwnerTestHarness.RequireWindows("A handle that shares nothing keeps every other open out");

        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);

        string readable = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - (2 * Day), false, JournalLine.Add(h.CreateFile()));
        string held = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(h.CreateFile()));

        using (File.Open(h.Directory.LostDirectory.CombineFile(held, PathOptions.None).PathExport, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

            (result.ResolutionSkipped, result.UnreadableLostFiles, result.LostFilesResolved, resolver.Calls.Count)
                .ShouldBe((ResolutionSkipReason.LostFileUnreadable, 1, 0, 0));
        }

        // A lost file that cannot be read is not damage: nothing is reported.
        h.Owner.NoticeCount.ShouldBe(0);
        h.LostFiles().ShouldBe(new[] { readable, held }.Order(StringComparer.Ordinal));

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesResolved.ShouldBe(2);
    }

    // The values of an answer, and the resolver that is made from a delegate

    [TestMethod]
    public void Resolution_ZeroIsUnspecified_SoAnAnswerThatWasNeverWrittenIsNone()
    {
        default(IndeterminateResolution).ShouldBe(IndeterminateResolution.Unspecified);
        ((int)Keep, (int)Delete).ShouldBe((1, 2));
    }

    [TestMethod]
    public async Task Resolve_ResolverMadeFromADelegate_AsksItAboutEachFileInTurn_AndTakesTheDefaultNumberOfFilesInACall()
    {
        var asked = new List<Guid>();
        Guid deleted = default;

        Should.Throw<ArgumentNullException>(() => IndeterminateFileResolver.Create(null!));

        var resolver = IndeterminateFileResolver.Create((fileId, _) =>
        {
            asked.Add(fileId.Guid);
            return ValueTask.FromResult(fileId.Guid == deleted ? Delete : Keep);
        });

        resolver.MaxBlockSize.ShouldBe(1000);

        await using var h = await CreateAsync(resolver: resolver);
        var tx = JournalTransactionId.Create();
        var files = h.CreateFiles(3);
        deleted = files[1];

        h.WriteLost(tx, h.UtcNow - Day, false, [.. files.Select(JournalLine.Add)]);
        var resolvedAt = h.UtcNow;

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.LostFilesResolved, result.FilesResolvedKept, result.FilesResolvedDeleted).ShouldBe((1, 2, 1));
        asked.ShouldBe(files);
        h.ReadWaiting(ResolutionName(resolvedAt, tx)).ShouldBe([JournalLine.Delete(deleted)]);
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(7)]
    public async Task Resolve_ResolverMadeFromADelegateThatGivesNoAnswerForAFile_Fails_ResolvesNothing_AndIsNotAskedAboutTheRest(int answer)
    {
        var asked = new List<Guid>();
        Guid unanswered = default;

        var resolver = IndeterminateFileResolver.Create((fileId, _) =>
        {
            asked.Add(fileId.Guid);
            return ValueTask.FromResult(fileId.Guid == unanswered ? (IndeterminateResolution)answer : Delete);
        });

        await using var h = await CreateAsync(resolver: resolver);
        var files = h.CreateFiles(3);
        unanswered = files[1];

        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, [.. files.Select(JournalLine.Add)]);

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        result.ResolverFailure.ShouldBeOfType<InvalidOperationException>();
        (result.ResolutionSkipped, result.LostFilesResolved, result.FilesResolvedDeleted).ShouldBe((ResolutionSkipReason.ResolverFailed, 0, 0));
        asked.ShouldBe([files[0], files[1]]);
        h.LostFiles().ShouldBe([name]);

        foreach (var file in files)
            h.WhereIs(file).ShouldBe("files");
    }

    [TestMethod]
    public void FinishedException_OfAReasonThatIsNotOne_Throws()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new RepoTransactionFinishedException((RepoTransactionEndReason)5));
        new RepoTransactionFinishedException(RepoTransactionEndReason.Lost).Reason.ShouldBe(RepoTransactionEndReason.Lost);

        var idle = new RepoTransactionFinishedException(RepoTransactionEndReason.Idle);
        idle.Reason.ShouldBe(RepoTransactionEndReason.Idle);
        idle.Message.ShouldStartWith("The transaction was rolled back because it was idle for longer than the MaxTransactionIdleTime of the repository.");
    }

    // A crash between the move and the deletion of the lost file

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Resolve_InterruptedBetweenTheMoveAndTheDeletionOfTheLostFile_IsResolvedAgain_AndTheCopiesAreHarmless(bool restarts)
    {
        var resolver = new TestFileResolver { Answer = _ => Delete };
        var h = await CreateAsync(resolver: resolver);

        try
        {
            var tx = JournalTransactionId.Create();
            var (added, deleted) = (h.CreateFile(), h.CreateFile());
            string name = h.WriteLost(tx, h.UtcNow - Day, false, JournalLine.Add(added), JournalLine.Delete(deleted));
            var firstAt = h.UtcNow;

            h.Journal.StepHook = (step, _) =>
            {
                if (step is JournalStep.ResolutionMoved)
                    throw new SimulatedCrashException();
            };

            await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
            h.Journal.StepHook = null;

            // Both are there, and the journal knows of the day folder.
            h.WaitingFiles().ShouldBe([ResolutionName(firstAt, tx)]);
            h.LostFiles().ShouldBe([name]);
            h.HeldWaitingDays().ShouldBe([firstAt.Date]);

            if (restarts)
                h = await h.RestartAsync();

            var again = await h.RunToCompletionAsync(RepoRunCutOff.None);

            (again.LostFilesResolved, again.FilesResolvedDeleted, h.LostFiles().Count, h.WaitingFiles().Count).ShouldBe((1, 2, 0, 2));

            // Each deletion is carried out once, and the second copy finds its groups gone.
            h.Time.Advance(2 * Second);
            await h.SettleAsync(h.Due);

            (h.WhereIs(added), h.WhereIs(deleted), h.WaitingFiles().Count).ShouldBe(("gone", "gone", 0));
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // The tidying of lost files whose files have gone

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Tidy_LostFileWhoseFilesAreAllDeletedByLaterCommits_IsDeletedByTheRunThatDeletesTheLast(bool hasResolver)
    {
        var resolver = hasResolver ? new TestFileResolver() : null;
        await using var h = await CreateAsync(resolver: resolver);
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.LostFiles().Count.ShouldBe(1);

        // The lost transaction's database commit landed after all, and later commits delete both of its files.
        await h.CommittedAsync(adds: 0, tx.File);
        h.Time.Advance(2 * Second);

        var first = await h.RunToCompletionAsync(h.Due);

        (first.FilesRemoved, first.LostFilesMapped, first.LostFilesFlagged, first.FlaggedLostFilesDeleted).ShouldBe((1, 1, 1, 0));
        h.LostFiles().Count.ShouldBe(1);

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var second = await h.RunToCompletionAsync(h.Due);

        (second.FilesRemoved, second.LostFilesFlagged, second.FlaggedLostFilesDeleted).ShouldBe((1, 1, 1));
        h.LostFiles().ShouldBeEmpty();
        h.Journal.TryGetLostTimestamp(tx.Id, out _).ShouldBeFalse();

        // It was never old enough to be resolved.
        resolver?.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(1024)]
    [DataRow(1)]
    public async Task Tidy_LostFileThatTheRunWritesItself_IsFlaggedByADeletionOfTheSameRun(int lineBuffer)
    {
        await using var h = await CreateAsync(new RepoHousekeepingOptions { CarriedLineBufferSize = lineBuffer });
        var (first, second) = (h.CreateFile(), h.CreateFile());

        // A lost transaction that deleted two files, and the commit of other deletions of them, in the same input. With a buffer of one line the
        // run has written the first line of the lost file out to its temporary file, and holds the second, when it builds the map.
        await h.LostAsync(adds: 0, first, second);
        await h.CommittedAsync(adds: 0, first, second);
        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(h.Due);

        (result.LostFilesWritten, result.FilesRemoved, result.LostFilesMapped, result.LostFilesFlagged, result.FlaggedLostFilesDeleted).ShouldBe((1, 2, 1, 1, 1));
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Tidy_LostFileWithAFileLeft_IsNotDeleted_AndIsNeverRewritten()
    {
        await using var h = await CreateAsync();
        var (gone, left) = (h.CreateFile(), h.CreateFile());
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, false, JournalLine.Add(gone), JournalLine.Add(left));

        await h.CommittedAsync(adds: 0, gone);
        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(h.Due);

        (result.LostFilesFlagged, result.FlaggedLostFilesDeleted).ShouldBe((1, 0));
        h.ReadLost(name).ShouldBe([JournalLine.Add(gone), JournalLine.Add(left)]);
    }

    // The tidying after an interruption. None of these repositories has a resolver, so nothing but the tidying ever deletes a lost file.

    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.InputDeleted))]
    [DataRow(nameof(RepoHousekeepingStep.FlaggedLostFileDeleting))]
    public async Task Tidy_AfterACrashBeforeTheLostFileIsDeleted_IsMadeByTheNextProcess_OnceItHasADeletionToCarryOut(string step)
    {
        var h = await CreateAsync();

        try
        {
            var deleted = h.CreateFile();
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, false, JournalLine.Add(deleted));

            await h.CommittedAsync(adds: 0, deleted);
            h.Time.Advance(2 * Second);

            h.CrashAt(Enum.Parse<RepoHousekeepingStep>(step));
            await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(h.Due));

            // The deletion was carried out and its line consumed, so no later run carries it out again and flags the lost file by it.
            (h.WhereIs(deleted), h.LostFiles().Count).ShouldBe(("gone", 1));

            h = await h.RestartAsync();

            // A run with no deletion builds no map, and looks at no lost file.
            var idle = await h.RunToCompletionAsync(h.Due);

            (idle.LostFilesMapped, idle.LostFilesFlagged, h.LostFiles().Count).ShouldBe((0, 0, 1));

            // The first map of the session flags every lost file once.
            await h.CommittedAsync(adds: 0, h.CreateFile());
            h.Time.Advance(2 * Second);

            var result = await h.RunToCompletionAsync(h.Due);

            (result.LostFilesMapped, result.LostFilesFlagged, result.FlaggedLostFilesDeleted).ShouldBe((1, 1, 1));
            h.LostFiles().ShouldBeEmpty();
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Tidy_RunCanceledBeforeTheLostFileIsDeleted_IsMadeByTheNextRunOfTheSession_WhichHasNothingToConsume()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = JournalTransactionId.Create();
        h.WriteLost(tx, h.UtcNow, false, JournalLine.Add(deleted));

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        using var cancellation = new CancellationTokenSource();
        h.At(RepoHousekeepingStep.InputDeleted, cancellation.Cancel);

        var canceled = await h.RunAsync(h.Due, cancellation.Token);

        (canceled.Outcome, canceled.LostFilesFlagged, canceled.FlaggedLostFilesDeleted).ShouldBe((RepoRunStepsOutcome.Canceled, 1, 0));
        (h.WhereIs(deleted), h.LostFiles().Count).ShouldBe(("gone", 1));

        var result = await h.RunToCompletionAsync(h.Due);

        (result.HasCut, result.FlaggedLostFilesDeleted).ShouldBe((false, 1));
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Tidy_LostFileThatCannotBeDeleted_StaysFlagged_AndTheNextRunOfTheSessionDeletesIt()
    {
        RepoOwnerTestHarness.RequireWindows("A handle that does not share deletion keeps a deletion out");

        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, false, JournalLine.Add(deleted));

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        FileStream? held = null;

        h.At(
            RepoHousekeepingStep.FlaggedLostFileDeleting,
            () => held = File.Open(h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, FileMode.Open, FileAccess.Read, FileShare.Read));

        try
        {
            var first = await h.RunToCompletionAsync(h.Due);

            (first.LostFilesFlagged, first.FlaggedLostFilesDeleted).ShouldBe((1, 0));
            h.LostFiles().ShouldBe([name]);
        }
        finally
        {
            held?.Dispose();
        }

        held.ShouldNotBeNull();

        (await h.RunToCompletionAsync(h.Due)).FlaggedLostFilesDeleted.ShouldBe(1);
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Tidy_DamagedLostFile_IsNeverDeleted_AndIsCountedOnceInARun()
    {
        await using var h = await CreateAsync();
        var (deleted, other) = (h.CreateFile(), h.CreateFile());
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, false, JournalLine.Add(deleted));
        var file = h.Directory.LostDirectory.CombineFile(name, PathOptions.None);

        // Damage in the lost file: content that a write cut short by a crash cannot explain. The one file that its lines name is deleted.
        File.WriteAllBytes(file.PathExport, [.. RecordContent(JournalLine.Add(deleted)), .. "garbage\n"u8, .. RecordContent(JournalLine.Add(deleted))[^39..]]);
        byte[] content = File.ReadAllBytes(file.PathExport);

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var first = await h.RunToCompletionAsync(h.Due);

        (first.FilesRemoved, first.DamagedLostFiles, first.FlaggedLostFilesDeleted).ShouldBe((1, 1, 0));

        // And a later run with a deletion leaves it alone as well.
        await h.CommittedAsync(adds: 0, other);
        h.Time.Advance(2 * Second);

        var second = await h.RunToCompletionAsync(h.Due);

        (second.FilesRemoved, second.DamagedLostFiles, second.FlaggedLostFilesDeleted).ShouldBe((1, 1, 0));
        h.LostFiles().ShouldBe([name]);
        File.ReadAllBytes(file.PathExport).ShouldBe(content);
    }

    [TestMethod]
    public async Task Resolve_RunThatStopsBeforeTheStep_SaysThatItWasNotReached()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(h.CreateFile()));

        using var cancellation = new CancellationTokenSource();
        h.At(RepoHousekeepingStep.TempCleared, cancellation.Cancel);

        var result = await h.RunAsync(RepoRunCutOff.None, cancellation.Token);

        (result.Outcome, result.ResolutionSkipped, resolver.Calls.Count).ShouldBe((RepoRunStepsOutcome.Canceled, ResolutionSkipReason.NotReached, 0));
    }

    [TestMethod]
    public async Task Map_RunWithNoLostFileOldEnoughAndNoDeletion_ReadsNoLostFile()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow, false, JournalLine.Add(h.CreateFile()));
        await h.CommittedAsync(adds: 1);

        var steps = h.RecordSteps();
        var result = await h.RunToCompletionAsync(h.Due);

        result.HasCut.ShouldBeTrue();
        steps.ShouldContain(RepoHousekeepingStep.LostListed);
        steps.ShouldNotContain(RepoHousekeepingStep.LostFileMapping);
        (result.ResolutionSkipped, result.LostFilesMapped, resolver.SizeAsked).ShouldBe((ResolutionSkipReason.NothingDue, 0, 0));
    }

    // Calls and a dispose from inside the resolver

    [TestMethod]
    public async Task Call_FromInsideTheResolver_Throws_WhereverTheResolverMakesIt_AndTheRunGoesOn()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var errors = new List<Exception>();

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(h.CreateFile()));

        resolver.Inside = async (_, token) =>
        {
            h.Owner.IsInsideRunCallback.ShouldBeTrue();

            errors.Add(await Should.ThrowAsync<InvalidOperationException>(h.Run.RunAsync(token)));
            errors.Add(await Should.ThrowAsync<InvalidOperationException>(Task.Run(() => h.Run.RunAsync(token), token)));
        };

        var result = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        errors.Count.ShouldBe(2);
        errors.ShouldAllBe(error => error.Message.Contains("wait for itself"));
        (result.Outcome, result.ResolverFailure, result.Steps!.LostFilesResolved).ShouldBe((FileRepoRunOutcome.Completed, null, 1));
        h.Owner.IsInsideRunCallback.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Dispose_FromInsideTheResolver_ReturnsAtOnce_AndTheRunEndsDisposed_WithTheLostFileUntouched()
    {
        var resolver = new TestFileResolver { Answer = _ => Delete };
        await using var h = await CreateAsync(resolver: resolver);
        bool? completedAtOnce = null;
        bool? heldAfterDispose = null;

        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(h.CreateFile()));

        resolver.Inside = async (_, token) =>
        {
            var dispose = h.Owner.DisposeAsync();

            completedAtOnce = dispose.IsCompleted;
            await dispose;

            heldAfterDispose = h.Owner.IsLockHeld;
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        };

        var result = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (completedAtOnce, heldAfterDispose, result.Outcome, result.ResolverFailure).ShouldBe((true, true, FileRepoRunOutcome.Disposed, null));
        h.LostFiles().ShouldBe([name]);
        h.WaitingFiles().ShouldBeEmpty();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.IsLockHeld);
    }

    // The result

    [TestMethod]
    public async Task Result_SaysWhatTheResolutionCameTo()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        var (keep, delete) = (h.CreateFile(), h.CreateFile());
        var adding = await h.OpenAsync(adds: 1);

        resolver.Answer = file => file == delete ? Delete : Keep;

        h.Time.Advance(Minute);
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(keep), JournalLine.Add(delete));
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - (2 * Day), false, JournalLine.Add(adding.File));

        var result = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (result.Outcome, result.ResolutionSkipped, result.FilesResolvedKept, result.FilesResolvedDeleted, result.ResolverFailure)
            .ShouldBe((FileRepoRunOutcome.Completed, ResolutionSkipReason.None, 1, 1, null));

        // Counted again at the end, since the run deleted a lost file: the one that waits on the open transaction is left.
        (result.LostFileCount, result.OldestLostFileAge, result.OldestBlockingTransactionAge).ShouldBe((1, 2 * Day, Minute));
        (result.Steps!.HasCountedLostFiles, result.Steps.LostFileCount).ShouldBe((true, 1));

        // A run that fails to ask says so.
        resolver.SizeFailure = new InvalidOperationException("No size.");
        (await h.Journal.RollbackAsync(adding.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        var failed = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (failed.ResolutionSkipped, failed.ResolverFailure).ShouldBe((ResolutionSkipReason.ResolverFailed, resolver.SizeFailure));
    }

    [TestMethod]
    public async Task Result_WithoutAResolver_SaysSo_AndReportsTheLastCountOfTheInstance()
    {
        await using var h = await CreateAsync();

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, false, JournalLine.Add(h.CreateFile()));
        await using var next = await h.RestartAsync();

        next.Time.Advance(Hour);
        var result = await next.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        // The run counted nothing: the count is the session start's, with the age of the oldest as it is now.
        (result.ResolutionSkipped, result.Steps!.HasCountedLostFiles).ShouldBe((ResolutionSkipReason.NoResolver, false));
        (result.LostFileCount, result.OldestLostFileAge).ShouldBe((1, Day + Hour));
    }

    private static string ResolutionName(DateTime time, JournalTransactionId transaction)
    {
        return $"{time:yyyyMMdd}/{JournalWaitingFileName.ForTransaction(time, transaction)}";
    }
}
