using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;
using static FulcrumFS.RepoReportTestHarness;

namespace FulcrumFS;

// What a report that has failed says, a piece of it that was changed after it was written, a cancellation inside the calls that write one, and what a run makes
// of each: how it ends, when the next is due, and what it leaves. The review of the report is in RepoReportReviewTests.
[PrefixTestClass]
public sealed class RepoReportFailureTests
{
    private const string VolumeIsFull = "The volume is full.";
    private const int RecordLength = 18;

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    // The report

    [TestMethod]
    [DataRow("write")]
    [DataRow("group")]
    [DataRow("cancellation")]
    public void ReportThatHasFailed_SaysSoAndWithWhat_FromEveryCall(string failing)
    {
        var h = new RepoReportTestHarness();
        using var cancellation = new CancellationTokenSource();
        using var report = new RepoReport(h.Directory, Smallest, cancellation.Token);
        report.Add(Added(h.NewFile()));
        report.Failure.ShouldBeNull();

        Exception failure;

        switch (failing)
        {
            case "write":
                report.WritingHook = _ => throw new IOException(VolumeIsFull);
                failure = Should.Throw<IOException>(() => report.Add(Added(h.NewFile())));
                break;

            case "group":
                report.Complete(h.UnresolvedFiles, static _ => throw new IOException("The volume does not answer."));
                failure = Should.Throw<IOException>(() => report.TryRead(out _));
                break;

            default:
                cancellation.Cancel();
                failure = Should.Throw<OperationCanceledException>(() => report.Add(Added(h.NewFile())));
                break;
        }

        report.Failure.ShouldBeSameAs(failure);

        foreach (var call in (Action[])[() => report.TryRead(out _), () => report.Add(Added(h.NewFile())), () => report.Complete(h.UnresolvedFiles, h.FindGroup)])
        {
            var error = Should.Throw<ObjectDisposedException>(call);
            error.InnerException.ShouldBeSameAs(failure);
            error.Message.ShouldContain(failure.Message);
        }

        // The first failure stays the one that is named.
        report.Dispose();
        report.Failure.ShouldBeSameAs(failure);
    }

    [TestMethod]
    public void ReportThatIsGivenUp_OrCalledOutOfOrder_HasNotFailed()
    {
        var h = new RepoReportTestHarness();
        var report = new RepoReport(h.Directory, Smallest, CancellationToken.None);
        var file = h.NewFile();
        report.Add(Added(file));

        Should.Throw<InvalidOperationException>(() => report.TryRead(out _)).ShouldNotBeOfType<ObjectDisposedException>();
        report.Complete(h.UnresolvedFiles, h.FindGroup);
        Should.Throw<InvalidOperationException>(() => report.Add(Added(file))).ShouldNotBeOfType<ObjectDisposedException>();

        report.Failure.ShouldBeNull();
        report.TryRead(out var line).ShouldBeTrue();
        line.ShouldBe(ChangeSetLine.Added(file));

        report.Dispose();
        report.Failure.ShouldBeNull();
        Should.Throw<ObjectDisposedException>(() => report.TryRead(out _)).InnerException.ShouldBeNull();
    }

    // The pieces are longer than the buffer that they are read through. The first of them is merged into another, and the third is read from by the last merge:
    // whichever byte is changed, and whatever was given before that was noticed, the end of the reading is never reached.
    [TestMethod]
    public void PieceLongerThanItsBuffer_WithOneByteChanged_FailsTheSortBeforeItsEnd()
    {
        var h = new RepoReportTestHarness();
        var options = new RepoReportOptions { MaxBufferedCandidates = 20, MaxOpenPieces = 3, PieceBufferSize = RepoReportPiece.MaxRecordLength };
        (20 * RecordLength).ShouldBeGreaterThan(options.PieceBufferSize);

        // Every byte of a record, in one record or another.
        for (int position = 0; position < 20 * RecordLength; position += 7)
        {
            foreach (int piece in (int[])[0, 2])
            {
                var sort = new RepoReportSort(h.Directory, options, CancellationToken.None);
                var pieces = new List<IAbsoluteFilePath>();

                sort.WritingHook = file =>
                {
                    if (!pieces.Contains(file))
                        pieces.Add(file);
                };

                for (int i = 0; i < 61; i++)
                    sort.Add(Deleted(Guid.NewGuid()));

                pieces.Count.ShouldBe(3);
                FlipLowestBit(pieces[piece], position);
                bool isCompleted = false;

                var error = Should.Throw<InvalidDataException>(() =>
                {
                    sort.Complete();
                    isCompleted = true;

                    while (sort.TryRead(out _))
                    {
                    }
                });

                error.Message.ShouldContain("of the run's report was changed");
                h.FileNames().ShouldBeEmpty();

                if (piece is 0)
                    isCompleted.ShouldBeFalse();
                else if (position >= options.PieceBufferSize)
                    isCompleted.ShouldBeTrue();
            }
        }
    }

