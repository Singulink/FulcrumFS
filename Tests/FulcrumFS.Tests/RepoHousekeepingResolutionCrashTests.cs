using System.Globalization;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// A run with a resolver that is interrupted at every point of its second step, of the map of unresolved files and of the tidying of lost files
// whose files have gone, and at every other point that its run reaches, as RepoHousekeepingCrashTests does for a run without one. It is followed
// by runs of the same owner, and separately by a session start in a new process and the runs after that. The state that the repository settles
// in is the one that it settles in when the run is not interrupted, for a workload that holds every case of the plan's 5.6: a lost file that is
// resolved, with files that are kept, deleted, deleted unasked and dropped, in more than one block; a name dated ahead of the clock; a lost file
// that waits on an unfinished transaction, and one that waits on a lost file that is not old enough; and a lost file whose files a commit
// deletes.
//
// THE CLOCK MOVES between the interrupted run and what follows it, as in RepoHousekeepingCrashTests, and then twice past the longest database
// commit while the repository settles, so that whatever an interrupted run left for later is done: a name renamed from ahead later than it would
// have been, and a lost file that was flagged and not deleted, which is resolved once it is old enough, with nothing left to ask about. What is
// compared is what the state says, as in RepoHousekeepingCrashTests: a time from the run on is given as "run".
[PrefixTestClass]
public sealed class RepoHousekeepingResolutionCrashTests
{
    // The point between the move of a waiting file of a resolution into place and the deletion of the lost file, in one hold of the journal lock.
    private const string ResolutionMoved = nameof(ResolutionMoved);

