using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// What the change sets of the runs come to for a file whose transaction or lost file an interrupted run left half consumed, and what the report goes by where a
// lost file is held or is one that the run itself writes.
[PrefixTestClass]
public sealed class RepoHousekeepingReportReviewTests
{
    // A lost file that an interrupted run had written is resolved and deleted by the second step, while the lines of its transaction are still in the input.
    // The answer is the last word on the file: it is not to be reported as indeterminate again, and nobody is to be asked again.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileThatIsKept_WhoseLostTransactionIsStillInTheInput_IsReportedAsKept(bool restarts)
    {
        var resolver = new TestFileResolver();
        var h = await CreateUnderPolicyAsync(resolver: resolver);

        try
        {
            var changeSets = new SealedChangeSets(h);
            var kept = h.CreateFile();
            await h.LostAsync(adds: 0, kept);

            h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
            await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
            h.Run.StepHook = null;
            h.LostFiles().Count.ShouldBe(1);

            if (restarts)
            {
                h = await h.RestartAsync();
            }

            h.Time.Advance(TimeSpan.FromHours(1));
            string said = string.Empty;

            for (int i = 0; i < 3; i++)
            {
                await h.CommittedAsync(adds: 1);
                await h.RunToCompletionAsync(RepoRunCutOff.None);

                // What the report says of the file, from the run on that has the answer.
                if (resolver.Calls.Count > 0)
                    said += string.Concat(changeSets.Last.Where(l => l.FileGuid == kept).Select(l => (char)l.Kind));
            }

            (said, resolver.Calls.Count, h.LostFiles().Count).ShouldBe(("R", 1, 0));
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // The lost file of a transaction that has committed, written by an interrupted run and damaged since. The run that reads the transaction reports its file as
    // added, and nothing that happened after that makes the file uncertain again.
    [TestMethod]
    public async Task FileOfACommittedTransaction_WhoseLeftoverLostFileIsDamaged_StaysReportedAsAdded()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.LostAsync(adds: 1);

        h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
        h.Run.StepHook = null;

        await h.CommitLateAsync(tx);
        string name = h.LostFiles().ShouldHaveSingleItem();
        File.AppendAllText(h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, "garbage\n");

        for (int i = 0; i < 4; i++)
        {
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }

        string said = string.Concat(changeSets.All.SelectMany(c => c.Lines).Where(l => l.FileGuid == tx.File).Select(l => (char)l.Kind));
        said.ShouldEndWith("T");
    }

    // A run whose input comes to no line at all has an empty report. It has to be consumed without a change set: refused, the same input would be read
    // again by every run.
    [TestMethod]
    public async Task ReportWithNoLine_IsNotSealed_AndItsInputIsConsumed()
    {
        await using var h = await CreateUnderPolicyAsync();
        await h.RolledBackAsync();

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);
        (result.InputLines, result.Sealed, result.CarryNumber is not null).ShouldBe((3, null, true));
        SealedChangeSets.FileNames(h).ShouldBeEmpty();
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();
    }