    // A piece takes more than one write here, and the token is cancelled during the first.
    [TestMethod]
    public void Cancellation_WhileTheBufferIsWritten_StopsTheWriting()
    {
        var h = new RepoReportTestHarness();
        using var cancellation = new CancellationTokenSource();
        var options = new RepoReportOptions { MaxBufferedCandidates = 100, PieceBufferSize = RepoReportPiece.MaxRecordLength };
        var sort = new RepoReportSort(h.Directory, options, cancellation.Token);
        int writes = 0;

        sort.WritingHook = _ =>
        {
            writes++;
            cancellation.Cancel();
        };

        for (int i = 0; i < 100; i++)
            sort.Add(Added(Guid.NewGuid()));

        Should.Throw<OperationCanceledException>(() => sort.Add(Added(Guid.NewGuid())));
        writes.ShouldBe(1);
        h.FileNames().ShouldBeEmpty();
    }

    // Everything is in memory, so that nothing on the way looks at the token but the start of the call.
    [TestMethod]
    public void Cancellation_BeforeTheSortIsCompleted_StopsIt()
    {
        var h = new RepoReportTestHarness();
        using var cancellation = new CancellationTokenSource();
        var sort = new RepoReportSort(h.Directory, new RepoReportOptions(), cancellation.Token);
        sort.Add(Added(Guid.NewGuid()));
        cancellation.Cancel();

        Should.Throw<OperationCanceledException>(sort.Complete);
        sort.Failure.ShouldBeOfType<OperationCanceledException>();
    }

    // Through a run

