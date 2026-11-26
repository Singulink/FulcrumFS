using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// A run by an instance that has lost the repository lock without knowing it, with the new owner's session start falling inside its window:
// the rows of the table "what remains" of the plan's 5.5 that are about a run. X is the instance that lost the lock and Y the one that took
// it.
//
// THE MODEL, and why there is one. Every test here needs the two owners to overlap, which the real lock cannot produce: it is exclusive, so Y
// can open the lock file only once X's handle on it is dead. So the lock, and only the lock, is modelled. Both are real owners. X is on the
// repository's directory. Y is on a second directory that has a lock file and a session file of its own, and whose journal, files, working
// directory, retained directory and touched directory are links to X's: one repository, reached by two paths that do not share the two files
// that keep two owners apart. What the lock does is then said by the test, as the plan argues about it: from the moment Y has written its
// session ID, every ownership check of X fails, as it does when X's lock handle has died and the session file holds another ID.
//
// Everything that the real lock can express is on it: one owner whose session ends, and two owners in sequence, are in
// RepoHousekeepingInterruptionTests and RepoHousekeepingCrashTests.
[PrefixTestClass]
public sealed class RepoHousekeepingOverlapTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.CutOffWorkedOut), nameof(RepoRunStepsOutcome.OwnershipLost), "the check before the cut fails")]
    [DataRow(nameof(RepoHousekeepingStep.JournalListed), nameof(RepoRunStepsOutcome.Failed), "the create collides with the new owner's segment")]
    [DataRow(nameof(RepoHousekeepingStep.SegmentCreated), nameof(RepoRunStepsOutcome.OwnershipLost), "the flush that follows the cut is not confirmed")]
    [DataRow(nameof(RepoHousekeepingStep.Cut), nameof(RepoRunStepsOutcome.OwnershipLost), "the flush that follows the cut is not confirmed")]
    [DataRow(nameof(RepoHousekeepingStep.ClosedSegmentFlushed), nameof(RepoRunStepsOutcome.Failed), "its input is gone when it is read")]
    [DataRow(nameof(RepoHousekeepingStep.StatesRead), nameof(RepoRunStepsOutcome.Failed), "its input is gone when it is read again")]
    [DataRow(nameof(RepoHousekeepingStep.InputRead), nameof(RepoRunStepsOutcome.OwnershipLost), "the check before the deletions fails")]
    [DataRow(nameof(RepoHousekeepingStep.DeletionsCarriedOut), nameof(RepoRunStepsOutcome.OwnershipLost), "the check before the consume step fails")]
    [DataRow(nameof(RepoHousekeepingStep.CarryWritten), nameof(RepoRunStepsOutcome.OwnershipLost), "the first check of the consume step fails")]
    [DataRow(nameof(RepoHousekeepingStep.LostFileMoving), nameof(RepoRunStepsOutcome.Failed), "the new owner removed the temporary file of its lost file")]
    [DataRow(nameof(RepoHousekeepingStep.WaitingFileMoving), nameof(RepoRunStepsOutcome.Failed), "the new owner removed the temporary file of its waiting file")]
    [DataRow(nameof(RepoHousekeepingStep.FilesMovedIntoPlace), nameof(RepoRunStepsOutcome.OwnershipLost), "the first check of the consume step fails")]
    [DataRow(nameof(RepoHousekeepingStep.OwnershipConfirmedBeforeCarry), nameof(RepoRunStepsOutcome.Failed), "the new owner removed the temporary file of its carry")]
    [DataRow(nameof(RepoHousekeepingStep.CarryMoved), nameof(RepoRunStepsOutcome.OwnershipLost), "the second check of the consume step fails")]
    [DataRow(nameof(RepoHousekeepingStep.OwnershipConfirmedAfterCarry), nameof(RepoRunStepsOutcome.Completed), "it was the owner after its carry was in place")]
    [DataRow(nameof(RepoHousekeepingStep.InputDeleted), nameof(RepoRunStepsOutcome.Completed), "it was the owner after its carry was in place")]
    [DataRow(nameof(RepoHousekeepingStep.WaitingFileDeleting), nameof(RepoRunStepsOutcome.Completed), "it was the owner after its carry was in place")]
    [DataRow(nameof(RepoHousekeepingStep.LostFileDeleting), nameof(RepoRunStepsOutcome.Completed), "it was the owner after its carry was in place")]
    [DataRow(nameof(RepoHousekeepingStep.Consumed), nameof(RepoRunStepsOutcome.Completed), "it was the owner after its carry was in place")]
    public async Task StaleRun_WithTheNewOwnersSessionStartAtAnyPoint_LosesNoDeletion_AndRemovesNothingThatWasNotDeleted(
        string startsAt, string expected, string because)
    {
        await using var o = await Overlap.CreateAsync();
        var w = await Workload.CreateAsync(o);
        var x = o.X;

        // Y takes the lock at this point of X's run, and makes its whole session start there.
        x.At(Enum.Parse<RepoHousekeepingStep>(startsAt), o.TakeAsY);

        var result = await x.RunAsync(w.CutOff);

        result.Outcome.ShouldBe(Enum.Parse<RepoRunStepsOutcome>(expected), because + ": " + result.Error);

        // Whatever X did, the first check that it makes from here on tells it.
        x.Owner.ConfirmOwnership().ShouldBeFalse();
        await x.Owner.DisposeAsync();

        await w.AssertNothingIsLostAsync(o);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StaleRun_WithTheNewOwnersSessionStartBetweenTwoGroupsOfItsDeletions_GoesOnForNoLongerThanAConfirmationStands(bool aSecondPasses)
    {
        await using var o = await Overlap.CreateAsync();
        var w = await Workload.CreateAsync(o);
        var x = o.X;
        int moved = 0;

        // Y takes the lock while X is between two groups: the first group that X moved is in the retained directory and not destroyed yet.
        x.Run.Deletions.MovedHook = _ =>
        {
            if (++moved is 1)
            {
                o.TakeAsY();

                if (aSecondPasses)
                    x.Time.Advance(Second);
            }
        };

        var result = await x.RunAsync(w.CutOff);

        // X confirms ownership again before a group once its last confirmation is a second old. Until then it goes on, which is the second
        // that the plan's 5.5 allows a run: every group that it removes in it is one of a deletion that Y reads as well. Either way it is
        // stopped by a check before it consumes anything.
        (result.Outcome, result.FilesRemoved, result.CarryNumber).ShouldBe((RepoRunStepsOutcome.OwnershipLost, aSecondPasses ? 1 : 3, null));

        x.Owner.ConfirmOwnership().ShouldBeFalse();
        await x.Owner.DisposeAsync();

        await w.AssertNothingIsLostAsync(o);
    }

    [TestMethod]
    public async Task StaleRun_WhoseFirstCheckOfTheConsumeStepFails_HasConsumedNothing_AndTheNewOwnerDoesTheSameWorkAgain()
    {
        await using var o = await Overlap.CreateAsync();
        var w = await Workload.CreateAsync(o);
        var x = o.X;

        x.At(RepoHousekeepingStep.FilesMovedIntoPlace, o.TakeAsY);

        var result = await x.RunAsync(w.CutOff);

        (result.Outcome, result.CarryNumber, result.WaitingFilesDeleted, result.LostFilesDeleted).ShouldBe((RepoRunStepsOutcome.OwnershipLost, null, 0, 0));

        // X moved no carry into place: the only carry is Y's, numbered at the highest of what Y listed, which is X's segment.
        var carries = x.JournalFiles().Where(n => n.EndsWith(".carry", StringComparison.Ordinal)).ToList();
        carries.ShouldBe(["0000000003.carry"]);

        // The waiting file that X carried out and the lost file of the late commit that it read are still there, for Y.
        x.WaitingFiles().ShouldContain(w.Waiting);
        x.LostFiles().ShouldContain(w.LateLostFile);

        await x.Owner.DisposeAsync();

        // Y does the same work again: it reads the same transactions from its own carry, finds X's lost file written already, and finds the
        // groups that X removed gone.
        var first = await o.Y.RunToCompletionAsync(w.CutOff);

        (first.Committed, first.LostFilesAlreadyWritten, first.LostFilesWritten, first.WaitingFilesRead, first.LostFilesReadAsCommitted).ShouldBe((2, 1, 0, 1, 1));
        (first.FilesAlreadyGone, first.FilesRemoved, first.StuckGroups).ShouldBe((3, 0, 2));

        await w.AssertNothingIsLostAsync(o);
    }

    [TestMethod]
    public async Task StaleRun_ThatHadAlreadyCut_WhoseSecondCheckFails_DeletesNoWaitingFileAndNoLostFile_AndItsCarryIsInTheNewOwnersInput()
    {
        await using var o = await Overlap.CreateAsync();
        var w = await Workload.CreateAsync(o);
        var x = o.X;

        // Y's session start falls between the move of X's carry and the check that follows it.
        x.At(RepoHousekeepingStep.CarryMoved, o.TakeAsY);

        var result = await x.RunAsync(w.CutOff);

        (result.Outcome, result.CarryNumber, result.WaitingFilesDeleted, result.LostFilesDeleted).ShouldBe((RepoRunStepsOutcome.OwnershipLost, 2, 0, 0));

        // X's carry was in place when Y listed, so it was the carry that counted for Y: Y's own carry holds the P lines that X wrote for what
        // the waiting file and the deletions of its input left unfinished, and is numbered above X's.
        var yCarry = x.CarryLines();

        x.JournalFiles().ShouldContain("0000000003.carry");
        yCarry.ShouldContain(JournalSegmentLine.ReleasedDeletion(w.Stuck));
        yCarry.ShouldContain(JournalSegmentLine.ReleasedDeletion(w.StuckWaited));

        // X deleted nothing after the check that failed: the files that no number covers are there for Y.
        x.WaitingFiles().ShouldContain(w.Waiting);
        x.LostFiles().ShouldContain(w.LateLostFile);

        await x.Owner.DisposeAsync();

        // Y carries the waiting file out once more and reads the lost file as committed once more, which is harmless.
        var first = await o.Y.RunToCompletionAsync(w.CutOff);

        (first.WaitingFilesRead, first.WaitingFilesDeleted, first.LostFilesReadAsCommitted, first.LostFilesDeleted).ShouldBe((1, 1, 1, 1));
        (first.FilesRemoved, first.DuplicateLines).ShouldBe((0, 1));

        await w.AssertNothingIsLostAsync(o);
    }

    [TestMethod]
    public async Task StaleRun_WhoseCarryIsMovedAfterTheNewOwnerListed_HasItsCarryDiscardedByItsNumber()
    {
        await using var o = await Overlap.CreateAsync();
        var w = await Workload.CreateAsync(o);
        var x = o.X;
        Task? take = null;

        // Y has written its ID, listed and read, and has not moved its own carry into place yet, when X, which passed its check just before
        // Y's ID was written, moves its carry.
        var listed = new RepoOwnerTestHarness.Gate();

        o.Y.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.SessionInputRead)
                listed.Enter();
        };

        x.At(RepoHousekeepingStep.OwnershipConfirmedBeforeCarry, () =>
        {
            take = Task.Run(o.TakeAsY);
            listed.WaitUntilReached();
        });

        var result = await x.RunAsync(w.CutOff);

        // The move was made: nothing but the check stops it. The check that follows it fails, and X deletes nothing.
        (result.Outcome, result.CarryNumber, result.WaitingFilesDeleted, result.LostFilesDeleted).ShouldBe((RepoRunStepsOutcome.OwnershipLost, 2, 0, 0));
        x.JournalFiles().ShouldContain("0000000002.carry");

        await x.Owner.DisposeAsync();

        listed.Open();
        await take!.WaitAsync(RepoOwnerTestHarness.Timeout);

        // Y's carry takes the highest number of what Y listed, which is X's active segment: X's carry is numbered below it, and is left over.
        var listing = JournalListing.Read(x.Directory.Directory);

        (listing.CarryNumber, listing.Leftovers.Contains(JournalFileName.Carry(2))).ShouldBe((3, true));

        // Y read the input that X's carry was written from, so it holds the same transactions, and does the same work again.
        var first = await o.Y.RunToCompletionAsync(w.CutOff);

        (first.Committed, first.WaitingFilesRead, first.LostFilesReadAsCommitted, first.StuckGroups).ShouldBe((2, 1, 1, 2));
        x.JournalFiles().ShouldNotContain("0000000002.carry");

        await w.AssertNothingIsLostAsync(o);
    }

    [TestMethod]
    public async Task StaleRun_ThatDeletesItsInputWhileTheNewOwnerIsStarting_DeletesOnlyWhatIsLeftOverForTheNewOwner()
    {
        await using var o = await Overlap.CreateAsync();
        var w = await Workload.CreateAsync(o);
        var x = o.X;
        Task? take = null;
        int starts = 0;

        // Y has written its ID and listed, and has read nothing yet, while X, which was the owner after its carry was in place, goes on to
        // delete its input, the waiting file that it carried out and the lost file of the late commit.
        var listed = new RepoOwnerTestHarness.Gate();

        o.Y.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.SessionInputListed && Interlocked.Increment(ref starts) is 1)
                listed.Enter();
        };

        x.At(RepoHousekeepingStep.OwnershipConfirmedAfterCarry, () =>
        {
            take = Task.Run(o.TakeAsY);
            listed.WaitUntilReached();
        });

        var result = await x.RunAsync(w.CutOff);

        (result.Outcome, result.InputFilesLeft, result.WaitingFilesDeleted, result.LostFilesDeleted).ShouldBe((RepoRunStepsOutcome.Completed, 0, 1, 1));
        await x.Owner.DisposeAsync();

        // X passed the check that began after its carry was in place, so Y's listing, which came after Y's ID was written, held that carry:
        // what X deleted was left over for Y by its number, and Y's reading met nothing gone. Its take is made once.
        listed.Open();
        await take!.WaitAsync(RepoOwnerTestHarness.Timeout);

        starts.ShouldBe(1);
        x.JournalFiles().ShouldBe(["0000000003.carry", "0000000004.log"]);

        await w.AssertNothingIsLostAsync(o);
    }

    [TestMethod]
    public async Task StaleRun_ThatRemovesTheTemporaryFileOfTheNewOwnersCarry_MakesTheNewOwnersTakeFail_WhichIsMadeAgain()
    {
        await using var o = await Overlap.CreateAsync();
        var w = await Workload.CreateAsync(o);
        var x = o.X;
        Task? take = null;
        bool isArmed = false;
        int starts = 0;

        // Y has read its input and written its carry to a temporary file, and has moved nothing yet.
        var read = new RepoOwnerTestHarness.Gate();

        o.Y.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.SessionInputRead && Interlocked.Increment(ref starts) is 1)
                read.Enter();
        };

        // X's check before its cut has probed its lock handle and reads the session ID next. Y's write of its ID lands just after that read:
        // the check passes, and X lists a journal directory that holds the temporary file of Y's carry.
        var modelled = x.Owner.StepHook;

        x.Owner.StepHook = step =>
        {
            modelled?.Invoke(step);

            if (step is RepoOwnerStep.SessionIdChecking && isArmed)
            {
                isArmed = false;
                take = Task.Run(o.TakeAsY);
                read.WaitUntilReached();
            }
        };

        x.At(RepoHousekeepingStep.CutOffWorkedOut, () => isArmed = true);

        var result = await x.RunAsync(w.CutOff);

        // X removed the temporary files that it found, as a run does, made its cut, and found out at the flush that follows the cut.
        (result.Outcome, result.TemporaryFilesRemoved, result.HasCut, result.CarryNumber).ShouldBe((RepoRunStepsOutcome.OwnershipLost, 1, true, null));
        await x.Owner.DisposeAsync();

        // Y's move finds its temporary file gone. Nothing was replaced and nothing consumed: the take fails, and is made again from a new
        // listing, which holds the segment that X created.
        read.Open();
        await take!.WaitAsync(RepoOwnerTestHarness.Timeout);

        starts.ShouldBe(2);
        x.JournalFiles().ShouldBe(["0000000003.carry", "0000000004.log"]);

        await w.AssertNothingIsLostAsync(o);
    }

    // Two real owners on one repository whose lock files and session files are apart (see the remarks of the class).
    private sealed class Overlap : IAsyncDisposable
    {
        private readonly RepoOwner _y;
        private volatile bool _hasYWrittenItsId;

        private Overlap(RepoHousekeepingTestHarness x, RepoOwner y)
        {
            X = x;
            _y = y;
            Y = RepoHousekeepingTestHarness.Over(x.Owners, y);

            // From the moment Y has written its session ID, every ownership check of X fails.
            y.StepHook = step =>
            {
                if (step is RepoOwnerStep.SessionIdWritten)
                    _hasYWrittenItsId = true;
            };

            x.Owner.StepHook = step =>
            {
                if (step is RepoOwnerStep.Probing && _hasYWrittenItsId)
                    throw new IOException("The lock handle has died.");
            };
        }

        public RepoHousekeepingTestHarness X { get; }

        public RepoHousekeepingTestHarness Y { get; }

        public static async Task<Overlap> CreateAsync()
        {
            var x = await RepoHousekeepingTestHarness.CreateAsync();
            var layout = x.Layout;
            var other = x.Owners.Root.CombineDirectory("other", PathOptions.None);

            other.Create();
            File.Copy(layout.InfoFilePath.PathExport, other.CombineFile(layout.InfoFilePath.Name, PathOptions.None).PathExport);

            foreach (var directory in new[] { layout.Journal.Directory, layout.FilesDirectory, layout.TempDirectory, layout.RetainedDirectory, layout.Touched.Directory })
                DirectorySwap.Link(other.CombineDirectory(directory.Name, PathOptions.None), directory);

            return new Overlap(x, x.Owners.NewOwner(baseDirectory: other));
        }

        // Y takes the lock, which starts its session: it writes its ID, reads the journal, puts its carry in place and rolls back what was
        // not staged.
        public void TakeAsY() => _y.OpenAsync(create: false).WaitAsync(RepoOwnerTestHarness.Timeout).GetAwaiter().GetResult();

        // Makes the move of a group fail for both owners, as a reader that holds a file of the group open does.
        public IDisposable HoldGroup(Guid fileGuid)
        {
            var (x, y) = (X.HoldGroup(fileGuid), Y.HoldGroup(fileGuid));

            return new Release(() =>
            {
                y.Dispose();
                x.Dispose();
            });
        }

        public async ValueTask DisposeAsync()
        {
            await X.Owner.DisposeAsync();
            await _y.DisposeAsync();
        }

        private sealed class Release(Action action) : IDisposable
        {
            public void Dispose() => action();
        }
    }

    // What X's run has to consume, of every kind that the consume step treats in its own way: a committed deletion that is released and one
    // whose group is stuck, a waiting file that is due, with a deletion whose group is stuck, a late commit with its lost file, a lost
    // transaction, and a transaction that is open in X's memory.
    private sealed class Workload
    {
        private IDisposable _held = null!;
        private Tx _late = null!;
        private Tx _lost = null!;
        private Tx _open = null!;
        private DateTime _lostTime;

        public Guid Released { get; private set; }

        public Guid Stuck { get; private set; }

        public Guid Waited { get; private set; }

        public Guid StuckWaited { get; private set; }

        public Guid LateDeleted { get; private set; }

        public Guid Filed { get; private set; }

        // The cut-off of X's run and of every run of Y: the time of the deletion that is not released, which is therefore never due,
        // whatever the clock does afterwards.
        public RepoRunCutOff CutOff { get; private set; }

        public string Waiting { get; private set; } = null!;

        public string LateLostFile { get; private set; } = null!;

        public static async Task<Workload> CreateAsync(Overlap o)
        {
            var x = o.X;
            var w = new Workload
            {
                Released = x.CreateFile(),
                Stuck = x.CreateFile(),
                Waited = x.CreateFile(),
                StuckWaited = x.CreateFile(),
                LateDeleted = x.CreateFile(),
                Filed = x.CreateFile(),
            };

            // A first run writes the lost file of a transaction whose commit then arrives late.
            w._late = await x.LostAsync(adds: 1, w.LateDeleted);
            x.Time.Advance(2 * Second);

            (await x.RunToCompletionAsync(x.Due)).LostFilesWritten.ShouldBe(1);
            w.LateLostFile = x.LostFiles().ShouldHaveSingleItem();

            w.Waiting = x.WriteWaiting(x.UtcNow, 7, w.Waited, w.StuckWaited);
            x.NoteWaitingDays();

            await x.CommitLateAsync(w._late);
            await x.CommittedAsync(adds: 0, w.Released, w.Stuck);

            w._lost = await x.LostAsync(adds: 1);
            w._lostTime = x.UtcNow;
            w._open = await x.OpenAsync(adds: 1);

            x.Time.Advance(_day);
            w._held = new Holds(o.HoldGroup(w.Stuck), o.HoldGroup(w.StuckWaited));

            // A committed deletion that the cut-off does not release, which the run files as waiting.
            await x.CommittedAsync(adds: 0, w.Filed);
            w.CutOff = RepoRunCutOff.At(x.UtcNow);

            x.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
            return w;
        }

        // What must hold wherever Y's session start fell in X's run, once Y has made its runs: every deletion that was committed is carried
        // out or is still recorded, nothing that was not deleted is removed, the lost transaction has its one lost file, and the transaction
        // that was open in X's memory is rolled back.
        public async Task AssertNothingIsLostAsync(Overlap o)
        {
            var y = o.Y;

            await y.RunToCompletionAsync(CutOff);
            await y.RunToCompletionAsync(CutOff);

            (y.WhereIs(Released), y.WhereIs(Waited), y.WhereIs(LateDeleted)).ShouldBe(("gone", "gone", "gone"));
            (y.WhereIs(_late.File), y.WhereIs(_lost.File), y.WhereIs(_open.File)).ShouldBe(("files", "files", "gone"));

            // The two groups that cannot be moved are deleted for every reader, and each deletion is still recorded, once.
            (y.WhereIs(Stuck), y.WhereIs(StuckWaited)).ShouldBe(("files, marked", "files, marked"));
            y.ReleasedDeletions().Order().ShouldBe(new[] { Stuck, StuckWaited }.Order());

            y.LostFiles().ShouldBe([LostName(_lost.Id, _lostTime)]);

            // The waiting file that was due is carried out and deleted, by one of the two. The deletion that is not released waits, in one
            // waiting file or, where both filed it, in two.
            y.WaitingFiles().ShouldNotContain(Waiting);
            y.WaitingDeletions().ShouldBe([Filed]);
            y.WhereIs(Filed).ShouldBe("files");
            y.Set().ShouldBeEmpty();

            // Nothing of X is left in the journal directory: its carry and its segments are numbered at or below Y's carry.
            y.JournalFiles().Count.ShouldBe(2);

            _held.Dispose();
            await y.SettleAsync(CutOff);

            (y.WhereIs(Stuck), y.WhereIs(StuckWaited)).ShouldBe(("gone", "gone"));
            y.Read().Lines.ShouldBeEmpty();
        }

        private sealed class Holds(params IDisposable[] holds) : IDisposable
        {
            // In the reverse of the order in which they were taken: each gives back the hook that was there before it.
            public void Dispose()
            {
                for (int i = holds.Length - 1; i >= 0; i--)
                    holds[i].Dispose();
            }
        }
    }
}