    public static IEnumerable<object[]> Points
    {
        get {
            foreach (var step in Enum.GetValues<RepoHousekeepingStep>())
            {
                if (IsReached(step))
                    yield return [step.ToString()];
            }

            yield return [ResolutionMoved];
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
    public async Task Workload_HoldsEveryCaseOfTheResolution_AndTheUninterruptedRunDoesWhatThePlanSays()
    {
        var w = await Workload.CreateAsync();
        var h = w.Harness;

        try
        {
            var steps = h.RecordSteps();
            var result = await h.RunToCompletionAsync(w.CutOff);

            steps.Distinct().Order().ShouldBe(Enum.GetValues<RepoHousekeepingStep>().Where(IsReached).Order());

            (result.LostFilesRenamedFromAhead, result.LostFilesDue, result.LostFilesWaiting, result.LostFilesResolved).ShouldBe((1, 3, 2, 1));
            (result.FilesResolvedKept, result.FilesResolvedDeleted, result.FilesDeletedUnasked, result.FilesDropped).ShouldBe((1, 2, 1, 1));

            // The first map of a session flags every lost file that it holds, and the one whose files have gone is deleted.
            (result.LostFilesMapped, result.FilesRemoved, result.LostFilesFlagged, result.FlaggedLostFilesDeleted).ShouldBe((5, 1, 5, 1));
            w.Resolver.Calls.Select(call => call.Length).ShouldBe([2, 1]);

            h.Run.StepHook = null;

            w.Describe(h, exactTimes: true).ShouldBe(
                """
                files: adding.add=files, ahead.add=files, blocked.del=files, old.del=files, old.del2=files, old.gone=gone, old.keep=files, old.marked=files+marked, shared.add=files, young.del=gone
                lost: ahead@5s [A ahead.add]; blocked@-86400s [A adding.add, D blocked.del]; shareOld@-86400s [A shared.add]; shareYoung@0s [A shared.add]
                waiting: 20261111: D old.del2@5s; D old.del@5s; D old.marked@5s
                journal: A adding adding.add
                """.ReplaceLineEndings("\n"));
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Whether the run of this workload reaches a step. Those that it does not reach are of what it does not hold, which RepoHousekeepingCrashTests
    // interrupts: waiting files dated ahead, late commits, waiting files that are due, lost files and waiting files that the run writes, and touched
    // groups. Without a backup policy it reports nothing and renames no lost file as reported: RepoHousekeepingReportTests and
    // RepoHousekeepingReportedTests interrupt that.
    private static bool IsReached(RepoHousekeepingStep step) => step is not (
        RepoHousekeepingStep.NothingToConsume or
        RepoHousekeepingStep.WaitingFileMovingFromAhead or
        RepoHousekeepingStep.LostFileOpening or
        RepoHousekeepingStep.WaitingFileOpening or
        RepoHousekeepingStep.LostFileMoving or
        RepoHousekeepingStep.WaitingFileMoving or
        RepoHousekeepingStep.WaitingFileDeleting or
        RepoHousekeepingStep.LostFileDeleting or
        RepoHousekeepingStep.ResolvedLostFileDeleting or
        RepoHousekeepingStep.LostFileRenamingToReported or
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
        RepoHousekeepingStep.ReportCommitted or
        RepoHousekeepingStep.TouchedGroupTidying or
        RepoHousekeepingStep.TouchRemoving);

    // Makes the workload, makes the run, which is interrupted at the specified point if one is given, lets the repository settle, and returns what
    // it holds then.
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
                h.Journal.StepHook = null;
            }

            if (restarts)
                h = await h.RestartAsync();

            // What the interrupted run did not do is done first, at another time than the run was. Then the clock moves past the longest
            // database commit twice, which resolves whatever was not old enough before.
            h.Time.Advance(TimeSpan.FromMinutes(5));
            await Workload.RunAsync(h, w.CutOff, times: 3);

            for (int i = 0; i < 2; i++)
            {
                h.Time.Advance(h.Journal.LongestDatabaseCommit + TimeSpan.FromMinutes(5));
                await Workload.RunAsync(h, w.CutOff, times: 3);
            }

            string settled = w.Describe(h, exactTimes: false);

            await Workload.RunAsync(h, w.CutOff, times: 1);
            w.Describe(h, exactTimes: false).ShouldBe(settled);

            return settled;
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    private static void Interrupt(RepoHousekeepingTestHarness h, string point)
    {
        if (Enum.TryParse<RepoHousekeepingStep>(point, out var step))
        {
            h.CrashAt(step);
            return;
        }

        if (point is not ResolutionMoved)
            throw new ArgumentOutOfRangeException(nameof(point), point, null);

        h.Journal.StepHook = (journalStep, _) =>
        {
            if (journalStep is JournalStep.ResolutionMoved)
                throw new SimulatedCrashException();
        };
    }

    // A repository whose lost files hold every case of a resolution, made before the run that the tests interrupt. None of them is a lost file
    // of this session: each is named for the time it was lost.
    private sealed class Workload
    {
        private readonly Dictionary<Guid, string> _files = [];
        private readonly Dictionary<JournalTransactionId, string> _transactions = [];
        private readonly DateTime _start;
        private DateTime _runTime;

        private Workload(RepoHousekeepingTestHarness harness, TestFileResolver resolver)
        {
            Harness = harness;
            Resolver = resolver;
            _start = harness.UtcNow;
        }

        public RepoHousekeepingTestHarness Harness { get; }

        public TestFileResolver Resolver { get; }

        // The cut-off of the run that is interrupted, and of every run after it: the commit of the workload is due by it, and no waiting file that
        // a resolution writes is.
        public RepoRunCutOff CutOff => RepoRunCutOff.At(_runTime);

        public static async Task<Workload> CreateAsync()
        {
            // Blocks of two, and Keep for each file whose name says so.
            var resolver = new TestFileResolver { Size = 2 };
            var h = await RepoHousekeepingTestHarness.CreateAsync(resolver: resolver);
            var w = new Workload(h, resolver);
            var dayBefore = h.UtcNow - TimeSpan.FromDays(1);

            resolver.Answer = file => w.Label(file).EndsWith(".keep", StringComparison.Ordinal) ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;

            // Old enough and waiting for nothing: a file that is kept, two that are deleted, one whose group has the whole-file delete marker, and
            // one that has no group.
            var marked = w.File("old.marked");
            System.IO.File.WriteAllBytes(RepoLayout.GetDeletedMarker(h.Layout.GetGroupDirectory(marked)).PathExport, []);

            w.Lost("old", dayBefore,
                JournalLine.Add(w.File("old.keep")),
                JournalLine.Add(w.File("old.del")),
                JournalLine.Delete(w.File("old.del2")),
                JournalLine.Add(marked),
                JournalLine.Add(w.Missing("old.gone")));

            // Dated ahead of the clock.
            w.Lost("ahead", h.UtcNow.AddDays(1), JournalLine.Add(w.File("ahead.add")));

            // Old enough, and waiting on a transaction that is still adding one of its files.
            var adding = await h.OpenAsync(adds: 1);
            w.Name("adding", adding);
            w.Lost("blocked", dayBefore, JournalLine.Add(adding.File), JournalLine.Delete(w.File("blocked.del")));

            // Old enough, and waiting on a lost file that is not old enough and lists the same file.
            var shared = w.File("shared.add");
            w.Lost("shareOld", dayBefore, JournalLine.Add(shared));
            w.Lost("shareYoung", h.UtcNow, JournalLine.Add(shared));

            // Not old enough, and a commit deletes its one file: the run flags it, and deletes it.
            var youngFile = w.File("young.del");
            w.Lost("young", h.UtcNow, JournalLine.Add(youngFile));
            await h.CommittedAsync(adds: 0, youngFile);

            h.Time.Advance(5 * Second);
            w._runTime = h.UtcNow;

            return w;
        }

        public static async Task RunAsync(RepoHousekeepingTestHarness h, RepoRunCutOff cutOff, int times)
        {
            for (int i = 0; i < times; i++)
                await h.RunToCompletionAsync(cutOff);
        }

        // What the repository holds, as text: where the group of each file of the workload is, the lost files, the waiting files, and the lines of
        // the journal. A copy of a line is the line.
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

            return string.Join(
                '\n',
                "files: " + string.Join(", ", files),
                "lost: " + string.Join("; ", lost.Distinct().Order(StringComparer.Ordinal)),
                "waiting: " + string.Join(" | ", waiting),
                "journal: " + string.Join("; ", journal));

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

        // A file that has no group.
        private Guid Missing(string name)
        {
            var file = NewFileId();
            _files.Add(file, name);

            return file;
        }

        private void Name(string name, Tx tx)
        {
            _transactions.Add(tx.Id, name);

            foreach (var file in tx.Added)
                _files.Add(file, $"{name}.add");
        }

        private void Lost(string name, DateTime time, params JournalLine[] lines)
        {
            var id = JournalTransactionId.Create();

            _transactions.Add(id, name);
            Harness.WriteLost(id, time, false, lines);
        }

        private string Label(Guid file) => _files.GetValueOrDefault(file, "?");

        private string Label(JournalTransactionId transaction) => _transactions.GetValueOrDefault(transaction, "?");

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
