using System.Globalization;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// A run on the journal that is interrupted at every point: after each of its steps, inside the consume step after each of its
// sub-steps, and at the points between two things of one kind that no step names (the plan's 7.6). It is followed by a run of the same
// owner, and separately by a session start in a new process and the run after that. The state that the repository settles in (the files
// directory, the lost files, the waiting files and the journal) is the one that it settles in when the run is not interrupted, for a workload
// that holds every kind of transaction of the table of the plan's 7.1.
//
// THE CLOCK MOVES between the interrupted run and what follows it, so that whatever takes the time of the run that does it shows: a lost file
// that is written a second time under a second time, and a waiting file whose due time differs.
//
// What is compared is what the state says and not how it is numbered. An interrupted run leaves one more segment behind it, so the numbers of
// the journal's files differ; and it files its waiting deletions a second time under its own number, which the plan accepts as copies that
// are harmless when they are carried out. So a state is taken as the set of its lines, with each file and transaction under the name that the
// workload gave it, and each line of a waiting file with the time by which it is due. A time that is the time of the run that wrote it, which
// is another after an interruption, is given as "run". What this would hide is checked apart: after an interruption that a run of the same
// owner follows, no transaction has two lost files.
[PrefixTestClass]
public sealed class RepoHousekeepingCrashTests
{
    // The points of an interruption that no step of the run names.
    private const string SecondGroupOfTheDeletions = nameof(SecondGroupOfTheDeletions);
    private const string SecondMoveFromAhead = nameof(SecondMoveFromAhead);
    private const string MiddleOfTheDeletionOfTheInput = nameof(MiddleOfTheDeletionOfTheInput);

    private static readonly TimeSpan _betweenRuns = TimeSpan.FromMinutes(5);

    public static IEnumerable<object[]> Points
    {
        get {
            foreach (var step in Enum.GetValues<RepoHousekeepingStep>())
            {
                if (IsReached(step))
                    yield return [step.ToString()];
            }

            // A group has been moved into the retained directory and not destroyed, with the group before it gone and those after it untouched.
            yield return [SecondGroupOfTheDeletions];

            // One waiting file has been moved out of a folder dated ahead of the clock, another has not, and the folder is still there.
            yield return [SecondMoveFromAhead];

            // The carry is in place, ownership was confirmed after that, and one file of the input is deleted and the others are not.
            yield return [MiddleOfTheDeletionOfTheInput];
        }
    }

    [TestMethod]
    [DynamicData(nameof(Points))]
    public async Task Run_InterruptedAtAnyPoint_AndFollowedByARun_SettlesWhereTheUninterruptedRunDoes(string point)
    {
        string expected = await SettleAsync(interruptAt: null, restarts: false);
        string actual = await SettleAsync(point, restarts: false);

        actual.ShouldBe(expected);
    }

    [TestMethod]
    [DynamicData(nameof(Points))]
    public async Task Run_InterruptedAtAnyPoint_AndFollowedByASessionStartInANewProcess_SettlesWhereTheUninterruptedRunDoes(string point)
    {
        string expected = await SettleAsync(interruptAt: null, restarts: true);
        string actual = await SettleAsync(point, restarts: true);

        actual.ShouldBe(expected);
    }

