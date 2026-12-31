using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;
using static FulcrumFS.RepoReportTestHarness;

namespace FulcrumFS;

// The verification of the fixes that followed the review of the report (see RepoReportReviewTests): that a failure of an input file is still one of that file
// while the report is sound, that no change of a piece gets past its checksum in any round of the merge, and what the failures of the other files that a run
// writes come to. How each such run backs off is in RepoReportFailureTests.
[PrefixTestClass]
public sealed class RepoReportFixReviewTests
{
    // The input file stops being readable between two of its lines, right after the report has written a piece without a failure.
    [TestMethod]
    [DataRow("waiting file")]
    [DataRow("lost file")]
    [DataRow("lost file of a late commit")]
    public async Task InputFileThatFailsBetweenTwoLines_WhileTheReportIsSound_IsStillTheOneThatIsNamed(string read)
    {
        await using var h = await CreateUnderPolicyAsync(Smallest);
        var changeSets = new SealedChangeSets(h);
        var files = h.CreateFiles(6);
        string path;
        RepoHousekeepingStep opening;

        if (read is "waiting file")
        {
            var name = JournalWaitingFileName.ForRun(h.UtcNow, 7);
            h.WriteWaiting(name, RecordContent([.. files.Select(JournalLine.Delete)]));
            h.NoteWaitingDays();
            path = name.GetFile(h.Directory.GetWaitingDayFolder(name.Time)).PathExport;
            opening = RepoHousekeepingStep.WaitingFileOpening;
        }
        else if (read is "lost file")
        {
            string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, [.. files.Select(JournalLine.Add)]);
            path = h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport;
            await h.CommittedAsync(adds: 1);
            opening = RepoHousekeepingStep.LostFileMapping;
        }
        else
        {
            var tx = await h.LostAsync(adds: 6);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            await h.CommitLateAsync(tx);
            path = h.Directory.LostDirectory.CombineFile(h.LostFiles().ShouldHaveSingleItem(), PathOptions.None).PathExport;
            opening = RepoHousekeepingStep.LostFileOpening;
        }

        byte[] content = File.ReadAllBytes(path);
        int sealedBefore = changeSets.All.Count;
        Exception? failure = null;

        h.At(opening, () =>
        {
            var report = GetReport(h.Run).ShouldNotBeNull();
            int writes = 0;

            report.WritingHook = _ =>
            {
                if (++writes is 2)
                    File.WriteAllBytes(path, content[..60]);

                failure = report.Failure;
            };
        });

        var result = await h.RunAsync(RepoRunCutOff.None);

        failure.ShouldBeNull();
        result.FirstUnreadableFile.ShouldNotBeNull().ShouldContain(Path.GetFileName(path));

