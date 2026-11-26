using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The waiting files of the run on the journal: the finished deletions that wait for the removal rule, in a folder for each day (the
// plan's 7.1 and 7.4). A run files them, one for each commit date among the deletions that it does not release; a file is due as a whole, is
// carried out whole and is then deleted; and a name is never overwritten.
[PrefixTestClass]
public sealed class RepoHousekeepingWaitingFileTests
{
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    [TestMethod]
    public async Task Run_FilesOneWaitingFileForEachCommitDate_NamedForTheLatestCommitTimeInIt()
    {
        await using var h = await CreateAsync();
        var (a, b, c) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

        await h.CommittedAsync(adds: 0, a);
        h.Time.Advance(_hour);

        await h.CommittedAsync(adds: 0, b);
        var firstDay = h.UtcNow;
        h.Time.Advance(_day);

        await h.CommittedAsync(adds: 0, c);
        var secondDay = h.UtcNow;

        // With no cut-off no deletion is released, and everything else is done.
        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.DeletionLines, result.DeletionsFiled, result.WaitingFilesWritten, result.FilesRemoved).ShouldBe((3, 3, 2, 0));

        h.WaitingFiles().ShouldBe([WaitingName(firstDay, 1), WaitingName(secondDay, 1)]);
        h.ReadWaiting(WaitingName(firstDay, 1)).ShouldBe([JournalLine.Delete(a), JournalLine.Delete(b)]);
        h.ReadWaiting(WaitingName(secondDay, 1)).ShouldBe([JournalLine.Delete(c)]);
        h.WaitingDays().ShouldBe([firstDay.Date, secondDay.Date]);

        // Until a deletion is due its file stays where it is, and stays readable.
        (h.WhereIs(a), h.WhereIs(b), h.WhereIs(c)).ShouldBe(("files", "files", "files"));
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
    }

    [TestMethod]
    public async Task WaitingFile_IsDueAsAWhole_ByTheTimeInItsName()
    {
        await using var h = await CreateAsync();
        var (early, late) = (h.CreateFile(), h.CreateFile());

        await h.CommittedAsync(adds: 0, early);
        var earlyTime = h.UtcNow;
        h.Time.Advance(_hour);

        await h.CommittedAsync(adds: 0, late);
        var lateTime = h.UtcNow;

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.Time.Advance(2 * _day);

        // The cut-off lies between the two deletions. The file is named for the later one, so nothing in it is due: a deletion can wait longer
        // than its own time asks, and is never removed earlier.
        var between = await h.RunToCompletionAsync(RepoRunCutOff.At(earlyTime.AddMinutes(30)));

        (between.HasCut, between.WaitingFilesNotDue, between.EarliestNotDueTime, between.WaitingFilesRead, between.FilesRemoved)
            .ShouldBe((true, 1, lateTime, 0, 0));

        (h.WhereIs(early), h.WhereIs(late)).ShouldBe(("files", "files"));
        h.WaitingFiles().ShouldBe([WaitingName(lateTime, 1)]);

        // Recorded at any moment of a second, a deletion is taken as recorded at the end of it: in the same second as the cut-off it is not due.
        // The journal knows from the run before that nothing in the folder is named for an earlier time, so this run does not even cut.
        (await h.RunToCompletionAsync(RepoRunCutOff.At(lateTime))).HasCut.ShouldBeFalse();

        var after = await h.RunToCompletionAsync(RepoRunCutOff.At(lateTime.AddSeconds(1)));

        (after.WaitingFilesRead, after.FilesRemoved, after.WaitingFilesDeleted, after.DayFoldersRemoved).ShouldBe((1, 2, 1, 1));
        (h.WhereIs(early), h.WhereIs(late)).ShouldBe(("gone", "gone"));
        h.WaitingFiles().ShouldBeEmpty();
        h.WaitingDays().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task WaitingFile_WhoseNameIsTaken_GetsTheNextSecond_AndNothingIsOverwritten()
    {
        await using var h = await CreateAsync();
        var (deleted, other) = (h.CreateFile(), h.CreateFile());

        // The last second of a day.
        h.Time.UtcNow = new DateTimeOffset(2026, 11, 11, 23, 59, 59, TimeSpan.Zero);

        await h.CommittedAsync(adds: 0, deleted);
        var commitTime = h.UtcNow;

        // Something has the name that the run would give its file.
        string taken = h.WriteWaiting(commitTime, 1, other);

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        result.WaitingFilesWritten.ShouldBe(1);

        // The next second is in the folder of the next day.
        string filed = WaitingName(commitTime.AddSeconds(1), 1);

        filed.ShouldStartWith("20261112/20261112T000000Z.");
        h.WaitingFiles().ShouldBe([taken, filed]);
        h.ReadWaiting(taken).ShouldBe([JournalLine.Delete(other)]);
        h.ReadWaiting(filed).ShouldBe([JournalLine.Delete(deleted)]);

        // The journal knows both folders, for the run that finds a file in them due.
        h.Time.Advance(_day);
        var due = await h.RunToCompletionAsync(h.Due);

        (due.WaitingFilesRead, due.FilesRemoved, h.WhereIs(deleted), h.WhereIs(other)).ShouldBe((2, 2, "gone", "gone"));
    }

    [TestMethod]
    public async Task WaitingFile_ThatIsDue_IsCarriedOutWhole_AndThenDeleted_AndWhatItLeavesUnfinishedBecomesPLines()
    {
        await using var h = await CreateAsync();
        var (removed, stuck, absent) = (h.CreateFile(), h.CreateFile(), NewFileId());

        string file = h.WriteWaiting(h.UtcNow, 7, removed, stuck, absent);
        h.NoteWaitingDays();
        h.Time.Advance(_day);

        using var held = h.HoldGroup(stuck);
        var result = await h.RunToCompletionAsync(h.Due);

        (result.HasCut, result.WaitingFilesRead, result.DeletionLines, result.FilesRemoved, result.FilesAlreadyGone, result.StuckGroups)
            .ShouldBe((true, 1, 3, 1, 1, 1));

        (h.WhereIs(removed), h.WhereIs(stuck)).ShouldBe(("gone", "files, marked"));

        // The file is deleted once the carry that holds what it left unfinished is in place, and its folder goes with it.
        (result.WaitingFilesDeleted, result.DayFoldersRemoved, result.CarriedDeletions).ShouldBe((1, 1, 1));
        h.WaitingFiles().ShouldNotContain(file);
        h.WaitingDays().ShouldBeEmpty();
        h.ReleasedDeletions().ShouldBe([stuck]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WaitingFile_ThatWasCarriedOutAndCouldNotBeDeleted_IsOnlyDeletedFromThenOn_AndCarriedOutOnceMoreAfterARestart(bool restarts)
    {
        var h = await CreateAsync();

        try
        {
            var (removed, stuck) = (h.CreateFile(), h.CreateFile());
            string file = h.WriteWaiting(h.UtcNow, 7, removed, stuck);
            bool isHeld = true;

            h.NoteWaitingDays();
            h.Time.Advance(_day);

            // Something holds the waiting file, and a reader holds a file of one of the groups.
            Action<RepoHousekeepingStep, string?> hold = (step, _) =>
            {
                if (step is RepoHousekeepingStep.WaitingFileDeleting && isHeld)
                    throw new IOException("Something holds the file.");
            };

            var held = h.HoldGroup(stuck);
            h.Run.StepHook = hold;

            var first = await h.RunToCompletionAsync(h.Due);

            (first.WaitingFilesRead, first.WaitingFilesDeleted, first.WaitingFilesNotDeleted, first.FilesRemoved, first.StuckGroups).ShouldBe((1, 0, 1, 1, 1));
            (h.Run.FilesLeftAfterActing, h.WhereIs(removed), h.WhereIs(stuck)).ShouldBe((1, "gone", "files, marked"));
            h.WaitingFiles().ShouldBe([file]);
            h.ReleasedDeletions().ShouldBe([stuck]);

            if (restarts)
            {
                // What was remembered is gone with the process, so the file is carried out once more, which is harmless: one group is gone,
                // and the other is in the carry already.
                h = await h.RestartAsync();
                held = h.HoldGroup(stuck);

                var again = await h.RunToCompletionAsync(h.Due);

                (again.WaitingFilesRead, again.WaitingFilesNotReadAgain, again.FilesAlreadyGone, again.StuckGroups, again.DuplicateLines).ShouldBe((1, 0, 1, 1, 1));
                (again.WaitingFilesDeleted, again.DayFoldersRemoved).ShouldBe((1, 1));
            }
            else
            {
                // The same session: the file is not read again, and only its deletion is tried, for as long as something holds it.
                var second = await h.RunToCompletionAsync(h.Due);

                (second.WaitingFilesRead, second.WaitingFilesNotReadAgain, second.WaitingFilesNotDeleted, second.DeletionLines).ShouldBe((0, 1, 1, 1));
                h.WaitingFiles().ShouldBe([file]);

                isHeld = false;
                var third = await h.RunToCompletionAsync(h.Due);

                (third.WaitingFilesNotReadAgain, third.WaitingFilesDeleted, third.DayFoldersRemoved, h.Run.FilesLeftAfterActing).ShouldBe((1, 1, 1, 0));
            }

            // One line for the group that is stuck, however often the file was carried out.
            h.WaitingFiles().ShouldBeEmpty();
            h.ReleasedDeletions().ShouldBe([stuck]);

            held.Dispose();
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).FilesRemoved.ShouldBe(1);

            h.ReleasedDeletions().ShouldBeEmpty();
            h.WhereIs(stuck).ShouldBe("gone");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task WaitingFile_ThatIsDamaged_IsWrittenAsALostFileUnderANewTransaction_AndNoLineOfItIsActedOn()
    {
        await using var h = await CreateAsync();
        var (first, second) = (h.CreateFile(), h.CreateFile());
        var name = JournalWaitingFileName.ForRun(h.UtcNow, 7);

        // Content that a write cut short by a crash cannot explain, between two lines that are well formed.
        byte[] content = [.. RecordContent(JournalLine.Delete(first)), .. "garbage\n"u8, .. RecordContent(JournalLine.Delete(second))[^39..]];

        string file = h.WriteWaiting(name, content);
        h.NoteWaitingDays();
        h.Time.Advance(_day);

        var result = await h.RunToCompletionAsync(h.Due);

        (result.DamagedWaitingFiles, result.WaitingFilesRead, result.DeletionLines, result.FilesRemoved, result.LostFilesWritten).ShouldBe((1, 0, 0, 0, 1));

        // A line that parses is not thereby a line that was written: both files are where they were, and indeterminate.
        (h.WhereIs(first), h.WhereIs(second)).ShouldBe(("files", "files"));

        string lost = h.LostFiles().ShouldHaveSingleItem();

        JournalLostFileName.TryParse(lost, out var lostName).ShouldBeTrue();
        (lostName.Time, lostName.IsReported).ShouldBe((h.UtcNow, false));
        h.ReadLost(lost).ShouldBe([JournalLine.Delete(first), JournalLine.Delete(second)]);

        // The waiting file is deleted with the others, after the checks of the consume step.
        (result.WaitingFilesDeleted, result.DayFoldersRemoved).ShouldBe((1, 1));
        h.WaitingFiles().ShouldNotContain(file);
        h.Read().Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task WaitingFile_ThatCannotBeRead_IsLeftForTheNextRun()
    {
        await using var h = await CreateAsync();
        var (unread, read) = (h.CreateFile(), h.CreateFile());

        string unreadable = h.WriteWaiting(h.UtcNow, 7, unread);
        string readable = h.WriteWaiting(h.UtcNow, 8, read);

        h.NoteWaitingDays();
        h.Time.Advance(_day);

        h.Run.StepHook = (step, name) =>
        {
            if (step is RepoHousekeepingStep.WaitingFileOpening && unreadable.EndsWith(name!, StringComparison.Ordinal))
                throw new IOException("Something holds the file without sharing reads.");
        };

        var result = await h.RunToCompletionAsync(h.Due);

        // One file that cannot be read does not keep the run from the others, or from consuming.
        (result.UnreadableWaitingFiles, result.WaitingFilesRead, result.FilesRemoved, result.WaitingFilesDeleted, result.DayFoldersRemoved).ShouldBe((1, 1, 1, 1, 0));
        (h.WhereIs(unread), h.WhereIs(read)).ShouldBe(("files", "gone"));
        h.WaitingFiles().ShouldBe([unreadable]);

        h.Run.StepHook = null;
        var next = await h.RunToCompletionAsync(h.Due);

        (next.HasCut, next.WaitingFilesRead, next.FilesRemoved, h.WhereIs(unread)).ShouldBe((true, 1, 1, "gone"));
        h.WaitingFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task WaitingFile_ThatHasGoneWhenItIsOpened_IsNotAFile()
    {
        await using var h = await CreateAsync();
        string file = h.WriteWaiting(h.UtcNow, 7, h.CreateFile());

        h.NoteWaitingDays();
        h.Time.Advance(_day);

        // Listed, and gone before it is opened.
        h.At(RepoHousekeepingStep.WaitingFileOpening, () => File.Delete(h.GetWaitingFile(file).PathExport));

        var result = await h.RunToCompletionAsync(h.Due);

        (result.UnreadableWaitingFiles, result.WaitingFilesRead, result.FilesRemoved, result.DayFoldersRemoved).ShouldBe((0, 0, 0, 1));
        h.WaitingDays().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task DayFolder_DatedAfterTheCutOffDay_IsNeverOpened()
    {
        await using var h = await CreateAsync();
        var (old, recent) = (h.CreateFile(), h.CreateFile());

        h.WriteWaiting(h.UtcNow, 7, old);
        h.Time.Advance(3 * _day);

        string waiting = h.WriteWaiting(h.UtcNow, 8, recent);
        var recentDay = h.Today;

        h.NoteWaitingDays();
        h.Time.Advance(2 * _day);

        RepoRunStepsResult result;

        // The run would fail if it opened the folder: nothing in it can be listed.
        using (JournalTestSupport.DenyAccess(h.Directory.GetWaitingDayFolder(recentDay)))
            result = await h.RunToCompletionAsync(RepoRunCutOff.At(recentDay.AddDays(-1)));

        (result.WaitingFilesRead, result.FilesRemoved, result.DayFoldersNotOpened, result.OldestDayNotOpened).ShouldBe((1, 1, 1, recentDay));
        (h.WhereIs(old), h.WhereIs(recent)).ShouldBe(("gone", "files"));
        h.WaitingFiles().ShouldBe([waiting]);
        h.WaitingDays().ShouldBe([recentDay]);
    }

    [TestMethod]
    public async Task DayFolder_ThatARunLeftEmpty_OrHoldingOnlyFilesThatAreNotDue_MakesNoLaterRunCut_UntilAFileInItIsDue()
    {
        var h = await CreateAsync();

        try
        {
            var (first, second, third) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

            await h.CommittedAsync(adds: 0, first);
            await h.RunToCompletionAsync(RepoRunCutOff.None);

            h.Time.Advance(2 * Second);
            (await h.RunToCompletionAsync(h.Due)).WaitingFilesDeleted.ShouldBe(1);

            // The folder is dated today, so it is not removed. It holds nothing, and the journal knows that: no later run cuts for it, also
            // not one for which every deletion is due.
            h.WaitingDays().ShouldBe([h.Today]);
            (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
            (await h.RunToCompletionAsync(RepoRunCutOff.Everything)).HasCut.ShouldBeFalse();

            // A run that files into a folder which it opened knows the time of what it filed.
            await h.CommittedAsync(adds: 0, second);
            var secondTime = h.UtcNow;

            var filing = await h.RunToCompletionAsync(h.Due);

            (filing.HasCut, filing.WaitingFilesWritten, filing.WaitingFilesNotDue).ShouldBe((true, 1, 0));
            (await h.RunToCompletionAsync(RepoRunCutOff.At(secondTime))).HasCut.ShouldBeFalse();

            // One that files into a folder which it did not open, as a run with no cut-off does, knows nothing of what else is in it: the
            // next run with a cut-off on that day opens it, and finds what is not due.
            h.Time.Advance(Second);
            await h.CommittedAsync(adds: 0, third);
            var thirdTime = h.UtcNow;

            (await h.RunToCompletionAsync(RepoRunCutOff.None)).WaitingFilesWritten.ShouldBe(1);

            var opening = await h.RunToCompletionAsync(RepoRunCutOff.At(secondTime));

            (opening.HasCut, opening.WaitingFilesNotDue, opening.EarliestNotDueTime).ShouldBe((true, 2, secondTime));
            (await h.RunToCompletionAsync(RepoRunCutOff.At(secondTime))).HasCut.ShouldBeFalse();

            // The earliest of the times is what makes a run cut. The file that is not due yet stays, and is known by its time.
            var due = await h.RunToCompletionAsync(RepoRunCutOff.At(secondTime.AddSeconds(1)));

            (due.HasCut, due.WaitingFilesRead, due.WaitingFilesNotDue, h.WhereIs(second), h.WhereIs(third)).ShouldBe((true, 1, 1, "gone", "files"));
            (await h.RunToCompletionAsync(RepoRunCutOff.At(thirdTime))).HasCut.ShouldBeFalse();

            // What is known is memory of what is on disk, and goes with the session: the first run of the next one opens the folder again.
            h = await h.RestartAsync();

            var afterRestart = await h.RunToCompletionAsync(RepoRunCutOff.At(thirdTime));

            (afterRestart.HasCut, afterRestart.WaitingFilesNotDue).ShouldBe((true, 1));
            (await h.RunToCompletionAsync(RepoRunCutOff.At(thirdTime))).HasCut.ShouldBeFalse();

            // An instant later than now is taken as now, so the clock has to pass the second of the deletion before it is due.
            (await h.RunToCompletionAsync(RepoRunCutOff.At(thirdTime.AddSeconds(1)))).HasCut.ShouldBeFalse();

            h.Time.Advance(Second);
            (await h.RunToCompletionAsync(RepoRunCutOff.At(thirdTime.AddSeconds(1)))).FilesRemoved.ShouldBe(1);
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task WaitingFiles_InAFolderDatedAheadOfTheClock_AreMovedToTodaysFolderWithTheCurrentTime()
    {
        await using var h = await CreateAsync();
        var (first, second, other) = (h.CreateFile(), h.CreateFile(), h.CreateFile());
        var ahead = h.UtcNow.AddDays(400);

        // Filed while the clock was far ahead. One of the names that the files get today is taken.
        h.WriteWaiting(ahead, 3, first);
        h.WriteWaiting(ahead.AddMinutes(1), 3, second);

        string taken = h.WriteWaiting(h.UtcNow, 3, other);
        h.NoteWaitingDays();

        // The folder makes a run cut by itself, so that a clock that was once wrong cannot hold a file for ever.
        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.HasCut, result.WaitingFilesMovedFromAhead, result.DayFoldersRemoved, result.FilesRemoved).ShouldBe((true, 2, 1, 0));

        // The deletions are counted from now on, as if they had been recorded now. A name is never overwritten.
        h.WaitingFiles().ShouldBe([taken, WaitingName(h.UtcNow.AddSeconds(1), 3), WaitingName(h.UtcNow.AddSeconds(2), 3)]);
        h.WaitingDays().ShouldBe([h.Today]);
        h.WaitingDeletions().Order().ShouldBe(new[] { first, second, other }.Order());
        h.ReadWaiting(taken).ShouldBe([JournalLine.Delete(other)]);

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

        h.Time.Advance(5 * Second);
        var due = await h.RunToCompletionAsync(h.Due);

        (due.WaitingFilesRead, due.FilesRemoved).ShouldBe((3, 3));
        h.WaitingFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task WaitingFile_AndSegment_OfMoreLinesThanAreHeldAtOnce_AreReadAndWrittenInPieces()
    {
        // The smallest buffers: one line or so of a file at a time, and four lines held before they are written out.
        var options = new RepoHousekeepingOptions { RecordBufferSize = JournalRecordLineReader.MinBufferSize, CarriedLineBufferSize = 4 };

        await using var h = await CreateAsync(options);
        var waitingFiles = h.CreateFiles(20);
        Guid[] waitingLines = [.. waitingFiles, .. Enumerable.Range(0, 130).Select(_ => NewFileId())];

        string waiting = h.WriteWaiting(h.UtcNow, 7, waitingLines);
        h.NoteWaitingDays();

        // A transaction whose deletions are released, one whose deletions are not, and two lost ones whose lines lie between each other's.
        var released = h.CreateFiles(30);
        var filed = h.CreateFiles(30);

        var lostA = await h.OpenAsync(adds: 0);
        var lostB = await h.OpenAsync(adds: 0);
        var addedA = new List<Guid>();
        var addedB = new List<Guid>();

        for (int i = 0; i < 12; i++)
        {
            addedA.Add(await h.AddAsync(lostA.Transaction));
            addedB.Add(await h.AddAsync(lostB.Transaction));
        }

        foreach (var tx in new[] { lostA, lostB })
        {
            (await h.Journal.StageAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            h.Journal.TryBeginAttempt(tx.Transaction).ShouldBe(JournalAttemptResult.Started);
            (await h.Journal.RollbackAsync(tx.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        }

        var lostTime = h.UtcNow;

        await h.CommittedAsync(adds: 0, released);
        h.Time.Advance(_day);

        await h.CommittedAsync(adds: 0, filed);
        var filedTime = h.UtcNow;

        var result = await h.RunToCompletionAsync(RepoRunCutOff.At(filedTime.AddHours(-1)));

        // The waiting file, line for line.
        (result.WaitingFilesRead, result.WaitingFilesDeleted).ShouldBe((1, 1));
        waitingFiles.ShouldAllBe(f => h.WhereIs(f) == "gone");
        h.WaitingFiles().ShouldNotContain(waiting);

        // The deletions that were released, which were written out to a temporary file on the way and read back from it.
        (result.DeletionLines, result.FilesRemoved, result.FilesAlreadyGone, result.DeletionsFiled).ShouldBe((210, 50, 130, 30));
        released.ShouldAllBe(f => h.WhereIs(f) == "gone");

        // The deletions that were filed, and the two lost files, each with its own lines in their order.
        filed.ShouldAllBe(f => h.WhereIs(f) == "files");
        h.ReadWaiting(WaitingName(filedTime, 1)).ShouldBe([.. filed.Select(JournalLine.Delete)]);

        h.ReadLost(LostName(lostA.Id, lostTime)).ShouldBe([.. addedA.Select(JournalLine.Add)]);
        h.ReadLost(LostName(lostB.Id, lostTime)).ShouldBe([.. addedB.Select(JournalLine.Add)]);

        // Nothing that the run wrote on the way is left.
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
        h.Read().Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task OutcomeOfAResolution_NamedForItsTransaction_IsCarriedOutLikeAnyWaitingFile()
    {
        await using var h = await CreateAsync();
        var (deleted, kept) = (h.CreateFile(), h.CreateFile());
        var name = JournalWaitingFileName.ForTransaction(h.UtcNow, new JournalTransactionId(0x4f9c2a7d31b8e605));

        string file = h.WriteWaiting(name, RecordContent(JournalLine.Delete(deleted), JournalLine.Keep(kept)));

        file.ShouldEndWith(".4f9c2a7d31b8e605.del");
        h.NoteWaitingDays();
        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(h.Due);

        // Without a policy a kept file means nothing to a run.
        (result.WaitingFilesRead, result.DeletionLines, result.FilesRemoved, result.WaitingFilesDeleted).ShouldBe((1, 1, 1, 1));
        (h.WhereIs(deleted), h.WhereIs(kept)).ShouldBe(("gone", "files"));

        // Today's folder stays: only a folder that is dated before today is removed.
        h.WaitingFiles().ShouldBeEmpty();
        h.WaitingDays().ShouldBe([h.Today]);
    }

    [TestMethod]
    public async Task NamesThatTheRepositoryDidNotWrite_AreNotActedOn_AndKeepTheirFolder()
    {
        await using var h = await CreateAsync();
        var (deleted, foreign) = (h.CreateFile(), h.CreateFile());
        var day = h.Today;

        h.WriteWaiting(h.UtcNow, 7, deleted);

        // A name that is no waiting file's, and a waiting file in a folder of another date than its own.
        var folder = h.Directory.GetWaitingDayFolder(day);
        string misplaced = h.WriteWaiting(JournalWaitingFileName.ForRun(h.UtcNow.AddDays(-5), 7), RecordContent(JournalLine.Delete(foreign)), day);

        File.WriteAllText(folder.CombineFile("notes.txt", PathOptions.None).PathExport, "not the repository's");
        h.NoteWaitingDays();
        h.Time.Advance(2 * _day);

        var result = await h.RunToCompletionAsync(h.Due);

        (result.WaitingFilesRead, result.FilesRemoved, result.WaitingFilesDeleted, result.DayFoldersRemoved).ShouldBe((1, 1, 1, 0));
        result.ForeignWaitingEntries.ShouldBe(2);
        (h.WhereIs(deleted), h.WhereIs(foreign)).ShouldBe(("gone", "files"));
        h.WaitingFiles().ShouldBe([misplaced, $"{day:yyyyMMdd}/notes.txt"]);
        h.WaitingDays().ShouldBe([day]);

        // The folder stays, since the run removes nothing that it did not write, and it holds no work: the journal does not hold it, and no
        // later run cuts on account of it, whatever its cut-off.
        h.HeldWaitingDays().ShouldBeEmpty();

        foreach (var cutOff in new[] { h.Due, RepoRunCutOff.Everything, RepoRunCutOff.None, h.Due })
            (await h.RunToCompletionAsync(cutOff)).HasCut.ShouldBeFalse();

        h.WaitingFiles().ShouldBe([misplaced, $"{day:yyyyMMdd}/notes.txt"]);
    }

    [TestMethod]
    public async Task EntryThatTheRepositoryDidNotWrite_BesideAWaitingFileThatIsNotDue_LeavesTheFolderKnownByTheTimeOfThatFile()
    {
        var h = await CreateAsync();

        try
        {
            var deleted = h.CreateFile();
            var day = h.Today;

            await h.CommittedAsync(adds: 0, deleted);
            var commitTime = h.UtcNow;

            await h.RunToCompletionAsync(RepoRunCutOff.None);
            File.WriteAllText(h.Directory.GetWaitingDayFolder(day).CombineFile("Thumbs.db", PathOptions.None).PathExport, "not the repository's");

            // The first run with a cut-off on that day opens the folder, and finds the waiting file not due and the stranger.
            var opening = await h.RunToCompletionAsync(RepoRunCutOff.At(commitTime));

            (opening.HasCut, opening.WaitingFilesNotDue, opening.ForeignWaitingEntries).ShouldBe((true, 1, 1));

            // What is known of the folder is the time of the waiting file. The stranger does not make it a folder of which nothing is known.
            (await h.RunToCompletionAsync(RepoRunCutOff.At(commitTime))).HasCut.ShouldBeFalse();
            (await h.RunToCompletionAsync(RepoRunCutOff.At(commitTime))).HasCut.ShouldBeFalse();

            h.Time.Advance(2 * _day);
            var due = await h.RunToCompletionAsync(h.Due);

            // The waiting file is carried out. The folder is dated before today and cannot be removed, and is not tried.
            (due.HasCut, due.WaitingFilesRead, due.WaitingFilesDeleted, due.FilesRemoved, due.DayFoldersRemoved).ShouldBe((true, 1, 1, 1, 0));
            h.WaitingFiles().ShouldBe([$"{day:yyyyMMdd}/Thumbs.db"]);

            (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
            (await h.RunToCompletionAsync(RepoRunCutOff.Everything)).HasCut.ShouldBeFalse();

            // A session start knows the folders by their names only, so the first run of the next session opens the folder once more, and
            // no run after it.
            h = await h.RestartAsync();

            (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeTrue();
            (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
            h.WaitingFiles().ShouldBe([$"{day:yyyyMMdd}/Thumbs.db"]);
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EntryThatTheRepositoryDidNotWrite_InAFolderDatedAheadOfTheClock_KeepsTheFolder_AndMakesNoLaterRunCut(bool holdsAWaitingFile)
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var ahead = h.UtcNow.AddDays(30);
        var folder = h.Directory.GetWaitingDayFolder(ahead);

        folder.Create();
        File.WriteAllText(folder.CombineFile(".DS_Store", PathOptions.None).PathExport, "not the repository's");

        if (holdsAWaitingFile)
            h.WriteWaiting(ahead, 3, deleted);

        h.NoteWaitingDays();

        // The folder is dated ahead of the clock, and nothing more is known of it: the first run cuts for it.
        var first = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (first.HasCut, first.WaitingFilesMovedFromAhead, first.ForeignWaitingEntries, first.DayFoldersRemoved).ShouldBe((true, holdsAWaitingFile ? 1 : 0, 1, 0));

        // The stranger stays where it is, and its folder with it. A folder that holds nothing else holds no work.
        h.WaitingDays().ShouldBe(holdsAWaitingFile ? [h.Today, ahead.Date] : [ahead.Date]);
        h.HeldWaitingDays().ShouldBe(holdsAWaitingFile ? [h.Today] : []);
        File.Exists(folder.CombineFile(".DS_Store", PathOptions.None).PathExport).ShouldBeTrue();

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

        // Today's folder was not opened by the run that moved the file into it, so the first run with a cut-off on today opens it once.
        var opening = await h.RunToCompletionAsync(h.Due);

        (opening.HasCut, opening.WaitingFilesNotDue).ShouldBe((holdsAWaitingFile, holdsAWaitingFile ? 1 : 0));

        foreach (var cutOff in new[] { RepoRunCutOff.None, h.Due, RepoRunCutOff.None, h.Due })
            (await h.RunToCompletionAsync(cutOff)).HasCut.ShouldBeFalse();

        // The waiting file that was moved out of it is carried out when it is due, like any other.
        h.Time.Advance(2 * Second);
        var due = await h.RunToCompletionAsync(h.Due);

        (due.HasCut, due.FilesRemoved, h.WhereIs(deleted)).ShouldBe((holdsAWaitingFile, holdsAWaitingFile ? 1 : 0, holdsAWaitingFile ? "gone" : "files"));
        (await h.RunToCompletionAsync(RepoRunCutOff.Everything)).HasCut.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WaitingFiles_MovedOutOfFoldersDatedAhead_IntoATodaysFolderThatTheMoveCreates_AreKnownToTheJournalByTodaysFolder(bool everythingIsDue)
    {
        await using var h = await CreateAsync();
        var (first, second) = (h.CreateFile(), h.CreateFile());
        var (near, far) = (h.UtcNow.AddDays(30), h.UtcNow.AddDays(40));

        // Two folders dated ahead of the clock, and no folder for today: the first move creates it.
        h.WriteWaiting(near, 3, first);
        h.WriteWaiting(far, 3, second);
        h.NoteWaitingDays();

        h.WaitingDays().ShouldBe([near.Date, far.Date]);

        var result = await h.RunToCompletionAsync(everythingIsDue ? RepoRunCutOff.Everything : RepoRunCutOff.None);

        // Both folders are emptied and removed in the one run, and the folder that is left on disk is today's.
        (result.HasCut, result.WaitingFilesMovedFromAhead, result.DayFoldersRemoved).ShouldBe((true, 2, 2));
        h.WaitingDays().ShouldBe([h.Today]);

        if (everythingIsDue)
        {
            // Every waiting file is due, with no comparison of times: the run opens today's folder and carries out what it moved there.
            (result.WaitingFilesRead, result.WaitingFilesDeleted, result.FilesRemoved).ShouldBe((2, 2, 2));
            (h.WhereIs(first), h.WhereIs(second)).ShouldBe(("gone", "gone"));

            h.HeldWaitingDays().ShouldBeEmpty();
            (await h.RunToCompletionAsync(RepoRunCutOff.Everything)).HasCut.ShouldBeFalse();
        }
        else
        {
            // The journal holds today's folder, where the files are, and neither of the folders that were removed.
            h.HeldWaitingDays().ShouldBe([h.Today]);
            (h.WhereIs(first), h.WhereIs(second)).ShouldBe(("files", "files"));

            // So no run cuts for a folder that is gone, and the run for which the files are due finds them.
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();
            (await h.RunToCompletionAsync(h.Due)).WaitingFilesNotDue.ShouldBe(2);

            h.Time.Advance(2 * Second);
            var due = await h.RunToCompletionAsync(h.Due);

            (due.HasCut, due.WaitingFilesRead, due.FilesRemoved).ShouldBe((true, 2, 2));
            (await h.RunToCompletionAsync(RepoRunCutOff.Everything)).HasCut.ShouldBeFalse();
        }
    }

    [TestMethod]
    public async Task WaitingFile_MovedOutOfAFolderDatedAhead_UnderRemovalOfEverything_IsCarriedOutByALaterRunAsWell()
    {
        await using var h = await CreateAsync();
        var (stuck, removed) = (h.CreateFile(), h.CreateFile());

        h.WriteWaiting(h.UtcNow.AddDays(30), 3, stuck, removed);
        h.NoteWaitingDays();

        // The file of the group that cannot be moved keeps a line; the waiting file itself is carried out and deleted in the run that moved it.
        using (h.HoldGroup(stuck))
        {
            var first = await h.RunToCompletionAsync(RepoRunCutOff.Everything);

            (first.WaitingFilesMovedFromAhead, first.WaitingFilesRead, first.FilesRemoved, first.StuckGroups).ShouldBe((1, 1, 1, 1));
            h.ReleasedDeletions().ShouldBe([stuck]);
        }

        var second = await h.RunToCompletionAsync(RepoRunCutOff.Everything);

        (second.HasCut, second.FilesRemoved, h.WhereIs(stuck)).ShouldBe((true, 1, "gone"));
        (await h.RunToCompletionAsync(RepoRunCutOff.Everything)).HasCut.ShouldBeFalse();
    }

    [TestMethod]
    public void WaitingFileName_IsFormattedAndParsedStrictly()
    {
        var time = new DateTime(2026, 11, 11, 2, 0, 4, 987, DateTimeKind.Utc);
        var transaction = new JournalTransactionId(0x4f9c2a7d31b8e605);

        var filed = JournalWaitingFileName.ForRun(time, 41);
        var resolved = JournalWaitingFileName.ForTransaction(time, transaction);

        // A name holds its time to the second.
        filed.ToString().ShouldBe("20261111T020004Z.0000000041.del");
        resolved.ToString().ShouldBe("20261111T020004Z.4f9c2a7d31b8e605.del");
        (filed.Time, filed.Number, filed.Transaction.IsDefault).ShouldBe((new DateTime(2026, 11, 11, 2, 0, 4, DateTimeKind.Utc), 41, true));
        (resolved.Number, resolved.Transaction).ShouldBe((0, transaction));

        JournalWaitingFileName.TryParse(filed.ToString(), out var parsedFiled).ShouldBeTrue();
        JournalWaitingFileName.TryParse(resolved.ToString(), out var parsedResolved).ShouldBeTrue();
        (parsedFiled, parsedResolved).ShouldBe((filed, resolved));

        filed.WithTime(time.AddSeconds(1)).ToString().ShouldBe("20261111T020005Z.0000000041.del");

        string[] notNames =
        [
            string.Empty,
            "20261111T020004Z.0000000041",
            "20261111T020004Z.0000000041.DEL",
            "20261111T020004Z.0000000041.lost",
            "20261111T020004Z.0000000000.del",
            "20261111T020004Z.000000041.del",
            "20261111T020004Z.00000000041.del",
            "20261111T020004Z.+000000041.del",
            "20261111T020004Z.4F9C2A7D31B8E605.del",
            "20261111T020004Z.0000000000000000.del",
            "20261111T020004Z-0000000041.del",
            "20261111T020004.0000000041.del",
            "20261311T020004Z.0000000041.del",
            "20261111T020004Z.0000000041.del ",
        ];

        foreach (string notName in notNames)
            JournalWaitingFileName.TryParse(notName, out _).ShouldBeFalse(notName);

        Should.Throw<InvalidOperationException>(() => default(JournalWaitingFileName).ToString());
        Should.Throw<ArgumentOutOfRangeException>(() => JournalWaitingFileName.ForRun(time, 0));
        Should.Throw<ArgumentException>(() => JournalWaitingFileName.ForTransaction(time, default));
    }
}