    // Every place that gives the report something: whichever file the run is reading then, the failure is not one of that file.
    [TestMethod]
    [DataRow("touches", nameof(RepoHousekeepingStep.TouchesListed))]
    [DataRow("journal", nameof(RepoHousekeepingStep.StatesRead))]
    [DataRow("lost file of a late commit", nameof(RepoHousekeepingStep.LostFileOpening))]
    [DataRow("leftover lost file of a committed transaction", nameof(RepoHousekeepingStep.LostFileOpening))]
    [DataRow("lost file", nameof(RepoHousekeepingStep.LostFileMapping))]
    [DataRow("lost file that the run writes", nameof(RepoHousekeepingStep.LostFileMapping))]
    [DataRow("waiting file with deletions", nameof(RepoHousekeepingStep.WaitingFileOpening))]
    [DataRow("waiting file with kept files", nameof(RepoHousekeepingStep.WaitingFileOpening))]
    [DataRow("damaged waiting file", nameof(RepoHousekeepingStep.WaitingFileOpening))]
    public async Task PieceThatCannotBeWritten_WhateverIsRead_FailsTheRun_WhichBacksOff_AndLeavesNoFile(string read, string step)
    {
        await using var f = await ScheduledRuns.CreateAsync();
        var expected = await f.PrepareAsync(read);
        var sealedBefore = SealedChangeSets.FileNames(f.H);
        bool isFull = true;

        f.H.Run.StepHook = (reached, _) =>
        {
            if (isFull && reached.ToString() == step && GetReport(f.H.Run) is { } report)
                report.WritingHook = static _ => throw new IOException(VolumeIsFull);
        };

        for (int failures = 1; failures <= 3; failures++)
        {
            var failed = await f.AdvanceToNextRunAsync();

            (failed.Outcome, failed.Failure?.Message).ShouldBe((FileRepoRunOutcome.Failed, VolumeIsFull));
            (failed.UnreadableLostFiles, failed.UnreadableWaitingFiles, failed.FirstUnreadableFile, failed.UnreadableInputFile).ShouldBe((0, 0, null, null));
            failed.ConsecutiveFailures.ShouldBe(failures);

            // The interval, doubled after each run in a row, up to an hour.
            var backoff = Interval * (1 << (failures - 1));
            failed.NextRunDue.ShouldNotBeNull().ShouldBeInRange(f.H.Time.UtcNow + backoff, f.H.Time.UtcNow + (backoff * 1.1));

            TemporaryFiles(f.H).ShouldBeEmpty();
            SealedChangeSets.FileNames(f.H).ShouldBe(sealedBefore);
        }

        // Nothing was consumed: the first run that can write reports all of it.
        isFull = false;
        var completed = await f.AdvanceToNextRunAsync();

        (completed.Outcome, completed.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Completed, 0));
        new SealedChangeSets(f.H).Last.ShouldBe(expected, ignoreOrder: true);
        TemporaryFiles(f.H).ShouldBeEmpty();
    }

    // Every other file that a run writes to while it goes through the lines of an input file: the failure is not one of the input file either, and the run ends
    // before it seals anything.
    [TestMethod]
    [DataRow("carry", "waiting file", nameof(RepoHousekeepingStep.WaitingFileOpening))]
    [DataRow("lost file", "damaged waiting file", nameof(RepoHousekeepingStep.WaitingFileOpening))]
    [DataRow("new lost file", "damaged waiting file", nameof(RepoHousekeepingStep.WaitingFileOpening))]
    [DataRow("released deletions", "lost file of a late commit", nameof(RepoHousekeepingStep.LostFileOpening))]
    [DataRow("released deletions", "leftover lost file of a committed transaction", nameof(RepoHousekeepingStep.LostFileOpening))]
    [DataRow("waiting file", "lost file of a late commit", nameof(RepoHousekeepingStep.LostFileOpening))]
    [DataRow("waiting file", "leftover lost file of a committed transaction", nameof(RepoHousekeepingStep.LostFileOpening))]
    [DataRow("new waiting file", "lost file of a late commit", nameof(RepoHousekeepingStep.LostFileOpening))]
    public async Task FileThatCannotBeWritten_WhileAnInputFileIsRead_FailsTheRun_WhichBacksOff_AndLeavesNoFile(string written, string read, string step)
    {
        // A run under a policy releases every deletion, so only one without a policy writes a waiting file.
        bool hasPolicy = written is not ("waiting file" or "new waiting file");
        await using var f = await ScheduledRuns.CreateAsync(hasPolicy);
        var h = f.H;
        var files = h.CreateFiles(4);
        RepoHousekeepingTestHarness.Tx? tx = null;

        switch (written)
        {
            case "carry":
                // The deletions of files that an open transaction is adding are carried on.
                tx = await h.OpenAsync(adds: 4);
                f.WriteWaiting(RecordContent([JournalLine.Delete(files[0]), .. tx.Added.Select(JournalLine.Delete)]));
                break;

            case "lost file" or "new lost file":
                // The run is writing the lost file of this transaction, and still holds a line of it, when it comes to the waiting file. If that is its only
                // line, the file has not been created yet.
                tx = await h.LostAsync(adds: written is "lost file" ? 3 : 1);
                f.WriteWaiting([.. RecordContent([.. files.Select(JournalLine.Delete)]), .. "garbage\n"u8]);
                break;

            default:
                var late = await h.LostAsync(adds: 0, files[..2]);

                if (read is "lost file of a late commit")
                {
                    h.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                    (await f.AdvanceToNextRunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
                }
                else
                {
                    // As a run that was stopped before its carry was in place wrote it: the lines of the transaction are still in the input.
                    h.WriteLost(late.Id, h.UtcNow, isReported: false, [.. files[..2].Select(JournalLine.Delete)]);
                }

                await h.CommitLateAsync(late);

                // One deletion alone is still held, and its file not created yet, when the run comes to the lost file.
                await h.CommittedAsync(adds: 0, written is "new waiting file" ? files[2..3] : [.. files[2..], h.CreateFile()]);
                h.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                break;
        }

        var sealedBefore = SealedChangeSets.FileNames(h);
        bool isFailing = true;

        h.Run.StepHook = (reached, _) =>
        {
            if (!isFailing || reached.ToString() != step)
                return;

            // An append to a file that is not there any more fails, on every platform.
            if (written is "carry")
                MakeCarryReadOnly(h.Run);
            else if (written is "new lost file" or "new waiting file")
                FailFirstWrite(GetField<List<JournalRecordFileWriter>>(h.Run, "_files")[0]);
            else if (written is "released deletions")
                GetField<JournalRecordFileWriter>(h.Run, "_spoolFile").TemporaryFile.Delete();
            else
                GetField<List<JournalRecordFileWriter>>(h.Run, "_files").First(w => w.IsCreated).TemporaryFile.Delete();
        };

        for (int failures = 1; failures <= 2; failures++)
        {
            var failed = await f.AdvanceToNextRunAsync();

            (failed.Outcome, failed.NotSealed, failed.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Failed, NotSealedReason.None, failures), read);
            (failed.Failure is IOException or UnauthorizedAccessException).ShouldBeTrue(failed.Failure?.ToString());
            (failed.UnreadableLostFiles, failed.UnreadableWaitingFiles, failed.FirstUnreadableFile, failed.UnreadableInputFile).ShouldBe((0, 0, null, null));

            var backoff = Interval * failures;
            failed.NextRunDue.ShouldNotBeNull().ShouldBeInRange(h.Time.UtcNow + backoff, h.Time.UtcNow + (backoff * 1.1));

            TemporaryFiles(h).ShouldBeEmpty();
            SealedChangeSets.FileNames(h).ShouldBe(sealedBefore);
        }

        // Nothing was consumed: the first run that can write does all of it.
        isFailing = false;
        (await f.AdvanceToNextRunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        TemporaryFiles(h).ShouldBeEmpty();

        switch (written)
        {
            case "carry":
                new SealedChangeSets(h).Last.ShouldBe([ChangeSetLine.Deleted(files[0])]);
                h.ReleasedDeletions().ShouldBe(tx!.Added, ignoreOrder: true);
                break;

            case "lost file" or "new lost file":
                new SealedChangeSets(h).Last.ShouldBe(tx!.Added.Concat(files).Select(ChangeSetLine.Indeterminate), ignoreOrder: true);
                break;

            case "released deletions":
                new SealedChangeSets(h).Last.Select(l => (l.Kind, files.Contains(l.FileGuid))).Count(l => l is (ChangeSetLineKind.Deleted, true)).ShouldBe(4);
                break;

            default:
                files[..(written is "new waiting file" ? 3 : 4)].ShouldAllBe(file => h.WaitingDeletions().Contains(file));
                break;
        }

        static void FailFirstWrite(JournalRecordFileWriter writer)
        {
            writer.IsCreated.ShouldBeFalse();
            writer.WritingHook = static _ => throw new IOException(VolumeIsFull);
        }
    }

    // The last piece is written when the report is completed, in the step that commits it: the run ends as one whose change set could not be committed.
    [TestMethod]
    public async Task PieceThatCannotBeWritten_WhenTheReportIsCompleted_EndsTheRunAsNotSealed_WithThatError()
    {
        await using var f = await ScheduledRuns.CreateAsync();
        var expected = await f.PrepareAsync("journal");

        f.H.At(RepoHousekeepingStep.DeletionsCarriedOut, () =>
            GetReport(f.H.Run).ShouldNotBeNull().WritingHook = static _ => throw new IOException(VolumeIsFull));

        var stopped = await f.AdvanceToNextRunAsync();

        (stopped.Outcome, stopped.NotSealed, stopped.Failure?.Message)
            .ShouldBe((FileRepoRunOutcome.NotSealed, NotSealedReason.ChangeSetNotCommitted, VolumeIsFull));

        stopped.ConsecutiveFailures.ShouldBe(0);
        stopped.NextRunDue.ShouldNotBeNull().ShouldBeInRange(f.H.Time.UtcNow + Interval, f.H.Time.UtcNow + (Interval * 1.1));
        TemporaryFiles(f.H).ShouldBeEmpty();
        SealedChangeSets.FileNames(f.H).ShouldBe(["0000000001.changes"]);

        (await f.AdvanceToNextRunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        new SealedChangeSets(f.H).Last.ShouldBe(expected, ignoreOrder: true);
    }

    // The change is in the last record of a piece that is longer than its buffer, so lines of the report are in the temporary change set already when the end of
    // the piece is read. None of them gets into one that is committed.
    [TestMethod]
    public async Task PieceThatWasChanged_IsNoticedBeforeTheChangeSetIsCommitted()
    {
        const int Count = 60;

        var options = new RepoHousekeepingOptions
        {
            Report = new RepoReportOptions { MaxBufferedCandidates = Count - 1, PieceBufferSize = RepoReportPiece.MaxRecordLength },
        };

        await using var h = await CreateUnderPolicyAsync(options);
        var committed = await h.CommittedAsync(adds: Count);
        var steps = h.RecordSteps();

        h.At(RepoHousekeepingStep.DeletionsCarriedOut, () =>
        {
            string piece = TemporaryFiles(h).Single(n => new FileInfo(GetPath(n)).Length is (Count - 1) * RecordLength);
            FlipLowestBit(h.Directory.Directory.CombineFile(piece, PathOptions.None), ((Count - 1) * RecordLength) - 2);
        });

        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed, result.Sealed, result.CarryNumber)
            .ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.ChangeSetNotCommitted, null, null));

        result.Error.ShouldBeOfType<InvalidDataException>().Message.ShouldContain("of the run's report was changed");
        steps.ShouldContain(RepoHousekeepingStep.ChangeSetWriting);
        steps.ShouldNotContain(RepoHousekeepingStep.ChangeSetWritten);
        SealedChangeSets.FileNames(h).ShouldBeEmpty();
        TemporaryFiles(h).ShouldBeEmpty();

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        new SealedChangeSets(h).Last.ShouldBe(committed.Added.Select(ChangeSetLine.Added), ignoreOrder: true);

        string GetPath(string name) => h.Directory.Directory.CombineFile(name, PathOptions.None).PathExport;
    }

    private static void FlipLowestBit(IAbsoluteFilePath file, int position)
    {
        byte[] content = File.ReadAllBytes(file.PathExport);
        content[position] ^= 1;
        File.WriteAllBytes(file.PathExport, content);
    }

    private static List<string> TemporaryFiles(RepoHousekeepingTestHarness h) => [.. h.JournalFiles().Where(n => JournalTemporaryFile.IsName(n))];

    // A repository under a policy whose runs are made by a schedule, on a clock that the test moves, and write a piece for each candidate of their report. The
    // first run, which starts the base of the target, has been made.
    private sealed class ScheduledRuns : IAsyncDisposable
    {
        private readonly Lock _sync = new();
        private readonly List<FileRepoRunResult> _results = [];

        private ScheduledRuns(RepoHousekeepingTestHarness h)
        {
            H = h;

            h.Owner.Events.HousekeepingRunCompleted += result =>
            {
                lock (_sync)
                    _results.Add(result);
            };
        }

        public RepoHousekeepingTestHarness H { get; }

        public static async Task<ScheduledRuns> CreateAsync(bool hasPolicy = true)
        {
            var owners = new RepoOwnerTestHarness();
            await owners.CreateRepositoryAsync();

            if (hasPolicy)
                owners.AttachPolicyOnDisk(BackupPolicyTestSupport.NewPolicy("local"));

            // The tests look at the change sets, which a reclaim would take away once the target has them.
            var work = new ScriptedBackupTargetWork();
            work.KeepEverything();

            var owner = owners.NewOwner(
                schedule: HousekeepingSchedule.Every(Interval), backupServices: new BackupPolicyTestSupport.RecordingProvider().ToServices(),
                backupTargetWork: work);

            var options = new RepoHousekeepingOptions
            {
                CarriedLineBufferSize = 1,
                RecordBufferSize = JournalCarryWriter.MinBufferSize,
                Report = new RepoReportOptions { MaxBufferedCandidates = 1, MaxOpenPieces = 2 },
            };

            var runs = new ScheduledRuns(Over(owners, owner, options));
            await owner.OpenAsync(create: false);
            (await runs.AdvanceToNextRunAsync()).SealedRun.ShouldBe(hasPolicy ? 1 : null);

            return runs;
        }

        // Moves the clock on to the time the next run is due, and waits for that run.
        public async Task<FileRepoRunResult> AdvanceToNextRunAsync()
        {
            int before = Results().Count;
            var due = H.Run.NextRunDue ?? throw new ShouldAssertException("No run is due.");

            H.Time.Advance(due > H.Time.UtcNow ? due - H.Time.UtcNow : TimeSpan.Zero);
            await RepoOwnerTestHarness.WaitUntilAsync(() => H.Scheduler!.ActiveRunCount is 0);

            var results = Results();
            results.Count.ShouldBe(before + 1);

            return results[^1];
        }

        // Makes what the next run reads and reports, and returns the lines that it comes to.
        public async Task<List<ChangeSetLine>> PrepareAsync(string read)
        {
            var files = H.CreateFiles(3);

            switch (read)
            {
                case "touches":
                    foreach (var file in files)
                        H.Layout.Touched.TryCreate(TouchMarker.ForVariant(file, "thumb")).ShouldBeTrue();

                    H.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                    return [.. files.Select(f => ChangeSetLine.VariantChanged(f, "thumb"))];

                case "journal":
                    await H.CommittedAsync(adds: 0, files);
                    H.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                    return [.. files.Select(ChangeSetLine.Deleted)];

                case "lost file of a late commit":
                    var late = await H.LostAsync(adds: 2, files[0]);
                    H.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                    (await AdvanceToNextRunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
                    await H.CommitLateAsync(late);
                    H.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                    return [.. late.Added.Select(ChangeSetLine.Added), ChangeSetLine.Deleted(files[0])];

                case "leftover lost file of a committed transaction":
                    var leftover = await H.LostAsync(adds: 2, files[0]);
                    H.WriteLost(
                        leftover.Id, H.UtcNow, isReported: false, [.. leftover.Added.Select(JournalLine.Add), JournalLine.Delete(files[0])]);
                    await H.CommitLateAsync(leftover);
                    H.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                    return [.. leftover.Added.Select(ChangeSetLine.Added), ChangeSetLine.Deleted(files[0])];

                case "lost file":
                    H.WriteLost(JournalTransactionId.Create(), H.UtcNow, isReported: false, [.. files.Select(JournalLine.Add)]);
                    var other = await H.CommittedAsync(adds: 1);
                    H.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                    return [.. files.Select(ChangeSetLine.Indeterminate), ChangeSetLine.Added(other.File)];

                case "lost file that the run writes":
                    var lost = await H.LostAsync(adds: 3);
                    H.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
                    return [.. lost.Added.Select(ChangeSetLine.Indeterminate)];

                case "waiting file with deletions":
                    WriteWaiting(RecordContent([.. files.Select(JournalLine.Delete)]));
                    return [.. files.Select(ChangeSetLine.Deleted)];

                case "waiting file with kept files":
                    WriteWaiting(RecordContent([.. files.Select(JournalLine.Keep)]));
                    return [.. files.Select(ChangeSetLine.Resolved)];

                default:
                    WriteWaiting([.. RecordContent([.. files.Select(JournalLine.Delete)]), .. "garbage\n"u8]);
                    return [.. files.Select(ChangeSetLine.Indeterminate)];
            }
        }

        public void WriteWaiting(byte[] content)
        {
            H.WriteWaiting(JournalWaitingFileName.ForRun(H.UtcNow, 7), content);
            H.NoteWaitingDays();
            H.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
        }

        public ValueTask DisposeAsync() => H.DisposeAsync();

        private List<FileRepoRunResult> Results()
        {
            lock (_sync)
                return [.. _results];
        }
    }
}