    // What keeps it from being deleted may keep it from being read, and it is not needed any more.
    [TestMethod]
    public async Task LostFileOfALateCommit_ThatWasActedOnAndIsHeld_StopsNoLaterRun()
    {
        RepoOwnerTestHarness.RequireWindows("A handle that shares nothing keeps a deletion and a reading out");

        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.LostAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        await h.CommitLateAsync(tx);

        string path = h.Directory.LostDirectory.CombineFile(h.LostFiles().ShouldHaveSingleItem(), PathOptions.None).PathExport;
        FileStream? held = null;

        try
        {
            h.At(RepoHousekeepingStep.LostFileDeleting, () => held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None));
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesNotDeleted.ShouldBe(1);
            changeSets.Last.ShouldBe([ChangeSetLine.Added(tx.File)]);

            var committed = await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File)]);
        }
        finally
        {
            held?.Dispose();
        }
    }

    // A file that a lost transaction added and a committed one deleted, both in one input, with no resolver: nothing is left to resolve.
    [TestMethod]
    [DataRow(1)]
    [DataRow(1024)]
    public async Task LostFileThatTheRunWrites_WhoseFileTheSameRunDeletes_IsTidiedAway(int buffer)
    {
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { CarriedLineBufferSize = buffer });
        var changeSets = new SealedChangeSets(h);
        var tx = await h.LostAsync(adds: 1);
        await h.CommittedAsync(adds: 0, tx.File);

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([ChangeSetLine.Deleted(tx.File)]);
        h.LostFiles().ShouldBeEmpty();
    }

    // The leftover lost file of a committed transaction that could not be deleted. The C in the carry is what tells the next session that it is not that of a
    // lost transaction, whose files would be indeterminate again.
    [TestMethod]
    public async Task FileOfACommittedTransaction_WhoseLeftoverLostFileCannotBeDeleted_StaysReportedAsAdded_AfterARestart()
    {
        var h = await CreateUnderPolicyAsync();

        try
        {
            var changeSets = new SealedChangeSets(h);
            var tx = await h.LostAsync(adds: 1);

            h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
            await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
            h.Run.StepHook = null;
            await h.CommitLateAsync(tx);

            h.At(RepoHousekeepingStep.LostFileDeleting, () => throw new IOException("Something holds the file."));
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesNotDeleted.ShouldBe(1);
            h.LostFiles().Count.ShouldBe(1);

            h = await h.RestartAsync();

            for (int i = 0; i < 2; i++)
            {
                await h.CommittedAsync(adds: 1);
                await h.RunToCompletionAsync(RepoRunCutOff.None);
            }

            string.Concat(changeSets.All.SelectMany(c => c.Lines).Where(l => l.FileGuid == tx.File).Select(l => (char)l.Kind)).ShouldEndWith("T");
            h.LostFiles().ShouldBeEmpty();
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // The lines of a transaction can say that it was lost and has committed without saying what it did: here they are those that an instance which had lost the
    // lock appended to a segment of its own, above the carry of the owner, after a run of the owner had consumed the rest (the plan's 5.5). The lost file is
    // then all that names the files.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LostFile_ThatHoldsMoreThanTheLinesOfItsCommittedTransaction_IsReportedBeforeItIsDeleted(bool isReported)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (id, added, deleted) = (JournalTransactionId.Create(), h.CreateFile(), h.CreateFile());

        h.WriteLost(id, h.UtcNow, isReported, JournalLine.Add(added), JournalLine.Delete(deleted));
        h.WriteSegment(3, JournalSegmentLine.Lost(id, h.UtcNow), JournalSegmentLine.Committed(id, h.UtcNow));

        for (int i = 0; i < 3; i++)
        {
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }

        var lines = changeSets.All.SelectMany(c => c.Lines).ToList();
        h.LostFiles().ShouldBeEmpty();
        lines.ShouldContain(ChangeSetLine.Added(added));
        lines.ShouldContain(ChangeSetLine.Deleted(deleted));
        h.WhereIs(deleted).ShouldBe("retained");
    }

    // The same with a lost file that is damaged. No line of it is acted on, and it is all that names the files, so it is not deleted: it stays a lost file.
    [TestMethod]
    public async Task DamagedLostFile_OfACommittedTransactionWithNoOtherLineOfItsFiles_StaysALostFile()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (id, added) = (JournalTransactionId.Create(), h.CreateFile());

        string name = h.WriteLost(id, h.UtcNow, isReported: false, JournalLine.Add(added));
        File.AppendAllText(h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, "garbage\n");
        h.WriteSegment(3, JournalSegmentLine.Lost(id, h.UtcNow), JournalSegmentLine.Committed(id, h.UtcNow));
        int damaged = 0;

        for (int i = 0; i < 3; i++)
        {
            await h.CommittedAsync(adds: 1);
            damaged += (int)(await h.RunToCompletionAsync(RepoRunCutOff.None)).DamagedLostFiles;
        }

        h.LostFiles().Count.ShouldBe(1);
        damaged.ShouldBeGreaterThan(0);
        changeSets.All.SelectMany(c => c.Lines).ShouldContain(ChangeSetLine.Indeterminate(added));
    }

    // The commit line is one that an instance without the lock appended, so this session was never told of it and still holds the transaction as lost. Its files
    // leave the set with the run that consumes the lines: left there, they would keep every lost file that lists one of them from being resolved.
    [TestMethod]
    public async Task LostTransaction_WhoseCommitTheSessionWasNeverToldOf_IsForgotten_WhenItsLinesAreConsumed()
    {
        await using var h = await CreateUnderPolicyAsync();
        var tx = await h.LostAsync(adds: 1);
        h.WriteSegment(3, JournalSegmentLine.Committed(tx.Id, h.UtcNow));
        h.Journal.IsInMemory(tx.Id).ShouldBeTrue();

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        new SealedChangeSets(h).Last.ShouldBe([ChangeSetLine.Added(tx.File)]);
        (h.Journal.IsInMemory(tx.Id), h.Set().Count).ShouldBe((false, 0));
    }

    // The same through damage: an interrupted run has written the lost file, whole, before a line of the transaction in the journal becomes unreadable. Then
    // the commit arrives.
    [TestMethod]
    public async Task LostFile_ThatHoldsAnAddWhoseOwnLineIsDamaged_IsReportedBeforeItIsDeleted()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.LostAsync(adds: 2);

        h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
        h.Run.StepHook = null;

        string path = Directory.GetFiles(h.Directory.Directory.PathExport, "*.log").Single(f => ReadShared(f).Contains("\nA ", StringComparison.Ordinal));
        string content = ReadShared(path);
        int at = content.IndexOf("\nA ", StringComparison.Ordinal) + 1;

        using (var file = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            file.Position = at;
            file.WriteByte((byte)'?');
        }

        // The run finds the damage and ends the session, and the next session makes the transaction lost again.
        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.Failed);
        await h.Owner.EnsureLockAsync();
        await h.CommitLateAsync(tx);

        for (int i = 0; i < 3; i++)
        {
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }

        var last = changeSets.All.SelectMany(c => c.Lines).Where(l => tx.Added.Contains(l.FileGuid)).GroupBy(l => l.FileGuid)
            .ToDictionary(g => g.Key, g => g.Last().Kind);

        tx.Added.Select(file => last.TryGetValue(file, out var kind) ? $"{(char)kind}" : "never").ShouldBe(["T", "T"]);
    }

    // A due lost file waits while the lines of its transaction are in the input: for as long as no run can seal, and no longer.
    [TestMethod]
    public async Task LostFile_ThatWaitsForItsTransactionToBeConsumed_IsResolvedOnceARunHasSealed()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateUnderPolicyAsync(resolver: resolver);
        var kept = h.CreateFile();
        await h.LostAsync(adds: 0, kept);

        h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
        h.Run.StepHook = null;
        h.Time.Advance(TimeSpan.FromHours(1));

        for (int i = 0; i < 3; i++)
        {
            h.At(RepoHousekeepingStep.ChangeSetWriting, () => throw new IOException("The volume is full."));
            (await h.RunAsync(RepoRunCutOff.None)).LostFilesWaiting.ShouldBe(1);
        }

        h.Run.StepHook = null;
        resolver.Calls.ShouldBeEmpty();
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesWaiting.ShouldBe(1);

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesResolved.ShouldBe(1);
        new SealedChangeSets(h).Last.ShouldBe([ChangeSetLine.Resolved(kept)]);
        (h.LostFiles().Count, resolver.Calls.Count).ShouldBe((0, 1));
    }

    // What the message of the run says to look for has been taken away. The next run of the same session has to seal, as it does after any other reason.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HighestNumberThereIs_StopsTheSealOnlyUntilTheFileThatNamesItIsGone(bool restarts)
    {
        var h = await CreateUnderPolicyAsync();

        try
        {
            var file = h.Layout.Backup.SequenceFile;
            BackupKeyFile.Write(file, new BackupSequenceFile(new ChangeSetReference(BackupText.MaxRun, Guid.NewGuid())).GetContent());
            var committed = await h.CommittedAsync(adds: 1);
            (await h.RunAsync(RepoRunCutOff.None)).NotSealed.ShouldBe(NotSealedReason.NumbersExhausted);

            file.Delete();

            if (restarts)
                h = await h.RestartAsync();

            var result = await h.RunAsync(RepoRunCutOff.None);
            (result.Outcome, result.NotSealed, result.Sealed?.Run).ShouldBe((RepoRunStepsOutcome.Completed, NotSealedReason.None, 1));
            new SealedChangeSets(h).Last.ShouldBe([ChangeSetLine.Added(committed.File)]);
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // The group of a deleted file is moved by the run before the report looks for it. The message has to name the directory that cannot be listed.
    [TestMethod]
    public async Task GroupThatCannotBeListed_InTheRetainedDirectory_IsNamedWhereItIs()
    {
        await using var h = await CreateUnderPolicyAsync();
        var file = h.CreateFile();
        await h.CommittedAsync(adds: 0, file);
        IDisposable? denied = null;

        try
        {
            h.At(RepoHousekeepingStep.DeletionsCarriedOut, () => denied = JournalTestSupport.DenyAccess(h.Layout.GetRetainedGroupDirectory(file)));
            var result = await h.RunAsync(RepoRunCutOff.None);

            (result.NotSealed, h.WhereIs(file)).ShouldBe((NotSealedReason.GroupUnreadable, "retained"));
            result.Error.ShouldNotBeNull().Message.ShouldContain(h.Layout.GetRetainedGroupDirectory(file).PathDisplay);
        }
        finally
        {
            denied?.Dispose();
        }

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        new SealedChangeSets(h).Last.ShouldBe([ChangeSetLine.Deleted(file)]);
    }

    // A run that is stopped at any point between the reading of such a lost file and the deletion of it, or right after: the next one says the same.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LostFile_ThatHoldsMoreThanTheLines_IsReported_WhereverTheRunThatReadsItIsStopped(bool restarts)
    {
        RepoHousekeepingStep[] steps =
        [
            RepoHousekeepingStep.InputRead, RepoHousekeepingStep.DeletionsCarriedOut, RepoHousekeepingStep.ChangeSetCommitted, RepoHousekeepingStep.CarryWritten,
            RepoHousekeepingStep.CarryMoved, RepoHousekeepingStep.InputDeleted, RepoHousekeepingStep.LostFileDeleting, RepoHousekeepingStep.FilesDeleted,
        ];

        foreach (var step in steps)
        {
            var h = await CreateUnderPolicyAsync();

            try
            {
                var changeSets = new SealedChangeSets(h);
                var (id, added, deleted) = (JournalTransactionId.Create(), h.CreateFile(), h.CreateFile());

                h.WriteLost(id, h.UtcNow, isReported: true, JournalLine.Add(added), JournalLine.Delete(deleted));
                h.WriteSegment(3, JournalSegmentLine.Lost(id, h.UtcNow), JournalSegmentLine.Committed(id, h.UtcNow));

                // Something that the owner knows of, for which the run cuts.
                await h.CommittedAsync(adds: 1);

                h.CrashAt(step);
                await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
                h.Run.StepHook = null;

                if (restarts)
                    h = await h.RestartAsync();

                for (int i = 0; i < 2; i++)
                {
                    await h.CommittedAsync(adds: 1);
                    await h.RunToCompletionAsync(RepoRunCutOff.None);
                }

                string at = $"stopped at {step}";
                string.Concat(Said(changeSets, added).Distinct()).ShouldBe("T", at);
                string.Concat(Said(changeSets, deleted).Distinct()).ShouldBe("D", at);
                (h.LostFiles().Count, h.WhereIs(deleted)).ShouldBe((0, "retained"), at);
            }
            finally
            {
                await h.DisposeAsync();
            }
        }
    }

    // Damage is reported whatever the run does about the file (the plan's 5.1): the disk or whatever wrote to it is the application's to look after,
    // and once the file is deleted nothing else shows that there was any.
    [TestMethod]
    public async Task DamagedLostFile_ThatTheRunDeletes_IsReportedAsDamage()
    {
        await using var h = await CreateUnderPolicyAsync();
        await MakeLeftoverLostFileAsync(h, adds: 1, isDamaged: true);
        RepoOwnerTestHarness.DrainNotices(h.Owner);

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        h.LostFiles().ShouldBeEmpty();
        result.DamagedLostFiles.ShouldBe(1);
        RepoOwnerTestHarness.DrainNotices(h.Owner).ShouldContain(n => n.Kind == RepoOwnerNoticeKind.DamagedLostFile && n.IsLostFileDeleted);
    }

    // The limit of the rule. A line of the transaction that is left does not say that they all are: where one of them and the lost file are both damaged, the
    // lost file can be all that names a file, and is deleted like any other. That takes two separate damages, and nothing is built to limit what they cost.
    [TestMethod]
    public async Task DamagedLostFile_ThatNamesAFileWhoseOwnLineIsDamagedToo_IsDeleted_AndNoChangeSetHasThatFile()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);

        // The first run stops before it has sealed anything, so that no change set has the files yet.
        var tx = await h.LostAsync(adds: 2);
        h.WriteLost(tx.Id, h.UtcNow, isReported: false, [.. tx.Added.Select(JournalLine.Add)]);
        DamageLostFile(h);

        h.CrashAt(RepoHousekeepingStep.ClosedSegmentFlushed);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
        h.Run.StepHook = null;
        DamageFirstAdd(h);

        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.Failed);
        await h.Owner.EnsureLockAsync();
        await h.CommitLateAsync(tx);

        for (int i = 0; i < 3; i++)
        {
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }

        tx.Added.Select(file => Said(changeSets, file).Length > 0).ShouldBe([false, true], "whether any change set has the file");
        h.LostFiles().ShouldBeEmpty();
    }

    // The run that reads the lines is stopped with its carry in place and the damaged lost file still there, or cannot delete it. The next session finds the C
    // alone, and does not know that the lines said it all: the file is indeterminate once more, until the resolver has answered.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DamagedLostFile_ThatIsStillThereAfterARestart_IsResolved(bool isStopped)
    {
        var h = await CreateUnderPolicyAsync(resolver: new TestFileResolver());

        try
        {
            var changeSets = new SealedChangeSets(h);
            var tx = await MakeLeftoverLostFileAsync(h, adds: 1, isDamaged: true);

            if (isStopped)
            {
                h.CrashAt(RepoHousekeepingStep.CarryMoved);
                await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
            }
            else
            {
                h.At(RepoHousekeepingStep.LostFileDeleting, () => throw new IOException("Something holds the file."));
                await h.RunToCompletionAsync(RepoRunCutOff.None);
            }

            h = await h.RestartAsync();

            for (int i = 0; i < 3; i++)
            {
                await h.CommittedAsync(adds: 1);
                await h.RunToCompletionAsync(RepoRunCutOff.None);
                h.Time.Advance(TimeSpan.FromHours(1));
            }

            (Said(changeSets, tx.File)[^2..], h.LostFiles().Count).ShouldBe(("IR", 0));
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // A committed transaction whose L and C are in the input with its other lines, and whose lost file an interrupted run has written.
    private static async Task<Tx> MakeLeftoverLostFileAsync(RepoHousekeepingTestHarness h, int adds, bool isDamaged)
    {
        var tx = await h.LostAsync(adds);

        h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
        h.Run.StepHook = null;

        if (isDamaged)
            DamageLostFile(h);

        await h.CommitLateAsync(tx);
        return tx;
    }

    private static void DamageLostFile(RepoHousekeepingTestHarness h)
    {
        string name = h.LostFiles().ShouldHaveSingleItem();
        File.AppendAllText(h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, "garbage\n");
    }

    private static void DamageFirstAdd(RepoHousekeepingTestHarness h)
    {
        string path = Directory.GetFiles(h.Directory.Directory.PathExport, "*.log").Single(f => ReadShared(f).Contains("\nA ", StringComparison.Ordinal));
        int at = ReadShared(path).IndexOf("\nA ", StringComparison.Ordinal) + 1;

        using var file = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        file.Position = at;
        file.WriteByte((byte)'?');
    }

    // What the change sets say of a file, one after the other.
    private static string Said(SealedChangeSets changeSets, Guid file)
    {
        return string.Concat(changeSets.All.SelectMany(c => c.Lines).Where(l => l.FileGuid == file && l.VariantId is null).Select(l => (char)l.Kind));
    }

    private static string ReadShared(string path)
    {
        using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }
}