        // A waiting file is left for a later run, and a run cannot do without a lost file.
        if (read is "waiting file")
            (result.Outcome, result.UnreadableWaitingFiles, changeSets.All.Count).ShouldBe((RepoRunStepsOutcome.Completed, 1, sealedBefore + 1));
        else
            (result.Outcome, result.NotSealed, result.UnreadableLostFiles, changeSets.All.Count)
                .ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.LostFileUnreadable, 1, sealedBefore));

        TemporaryFiles(h).ShouldBeEmpty();
        File.WriteAllBytes(path, content);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.Count(l => l.Kind is not ChangeSetLineKind.VariantChanged).ShouldBeGreaterThanOrEqualTo(6);
    }

    // At every write of the sort, the pieces of the merge rounds included, every piece that is complete and that nothing has open is changed in turn. Each change
    // keeps the length or cuts it, and leaves whole records in order where it can: another piece in its place is one that this sort itself wrote.
    [TestMethod]
    [DataRow("one bit")]
    [DataRow("another piece")]
    [DataRow("one record less")]
    [DataRow("empty")]
    public void PieceThatWasChanged_InAnyRoundOfTheMerge_NeverLetsTheSortEnd(string change)
    {
        const int RecordLength = 18;

        var h = new RepoReportTestHarness();
        var random = new Random(5);
        var options = new RepoReportOptions { MaxBufferedCandidates = 4, MaxOpenPieces = 2, PieceBufferSize = RepoReportPiece.MaxRecordLength };
        var candidates = Enumerable.Range(0, 18).Select(_ => Deleted(Guid.NewGuid())).ToList();
        int changes = 0;
        int inRounds = 0;

        for (int target = 0; ; target++)
        {
            var sort = new RepoReportSort(h.Directory, options, CancellationToken.None);
            var kept = new List<byte[]>();
            var written = new List<string>();
            int place = 0;
            bool isChanged = false;

            void Look(string? current)
            {
                foreach (string name in h.FileNames())
                {
                    if (name == current || isChanged)
                        continue;

                    string path = h.Directory.CombineFile(name, PathOptions.None).PathExport;
                    byte[] content;

                    try
                    {
                        // Not one that is being read from or written to.
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                        content = new byte[stream.Length];
                        stream.ReadExactly(content);
                    }
                    catch (IOException)
                    {
                        continue;
                    }

                    if (place++ == target)
                    {
                        byte[] changed = [.. content];

                        switch (change)
                        {
                            case "one bit":
                                changed[random.Next(changed.Length)] ^= (byte)(1 << random.Next(8));
                                break;

                            case "another piece":
                                changed = kept.Find(k => k.Length == content.Length && !k.SequenceEqual(content)) ?? changed;
                                break;

                            case "one record less":
                                changed = changed[..^RecordLength];
                                break;

                            default:
                                changed = [];
                                break;
                        }

                        if (!changed.SequenceEqual(content))
                        {
                            File.WriteAllBytes(path, changed);
                            isChanged = true;

                            if (written.IndexOf(name) >= 5)
                                inRounds++;
                        }
                    }

                    kept.Add(content);
                }
            }

            sort.WritingHook = file =>
            {
                if (!written.Contains(file.Name))
                    written.Add(file.Name);

                Look(file.Name);
            };

            bool hasEnded = false;

            try
            {
                foreach (var candidate in candidates)
                    sort.Add(candidate);

                sort.Complete();

                while (sort.TryRead(out _))
                {
                }

                hasEnded = true;
            }
            catch (InvalidDataException ex)
            {
                sort.Failure.ShouldBeSameAs(ex);
            }

            hasEnded.ShouldBe(!isChanged, $"place {target}");
            h.FileNames().ShouldBeEmpty();

            if (isChanged)
                changes++;
            else if (target >= place)
                break;
        }

        // How many places have another piece to put there depends on the order of the names, which are random.
        changes.ShouldBeGreaterThan(5);
        inRounds.ShouldBeGreaterThan(0);
    }

    // The failure is not taken for one of the waiting file: a run that went on would seal its change set before the consume step finds the carry closed, and every
    // further run on that volume would seal the same lines again.
    [TestMethod]
    public async Task CarryThatCannotBeWritten_WhileAWaitingFileIsRead_FailsTheRun_BeforeItSeals()
    {
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { RecordBufferSize = JournalCarryWriter.MinBufferSize });
        var deleted = h.CreateFile();

        // The deletions of files that an open transaction is adding are carried on.
        var tx = await h.OpenAsync(adds: 4);
        h.WriteWaiting(
            JournalWaitingFileName.ForRun(h.UtcNow, 7), RecordContent([JournalLine.Delete(deleted), .. tx.Added.Select(JournalLine.Delete)]));
        h.NoteWaitingDays();

        var found = new List<string>();

        for (int i = 0; i < 2; i++)
        {
            h.At(RepoHousekeepingStep.WaitingFileOpening, () => MakeCarryReadOnly(h.Run));

            try
            {
                var result = await h.RunAsync(RepoRunCutOff.None);
                found.Add($"{result.Outcome}, {result.UnreadableWaitingFiles} unreadable waiting files");
            }
            catch (InvalidOperationException ex)
            {
                found.Add($"thrown {ex.GetType().Name}: {ex.Message}");
            }

            found.Add($"{new SealedChangeSets(h).All.Count} change sets, {TemporaryFiles(h).Count} temporary files");
        }

        found.ShouldBe(["Failed, 0 unreadable waiting files", "0 change sets, 0 temporary files", "Failed, 0 unreadable waiting files", "0 change sets, 0 temporary files"]);
    }

    // Once the carry can be written, everything is reported and carried as if nothing had been.
    [TestMethod]
    public async Task CarryThatCouldNotBeWritten_WhileAWaitingFileWasRead_LosesNothing()
    {
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { RecordBufferSize = JournalCarryWriter.MinBufferSize });
        var deleted = h.CreateFile();
        var tx = await h.OpenAsync(adds: 4);
        h.WriteWaiting(
            JournalWaitingFileName.ForRun(h.UtcNow, 7), RecordContent([JournalLine.Delete(deleted), .. tx.Added.Select(JournalLine.Delete)]));
        h.NoteWaitingDays();
        h.At(RepoHousekeepingStep.WaitingFileOpening, () => MakeCarryReadOnly(h.Run));

        await h.RunAsync(RepoRunCutOff.None);

        h.WaitingFiles().Count.ShouldBe(1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        new SealedChangeSets(h).Last.ShouldBe([ChangeSetLine.Deleted(deleted)]);
        h.ReleasedDeletions().ShouldBe(tx.Added, ignoreOrder: true);
        (h.WaitingFiles().Count, TemporaryFiles(h).Count).ShouldBe((0, 0));
    }

    // The same for the file that the released deletions are written out to: the run does not say that the lost file could not be read.
    [TestMethod]
    public async Task DeletionsThatCannotBeWrittenOut_WhileALostFileIsRead_AreNotBlamedOnTheLostFile()
    {
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { CarriedLineBufferSize = 1 });
        var late = await h.LostAsync(adds: 1, h.CreateFiles(2));
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        await h.CommitLateAsync(late);
        await h.CommittedAsync(adds: 0, h.CreateFiles(3));

        // An append to a file that is not there any more fails, on every platform.
        h.At(RepoHousekeepingStep.LostFileOpening, () => GetField<JournalRecordFileWriter>(h.Run, "_spoolFile").TemporaryFile.Delete());

        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed, result.UnreadableLostFiles, result.FirstUnreadableFile)
            .ShouldBe((RepoRunStepsOutcome.Failed, NotSealedReason.None, 0, null));
    }

    // The same without a policy: no deletion of the journal or of the lost file is lost.
    [TestMethod]
    public async Task DeletionsThatCouldNotBeWrittenOut_WhileALostFileWasRead_AreCarriedOutAllTheSame()
    {
        await using var h = await CreateAsync(new RepoHousekeepingOptions { CarriedLineBufferSize = 1 });
        var (ofLate, ofJournal) = (h.CreateFiles(3), h.CreateFiles(3));
        var late = await h.LostAsync(adds: 1, ofLate);
        await h.RunToCompletionAsync(RepoRunCutOff.Everything);
        await h.CommitLateAsync(late);
        await h.CommittedAsync(adds: 0, ofJournal);

        // An append to a file that is not there any more fails, on every platform.
        h.At(RepoHousekeepingStep.LostFileOpening, () => GetField<JournalRecordFileWriter>(h.Run, "_spoolFile").TemporaryFile.Delete());

        (await h.RunAsync(RepoRunCutOff.Everything)).Outcome.ShouldBe(RepoRunStepsOutcome.Failed);
        await h.RunToCompletionAsync(RepoRunCutOff.Everything);

        ofLate.Concat(ofJournal).Select(h.WhereIs).ShouldAllBe(w => w == "gone");
        h.WhereIs(late.File).ShouldBe("files");
    }

    private static RepoHousekeepingOptions Smallest => new()
    {
        RecordBufferSize = JournalReader.MinBufferSize,
        Report = new RepoReportOptions { MaxBufferedCandidates = 1, MaxOpenPieces = 2 },
    };

    private static List<string> TemporaryFiles(RepoHousekeepingTestHarness h) => [.. h.JournalFiles().Where(n => JournalTemporaryFile.IsName(n))];
}