    [TestMethod]
    public async Task Workload_HoldsEveryKindOfTransactionOfTheTable_AndTheUninterruptedRunDoesWhatTheTableSays()
    {
        var w = await Workload.CreateAsync();
        var h = w.Harness;

        try
        {
            var steps = h.RecordSteps();
            var result = await h.RunToCompletionAsync(w.CutOff);

            // Every step of a run that cuts, and so every step at which the tests above interrupt it.
            steps.Distinct().Order().ShouldBe(Enum.GetValues<RepoHousekeepingStep>().Where(IsReached).Order());

            // Each row of the table, once, with a rollback that is in progress at the cut among the transactions that are unfinished in memory.
            (result.Committed, result.RolledBackAfterReport, result.Ended, result.UnfinishedCarried, result.RollbacksUnfinished).ShouldBe((3, 1, 1, 3, 1));
            (result.LostFilesWritten, result.AbandonedMadeLost, result.AbandonedRolledBack).ShouldBe((2, 1, 1));
            (result.LateCommits, result.LateCommitsCarried, result.LostFilesReadAsCommitted, result.LostFilesDeleted).ShouldBe((1, 1, 1, 1));

            // The deletions: those of the input that are released, of which one finds its group stuck, the P line of the carry, the waiting
            // file that is due, and the one filed.
            (result.WaitingFilesRead, result.WaitingFilesDeleted, result.WaitingFilesMovedFromAhead, result.WaitingFilesWritten).ShouldBe((1, 1, 2, 1));
            (result.FilesRemoved, result.WaitingForAdd, result.StuckGroups, result.DeletionsFiled, result.CarriedDeletions).ShouldBe((5, 1, 1, 1, 2));

            h.Run.StepHook = null;
            await Workload.RunAsync(h, w.CutOff, times: 4);

            w.Describe(h, exactTimes: true).ShouldBe(
                """
                files: adding.add=files, ahead.del=files, ahead2.del=files, committed.add=files, committed.del=gone, filed.del=files, late.add=files, late.del=gone, lost.add=files, lost.del=files, reported.add=gone, reported.kept=files, rolledBack.add=gone, rollingBack.add=files+marked, staged.add=files, staleNotStaged.add=gone, staleStaged.add=files, stuck.del=files+marked, touched.var=files, waits.del=gone, wasLost.add=files, wasLost.del=gone
                lost: lost@6s [A lost.add, D lost.del]; staleStaged@86411s [A staleStaged.add]
                waiting: 20261112: D ahead.del@86411s; D ahead2.del@86411s; D filed.del@86406s
                journal: A adding adding.add; A rollingBack rollingBack.add; A staged staged.add; P adding.add; P stuck.del; S staged; U rollingBack
                touched: touched.var=[$main.txt]
                """.ReplaceLineEndings("\n"));
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Whether the run of this workload reaches a step. It always has something to consume. It has no resolver, so it makes no second step; it
    // holds no lost file before the run, and the map built again after the reading takes the run's own lost files from what it holds in memory,
    // so it opens none; and no lost file of it has all of its files deleted: RepoHousekeepingResolutionCrashTests interrupts those steps.
    // Without a backup policy it reports nothing and renames no lost file as reported: RepoHousekeepingReportTests and RepoHousekeepingReportedTests
    // interrupt that.
    private static bool IsReached(RepoHousekeepingStep step) => step is not (
        RepoHousekeepingStep.NothingToConsume or
        RepoHousekeepingStep.LostListed or
        RepoHousekeepingStep.LostFileRenamingFromAhead or
        RepoHousekeepingStep.LostFileMapping or
        RepoHousekeepingStep.LostFilesMapped or
        RepoHousekeepingStep.LostFileResolving or
        RepoHousekeepingStep.ResolutionMoving or
        RepoHousekeepingStep.Resolved or
        RepoHousekeepingStep.ResolvedLostFileDeleting or
        RepoHousekeepingStep.LostFileRenamingToReported or
        RepoHousekeepingStep.FlaggedLostFileDeleting or
        RepoHousekeepingStep.LostFileTesting or
        RepoHousekeepingStep.LostFilesTested or
        RepoHousekeepingStep.StagedAwaited or
        RepoHousekeepingStep.ReportedGroupNotListed or
        RepoHousekeepingStep.ReportCompleted or
        RepoHousekeepingStep.ChangeSetWriting or
        RepoHousekeepingStep.ChangeSetWritten or
        RepoHousekeepingStep.ChangeSetFlushed or
        RepoHousekeepingStep.ChangeSetMoved or
        RepoHousekeepingStep.ChangeSetCommitted or
        RepoHousekeepingStep.SequenceFileReady or
        RepoHousekeepingStep.SequenceFileMoved or
        RepoHousekeepingStep.ReportCommitted);

    // Makes the workload, makes the run, which is interrupted at the specified point if one is given, moves the clock, lets the repository
    // settle, and returns what it holds then.
    private static async Task<string> SettleAsync(string? interruptAt, bool restarts)
    {
        var w = await Workload.CreateAsync();
        var h = w.Harness;

        try
        {
            if (interruptAt is null)
            {
                await h.RunToCompletionAsync(w.CutOff);
            }
            else
            {
                Interrupt(h, interruptAt);
                await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(w.CutOff));

                h.Run.StepHook = null;
                h.Run.Deletions.MovedHook = null;
            }

            // Whatever follows is at another time than the run was.
            h.Time.Advance(_betweenRuns);

            // In a new process nothing is in memory: the transactions that were unfinished have ended with the session, and the session start
            // decides them from their lines. The reader that holds a file of two groups open is still there.
            if (restarts)
                h = await h.RestartAsync(w.Hold);

            // Two groups cannot be moved, so every run has something to try again and none finds nothing to consume. The repository has
            // settled when a further run changes nothing.
            await Workload.RunAsync(h, w.CutOff, times: 5);
            string settled = w.Describe(h, exactTimes: false);

            await Workload.RunAsync(h, w.CutOff, times: 1);
            w.Describe(h, exactTimes: false).ShouldBe(settled);

            // After an interruption that a run of the same owner follows, the run finds the lost files written already: no transaction has
            // a second one under a second time. (A session start in a new process decides a staged transaction that it finds as lost at
            // its own time, so there the plan itself gives a second file where the interrupted run had written one.)
            if (!restarts)
            {
                var lostTransactions = h.LostFiles().Select(name => name[..JournalTransactionId.Length]).ToList();
                lostTransactions.ShouldBeUnique();
            }

            // Once the reader lets go, the two groups go, and nothing is left of the rollback or of the deletion.
            await w.AssertHeldGroupsGoAsync(h);

            return settled;
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Stops the run where a crash at the point would.
    private static void Interrupt(RepoHousekeepingTestHarness h, string point)
    {
        if (Enum.TryParse<RepoHousekeepingStep>(point, out var step))
        {
            h.CrashAt(step);
            return;
        }

        int reached = 0;

        switch (point)
        {
            case SecondGroupOfTheDeletions:
                // Raised when a group has been moved into the retained directory and has not been destroyed yet.
                h.Run.Deletions.MovedHook = _ =>
                {
                    if (++reached is 2)
                        throw new SimulatedCrashException();
                };

                break;

            case SecondMoveFromAhead:
                h.CrashAt((reachedStep, _) => reachedStep is RepoHousekeepingStep.WaitingFileMovingFromAhead && ++reached is 2);
                break;

            case MiddleOfTheDeletionOfTheInput:
                h.At(RepoHousekeepingStep.OwnershipConfirmedAfterCarry, () =>
                {
                    // What the run is about to delete is what its carry has made left over. The first of it goes, as the run deletes it.
                    var directory = h.Directory.Directory;
                    var leftover = JournalListing.Read(directory).Leftovers[0];

                    leftover.GetFile(directory).Delete();
                    throw new SimulatedCrashException();
                });

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(point), point, null);
        }
    }

    // A repository in which a first run has been made, so that the journal holds a carry with a P line, a waiting file and a lost file, and
    // in which every kind of transaction of the table then waits for the run that the tests interrupt.
    private sealed class Workload
    {
        private readonly Dictionary<Guid, string> _files = [];
        private readonly Dictionary<JournalTransactionId, string> _transactions = [];
        private readonly HashSet<Guid> _held = [];
        private readonly DateTime _start;
        private Guid _touched;
        private DateTime _runTime;
        private bool _isReleased;

        private Workload(RepoHousekeepingTestHarness harness)
        {
            Harness = harness;
            _start = harness.UtcNow;
        }

        public RepoHousekeepingTestHarness Harness { get; }

        // The cut-off of the run that is interrupted, and of every run after it.
        public RepoRunCutOff CutOff => RepoRunCutOff.At(_start.AddSeconds(12));

        public static async Task<Workload> CreateAsync()
        {
            var h = await RepoHousekeepingTestHarness.CreateAsync();
            var w = new Workload(h);

            // A lost transaction, whose lost file the first run writes. Its commit arrives after that: a C and no other line.
            var late = w.Name("late", await h.LostAsync(adds: 1, w.File("late.del")));

            // A transaction that stays open, and a committed deletion of the file that it is adding: released by the first run, and carried
            // as a P line for as long as the add is not finished.
            var adding = w.Name("adding", await h.OpenAsync(adds: 1));
            w.Name("early", await h.CommittedAsync(adds: 0, adding.File));

            // A committed deletion that the first run does not release: it files it as waiting, and the second run finds the file due.
            h.Time.Advance(5 * Second);
            w.Name("waits", await h.CommittedAsync(adds: 0, w.File("waits.del")));

            h.Time.Advance(Second);
            (await h.RunToCompletionAsync(RepoRunCutOff.At(w._start.AddSeconds(2)))).WaitingFilesWritten.ShouldBe(1);

            // Everything below waits for the second run.
            await h.CommitLateAsync(late);

            // A retirement of a variant that a crash stopped after its delete marker: its touch, and what it left, which step 7 removes.
            var touched = w._touched = w.File("touched.var");
            var group = h.Layout.GetGroupDirectory(touched);

            System.IO.File.WriteAllText(group.CombineFile("thumb.txt", PathOptions.None).PathExport, "thumb");
            System.IO.File.WriteAllText(group.CombineFile("thumb.del", PathOptions.None).PathExport, string.Empty);
            h.Layout.Touched.TryCreate(TouchMarker.ForVariant(touched, "thumb")).ShouldBeTrue();

            // Committed, with an add and two deletions that the cut-off releases, of which one finds its group held.
            var stuck = w.File("stuck.del");
            w.Name("committed", await h.CommittedAsync(adds: 1, w.File("committed.del"), stuck));

            // Committed with an L among its lines.
            var wasLost = w.Name("wasLost", await h.LostAsync(adds: 1, w.File("wasLost.del")));
            await h.CommitLateAsync(wasLost);

            // Rolled back after a report, ended, and lost.
            w.Name("reported", await h.RolledBackAfterReportAsync(adds: 1, w.File("reported.kept")));
            w.Name("rolledBack", await h.RolledBackAsync(adds: 1));
            w.Name("lost", await h.LostAsync(adds: 1, w.File("lost.del")));

            // A reader holds a file of two groups open from here on: the group of the committed deletion, and the group of a rollback, which
            // is therefore in progress at the cut, with its U and no E.
            var rollingBack = w.Name("rollingBack", await h.OpenAsync(adds: 1));

            w._held.Add(stuck);
            w._held.Add(rollingBack.File);
            w.Hold(h.Owner);

            (await h.Journal.RollbackAsync(rollingBack.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

            // Unfinished and not in memory: the lines of an instance that had lost the lock, in a segment above the active one, staged and not.
            var (staleNotStaged, staleStaged) = (new JournalTransactionId(900), new JournalTransactionId(901));

            w._transactions.Add(staleNotStaged, "staleNotStaged");
            w._transactions.Add(staleStaged, "staleStaged");

            h.WriteSegment(
                h.ActiveSegmentNumber + 1,
                JournalSegmentLine.Add(staleNotStaged, w.File("staleNotStaged.add")),
                JournalSegmentLine.Add(staleStaged, w.File("staleStaged.add")),
                JournalSegmentLine.Staged(staleStaged));

            // The next day: a committed deletion that the cut-off does not release, and two waiting files in a folder dated ahead of the clock.
            h.Time.Advance(TimeSpan.FromDays(1));
            w.Name("filed", await h.CommittedAsync(adds: 0, w.File("filed.del")));

            h.WriteWaiting(h.UtcNow.AddDays(30), 1, w.File("ahead.del"));
            h.WriteWaiting(h.UtcNow.AddDays(30), 2, w.File("ahead2.del"));
            h.NoteWaitingDays();

            h.Time.Advance(5 * Second);

            // Staged, and still staged at the cut: unfinished in memory, like the transaction that stays open. It is staged last, because a
            // run ends as lost a transaction that has been staged for longer than the longest database commit.
            w.Name("staged", await h.StagedAsync(adds: 1));

            w._runTime = h.UtcNow;
            return w;
        }

        public static async Task RunAsync(RepoHousekeepingTestHarness h, RepoRunCutOff cutOff, int times)
        {
            for (int i = 0; i < times; i++)
                await h.RunToCompletionAsync(cutOff);
        }

        // Makes the move of the two groups fail for an owner, as a reader that holds a file of each open does, until the reader lets go.
        public void Hold(RepoOwner owner)
        {
            owner.Groups.MovingHook = moving =>
            {
                if (!_isReleased && _held.Contains(moving))
                    throw new IOException("A reader holds a file of the group open.");
            };
        }

        // The reader lets go: the rollback is finished and the deletion carried out, and neither leaves a line.
        public async Task AssertHeldGroupsGoAsync(RepoHousekeepingTestHarness h)
        {
            _isReleased = true;
            await RunAsync(h, CutOff, times: 3);

            _held.ShouldAllBe(file => h.WhereIs(file) == "gone");

            var lines = h.Read().Lines;

            lines.ShouldNotContain(l => l.Kind == JournalSegmentLineKind.ReleasedDeletion && _held.Contains(l.FileGuid));
            lines.ShouldNotContain(l => l.Kind == JournalSegmentLineKind.RollingBack);
        }

        // What the repository holds, as text: where the group of each file of the workload is, the lost files, the waiting files, and the
        // lines of the journal. A copy of a line is the line.
        public string Describe(RepoHousekeepingTestHarness h, bool exactTimes)
        {
            var files = _files.OrderBy(f => f.Value, StringComparer.Ordinal).Select(f => $"{f.Value}={h.WhereIs(f.Key).Replace(", ", "+", StringComparison.Ordinal)}");

            var lost = h.LostFiles().Select(name =>
            {
                JournalLostFileName.TryParse(name, out var parsed).ShouldBeTrue(name);
                return $"{Label(parsed.Transaction)}@{Time(parsed.Time)} [{string.Join(", ", h.ReadLost(name).Select(Line).Order(StringComparer.Ordinal))}]";
            });

            var waiting = h.WaitingFiles()
                .GroupBy(f => f.Split('/')[0], StringComparer.Ordinal)
                .Select(day => $"{day.Key}: {string.Join("; ", day.SelectMany(WaitingLines).Distinct().Order(StringComparer.Ordinal))}");

            var journal = h.Read().Lines.Select(Line).Distinct().Order(StringComparer.Ordinal);

            // The touches, and what the touched group holds.
            var touches = h.Layout.Touched.Directory.GetChildEntries().Select(e => TouchLabel(e.Name)).Order(StringComparer.Ordinal);
            var touchedGroup = h.Layout.GetGroupDirectory(_touched).GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal);

            return string.Join(
                '\n',
                "files: " + string.Join(", ", files),
                "lost: " + string.Join("; ", lost.Distinct().Order(StringComparer.Ordinal)),
                "waiting: " + string.Join(" | ", waiting),
                "journal: " + string.Join("; ", journal),
                "touched: " + string.Join(", ", touches.Append($"{Label(_touched)}=[{string.Join(", ", touchedGroup)}]")));

            IEnumerable<string> WaitingLines(string file)
            {
                JournalWaitingFileName.TryParse(file.Split('/')[1], out var name).ShouldBeTrue(file);
                return h.ReadWaiting(file).Select(l => $"{Line(l)}@{Time(name.Time)}");
            }

            // A time from the run on is the time of whichever run or session start wrote it, which an interruption changes.
            string Time(DateTime time)
            {
                return !exactTimes && time >= _runTime ? "run" : ((long)(time - _start).TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s";
            }
        }

        private Guid File(string name)
        {
            var file = Harness.CreateFile();
            _files.Add(file, name);

            return file;
        }

        private Tx Name(string name, Tx tx)
        {
            _transactions.Add(tx.Id, name);

            for (int i = 0; i < tx.Added.Length; i++)
                _files.Add(tx.Added[i], tx.Added.Length is 1 ? $"{name}.add" : $"{name}.add{i}");

            return tx;
        }

        private string Label(Guid file) => _files.GetValueOrDefault(file, "?");

        private string Label(JournalTransactionId transaction) => _transactions.GetValueOrDefault(transaction, "?");

        // A touch, "{file-id} {variant-id}", with the file under its name.
        private string TouchLabel(string name)
        {
            int space = name.IndexOf(' ', StringComparison.Ordinal);
            return space < 0 ? Label(Guid.Parse(name)) : Label(Guid.Parse(name.AsSpan(0, space))) + name[space..];
        }

        private string Line(JournalLine line) => $"{(char)line.Kind} {Label(line.FileGuid)}";

        // A line of the journal without its time: the lines that hold one are those of transactions that a run consumes.
        private string Line(JournalSegmentLine line)
        {
            string text = ((char)line.Kind).ToString();

            if (!line.Transaction.IsDefault)
                text += " " + Label(line.Transaction);

            if (line.HasFile)
                text += " " + Label(line.FileGuid);

            return text;
        }
    }
}
