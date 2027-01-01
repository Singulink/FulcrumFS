using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.PolicyCallTestSupport;

namespace FulcrumFS;

// The detach of the backup policy (the plan's 9.1): what it makes of everything that waited for the targets, an interruption at each of its steps, and what a run
// and the next call about the policy make of one that was interrupted. The runs are real, and the work on the targets is scripted.
[PrefixTestClass]
public sealed class RepoOwnerDetachTests
{
    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _delay = TimeSpan.FromDays(7);

    // Every step at which a detach can stop once it has begun, in their order.
    private static readonly RepoOwnerStep[] _steps =
    [
        RepoOwnerStep.PolicyInfoFileMoved, RepoOwnerStep.DetachBegun, RepoOwnerStep.DetachCut, RepoOwnerStep.DetachCarryWritten, RepoOwnerStep.DetachWaitingFileMoved,
        RepoOwnerStep.DetachCarryMoved, RepoOwnerStep.DetachInputDeleted, RepoOwnerStep.DetachSequenceFileReady, RepoOwnerStep.DetachChangeSetsRemoved,
        RepoOwnerStep.DetachBackupRemoved, RepoOwnerStep.DetachEnded,
    ];

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- What it makes of what waited ---

    [TestMethod]
    public async Task Detach_MakesEveryDeletionThatWaitedOneOfTheRemovalRule_AndLeavesEveryTransactionAsItIs()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        var session = s.Owner.SessionId;
        s.Owner.TakeRunDue();
        var result = await s.Owner.RemoveBackupPolicyAsync(Token);

        // A run is to act on what the carry holds: the transaction that is committed.
        (s.Owner.RunDue, s.Owner.Journal.GetRunWork([]).CarryHoldsWork).ShouldBe((RepoRunDue.LeftByOperation, true));

        (result.Changed, result.Attached, result.TargetsAdded.Count).ShouldBe((true, false, 0));
        result.TargetsRemoved.ShouldBe(["local", "offsite"]);
        result.ChainsLeftOpen.ShouldBeEmpty();
        s.Work.Closings.Select(c => c.TargetId).ShouldBe(["local", "offsite"], ignoreOrder: true);

        s.ShouldBeDetached();
        s.Owner.SessionId.ShouldBe(session);
        s.Owner.BackupTargets.GetStatuses().ShouldBeEmpty();

        // What was reported and what was released is in one waiting file of now, and the carry has nothing but the lines of transactions.
        s.Run.WaitingDeletions().ShouldBe([s.Retained, s.Stuck, s.WaitingForAdd], ignoreOrder: true);
        s.Run.WaitingFiles().ShouldHaveSingleItem().ShouldStartWith($"{s.Run.UtcNow:yyyyMMdd}/{s.Run.UtcNow:yyyyMMdd}");
        s.Run.CarryLines().ShouldAllBe(l => !l.Transaction.IsDefault);
        s.Run.HeldWaitingDays().ShouldBe([s.Run.Today]);
        (s.Run.Kinds(s.Open), s.Run.Kinds(s.Staged)).ShouldBe(("A", "ADS"));

        // The rule counts from the detach. What had been deleted and reported to nobody counts from its commit.
        s.Repo.Time.Advance(_delay - TimeSpan.FromMinutes(1));
        await s.CompleteTransactionsAsync();
        (await s.CallAsync()).HasBackupPolicy.ShouldBeFalse();
        s.WhereAre(s.Retained, s.Stuck, s.Unreported, s.WaitingForAdd).ShouldBe(["retained", "files, marked", "files", "files"]);

        s.ReleaseStuck();
        s.Repo.Time.Advance(TimeSpan.FromMinutes(2));
        await s.CallAsync();
        s.WhereAre(s.Retained, s.Stuck, s.Unreported, s.WaitingForAdd).ShouldAllBe(w => w == "gone");
        s.WhereAre(s.DeletedByStaged, s.Staged.File, s.Kept).ShouldBe(["files", "files", "files"]);

        s.Repo.Time.Advance(_delay);
        await s.CallAsync();
        s.WhereAre(s.DeletedByStaged, s.Staged.File, s.Kept).ShouldBe(["gone", "files", "files"]);
        s.Run.WaitingFiles().ShouldBeEmpty();
        SealedChangeSets.FileNames(s.Layout).ShouldBeEmpty();
    }

    // Under the manual rule nothing goes until a run is told to remove it. A run without a cut-off acts on a released deletion, which a detach therefore leaves none of.
    [TestMethod]
    public async Task Detach_UnderTheManualRule_KeepsWhatWaited_UntilARunIsToldToRemoveIt()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        await s.Owner.RemoveBackupPolicyAsync(Token);
        s.ReleaseStuck();
        await s.CompleteTransactionsAsync();
        s.Repo.Time.Advance(TimeSpan.FromDays(400));

        for (int i = 0; i < 2; i++)
            await s.CallAsync();

        s.WhereAre(s.Retained, s.Stuck, s.Unreported, s.WaitingForAdd).ShouldBe(["retained", "files, marked", "files", "files"]);

        await s.CallAsync(RepoRunCutOff.At(s.Run.UtcNow));
        s.WhereAre(s.Retained, s.Stuck, s.Unreported, s.WaitingForAdd).ShouldAllBe(w => w == "gone");
    }

    // --- Interruptions ---

    public static IEnumerable<object[]> Interruptions =>
        from step in _steps
        from isRestarted in new[] { false, true }
        from hasServices in new[] { false, true }
        where hasServices || isRestarted
        select new object[] { step.ToString(), isRestarted, hasServices };

    // The next run finishes it before it does anything else, in the same instance or in one of another process, with backup services or without. What becomes of the
    // files is the same as without the interruption, but for the transactions, which a restart ends.
    [TestMethod]
    [DynamicData(nameof(Interruptions))]
    public async Task Detach_InterruptedAtAStep_IsFinishedByTheNextRun(string interruptedAt, bool isRestarted, bool hasServices)
    {
        var step = Enum.Parse<RepoOwnerStep>(interruptedAt);
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        InterruptAt(s.Owner, step);
        s.Owner.TakeRunDue();
        await Should.ThrowAsync<InterruptedException>(() => s.Owner.RemoveBackupPolicyAsync(Token));

        // The write of the flag had arrived, and the instance has given its session up, since it does not know that. The next session start makes a run due, and where
        // the session goes on the call has.
        s.Owner.IsLockHeld.ShouldBe(step is not RepoOwnerStep.PolicyInfoFileMoved);
        s.Owner.RunDue.ShouldBe(s.Owner.IsLockHeld ? RepoRunDue.LeftByOperation : 0);

        if (step is not RepoOwnerStep.DetachEnded)
            Flags(s.Layout).ShouldBe((true, true));

        s.Owner.StepHook = null;

        if (isRestarted)
            await s.RestartAsync(hasServices);
        else
            await s.Owner.EnsureLockAsync(Token);

        if (step is not RepoOwnerStep.DetachEnded || !isRestarted)
            (s.Owner.IsDetaching, s.Owner.HasBackupPolicy, s.Owner.BackupPolicy).ShouldBe((true, true, null));

        bool hasSession = !isRestarted && step is not RepoOwnerStep.PolicyInfoFileMoved;
        var result = await s.CallAsync();

        // The same run closes the chains, as long as their files are there or the instance has read them, and can say nothing to a target without services.
        int closed = hasServices && (!isRestarted || step < RepoOwnerStep.DetachBackupRemoved) ? 2 : 0;
        await RepoOwnerTestHarness.WaitUntilAsync(() => s.Work.Closings.Count == closed);
        (result.HasBackupPolicy, result.SealedRun, result.Targets.Count).ShouldBe((false, null, 0));
        s.ShouldBeDetached();

        // Whatever was filed twice names the same files.
        s.Run.WaitingDeletions().ShouldBeSubsetOf([s.Retained, s.Stuck, s.WaitingForAdd, s.Unreported]);

        foreach (var file in new[] { s.Retained, s.Stuck, s.WaitingForAdd })
            s.Run.WaitingDeletions().ShouldContain(file);

        s.WhereAre(s.Retained, s.Unreported, s.Kept).ShouldBe(["retained", "files", "files"]);

        if (hasSession)
            await s.CompleteTransactionsAsync();

        s.ReleaseStuck();
        s.Repo.Time.Advance(_delay + TimeSpan.FromMinutes(1));
        await s.CallAsync();
        s.WhereAre(s.Retained, s.Stuck, s.Unreported, s.WaitingForAdd).ShouldAllBe(w => w == "gone");
        s.WhereAre(s.Kept, s.Staged.File).ShouldBe(["files", "files"]);
        s.Run.LostFiles().Count.ShouldBe(hasSession ? 0 : 1);
    }

    // Runs under each removal rule, after a detach that stopped with the deletions filed and the change sets still there, so that it files them twice.
    [TestMethod]
    [DataRow("after")]
    [DataRow("at commit")]
    [DataRow("once backed up")]
    [DataRow("manual")]
    public async Task Detach_ThatIsFinishedByARun_LeavesTheFilesToTheRemovalRuleOfTheInstance(string rule)
    {
        DateTimeOffset? backedUp = null;

        var removal = rule switch
        {
            "after" => DeletedFileRemoval.After(_delay),
            "at commit" => DeletedFileRemoval.AtCommit,
            "manual" => DeletedFileRemoval.Manual,
            _ => DeletedFileRemoval.OnceBackedUp(_ => new(backedUp)),
        };

        await using var s = await Scene.CreateAsync(removal);
        InterruptAt(s.Owner, RepoOwnerStep.DetachInputDeleted);
        await Should.ThrowAsync<InterruptedException>(() => s.Owner.RemoveBackupPolicyAsync(Token));
        await s.RestartAsync(hasServices: false);

        await s.CallAsync();
        s.ShouldBeDetached();
        bool isRemoved = rule is "at commit";
        s.WhereAre(s.Retained, s.Unreported).ShouldAllBe(w => (w == "gone") == isRemoved);

        s.Repo.Time.Advance(_delay + TimeSpan.FromMinutes(1));
        backedUp = s.Repo.Time.UtcNow;
        s.Repo.Time.Advance(TimeSpan.FromMinutes(1));
        await s.CallAsync();
        isRemoved = rule is not "manual";
        s.WhereAre(s.Retained, s.Unreported).ShouldAllBe(w => (w == "gone") == isRemoved, rule);

        // The restart has rolled back the transaction that was adding the last one.
        s.WhereAre(s.Kept, s.WaitingForAdd).ShouldBe(["files", "gone"]);
    }

    // It is finished before the policies are compared. The file of the old one can still be there, and the run after a call that went by it would remove the policy.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PolicyThatIsSet_AfterADetachThatWasInterruptedAtAnyStep_IsAttached_AlsoIfItIsTheOldOne(bool isRestarted)
    {
        foreach (var step in _steps)
        {
            // The policy file is read by nobody then, so one other policy is enough.
            bool isOther = step is RepoOwnerStep.DetachCarryMoved;
            await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
            var old = s.Owner.BackupPolicy.ShouldNotBeNull();
            var chains = new[] { "local", "offsite" }.Select(t => CursorChain(s.Layout, t).ShouldNotBeNull()).ToArray();
            InterruptAt(s.Owner, step);
            await Should.ThrowAsync<InterruptedException>(() => s.Owner.RemoveBackupPolicyAsync(Token));
            s.Owner.StepHook = null;

            if (isRestarted)
                await s.RestartAsync();

            var policy = isOther ? NewPolicy("third") : old;
            var result = await s.Owner.SetBackupPolicyAsync(policy, BackupPolicyChanges.None, Token);

            (result.Changed, result.Attached).ShouldBe((true, true), step.ToString());
            result.TargetsRemoved.ShouldBeEmpty();
            result.TargetsAdded.ShouldBe(policy.Targets.Select(t => t.Id));
            result.ChainsLeftOpen.ShouldBeEmpty();
            (s.Owner.BackupPolicy, PolicyOnDisk(s.Layout), s.Owner.IsDetaching, Flags(s.Layout)).ShouldBe((policy, policy, false, (true, false)));

            // Each target starts a chain of its own, above every number that was used. What the detach had filed is reported again.
            await s.CallAsync();
            await s.WaitForTargetsAsync();
            var changeSets = new SealedChangeSets(s.Layout);
            changeSets.All.ShouldHaveSingleItem().Header.Reference.Run.ShouldBe(4, step.ToString());
            changeSets.Last.Where(l => l.Kind is ChangeSetLineKind.Deleted).Select(l => l.FileGuid).ShouldContain(s.Retained);

            foreach (var target in policy.Targets)
                chains.ShouldNotContain(CursorChain(s.Layout, target.Id).ShouldNotBeNull());

            // The old ones were closed where their files could still name them.
            if (!isRestarted || step < RepoOwnerStep.DetachBackupRemoved)
                s.Work.Closings.Select(c => c.ChainId).Distinct().ShouldBe(chains, ignoreOrder: true, step.ToString());
        }
    }

    [TestMethod]
    public async Task NewChain_AfterADetachThatWasInterrupted_FinishesIt_AndIsRefused()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        InterruptAt(s.Owner, RepoOwnerStep.DetachCarryMoved);
        await Should.ThrowAsync<InterruptedException>(() => s.Owner.RemoveBackupPolicyAsync(Token));

        (await Should.ThrowAsync<InvalidOperationException>(() => s.Owner.StartNewBackupChainAsync("local", Token))).Message.ShouldContain("has no backup policy");
        s.ShouldBeDetached();
    }

    // What the steps change on disk goes by checks of its own, so an instance that has lost the repository changes nothing for its new owner.
    [TestMethod]
    [DataRow(nameof(RepoOwnerStep.PolicyChangeEntered), false)]
    [DataRow(nameof(RepoOwnerStep.PolicyInfoFileReady), false)]
    [DataRow(nameof(RepoOwnerStep.DetachBegun), true)]
    [DataRow(nameof(RepoOwnerStep.DetachCarryWritten), true)]
    [DataRow(nameof(RepoOwnerStep.DetachWaitingFileMoved), true)]
    [DataRow(nameof(RepoOwnerStep.DetachInputDeleted), true)]
    [DataRow(nameof(RepoOwnerStep.DetachChangeSetsRemoved), true)]
    [DataRow(nameof(RepoOwnerStep.DetachBackupRemoved), true)]
    public async Task Detach_WhoseOwnershipIsLost_ChangesNothingAfterThat(string lostAt, bool hasBegun)
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        string? then = null;
        var step = Enum.Parse<RepoOwnerStep>(lostAt);

        s.Owner.StepHook = at =>
        {
            if (at != step || then is not null)
                return;

            // The session file is written by the new owner, and the temporary files of the old one have names that nothing reads.
            then = Snapshot(s);
            s.Owner.StepHook = null;
            RepoOwnerTestHarness.FailNextProbe(s.Owner);

            // While the files of backup/ are deleted, a check is good for a second.
            if (step is RepoOwnerStep.DetachChangeSetsRemoved)
                s.Repo.Time.Advance(TimeSpan.FromSeconds(2));
        };

        (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message.ShouldContain("session ended");
        Snapshot(s).ShouldBe(then);
        s.Owner.IsLockHeld.ShouldBeFalse();
        Flags(s.Layout).ShouldBe((true, hasBegun));

        // The call can be made again.
        (await s.Owner.RemoveBackupPolicyAsync(Token)).Changed.ShouldBeTrue();
        s.ShouldBeDetached();

        static string Snapshot(Scene s)
        {
            var directories = new[] { s.Layout.Backup.Directory, s.Layout.Journal.WaitingDirectory, s.Layout.RetainedDirectory, s.Layout.FilesDirectory };
            string trees = string.Join('\n', directories.Select(d => d.Exists ? RepoOwnerTestHarness.TreeSnapshot(d) : "none"));
            return $"{File.ReadAllText(s.Layout.InfoFilePath.PathExport)}{trees}{string.Join(',', s.Run.JournalFiles().Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal)))}";
        }
    }

    // The new backup/seq is written beside the old one, and the check that covers its move is made after that.
    [TestMethod]
    public async Task Detach_WhoseOwnershipIsLostWhileItWritesTheSequenceFile_LeavesTheOldOne()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        s.Layout.Backup.SequenceFile.Delete();
        int probes = -1;

        s.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.DetachInputDeleted)
                probes = 0;
            else if (step is RepoOwnerStep.Probing && probes >= 0 && ++probes is 2)
                throw new IOException("The volume has gone.");
        };

        (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message.ShouldContain("session ended");
        probes.ShouldBe(2);
        (s.Layout.Backup.SequenceFile.Exists, SealedChangeSets.FileNames(s.Layout).Count).ShouldBe((false, 3));
    }

    // --- The numbers of the runs ---

    // Nothing is left of a policy under which nothing was sealed.
    [TestMethod]
    public async Task Detach_BeforeTheFirstRun_LeavesNoBackupDirectory()
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();
        var work = new ScriptedBackupTargetWork();
        await using var owner = repo.NewOwner(backupServices: new RecordingProvider().ToServices(), backupTargetWork: work);
        (await owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, Token)).Attached.ShouldBeTrue();

        var result = await owner.RemoveBackupPolicyAsync(Token);
        (result.Changed, result.ChainsLeftOpen.Count, work.Closings.Count).ShouldBe((true, 0, 0));
        (repo.Layout.Backup.Directory.Exists, Flags(repo.Layout)).ShouldBe((false, (false, false)));
    }

    // backup/seq is all that is left of the numbers, so it names the last one, also if a seal could not write it.
    [TestMethod]
    [DataRow("behind")]
    [DataRow("missing")]
    [DataRow("damaged")]
    [DataRow("change set damaged")]
    [DataRow("change set alone")]
    [DataRow("cursor")]
    public async Task Detach_LeavesASequenceFileThatNamesTheLastRun(string what)
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        var backup = s.Layout.Backup;
        var last = new SealedChangeSets(s.Layout).LastHeader.Reference;
        last.Run.ShouldBe(3);

        switch (what)
        {
            case "missing":
                backup.SequenceFile.Delete();
                break;
            case "damaged":
                File.WriteAllText(backup.SequenceFile.PathExport, "nothing");
                break;
            default:
                BackupKeyFile.Write(backup.SequenceFile, new BackupSequenceFile(new ChangeSetReference(1, Guid.NewGuid())).GetContent());
                break;
        }

        // The number of a change set that cannot be read counts all the same.
        if (what is "change set damaged")
            File.WriteAllText(backup.GetChangeSetFile(3).PathExport, "nothing");

        // No target has got as far as the last change set.
        if (what is "change set alone")
        {
            foreach (string target in new[] { "local", "offsite" })
                File.WriteAllBytes(backup.GetCursorFile(target).PathExport, new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.AllFiles, new(1, Guid.NewGuid())).GetContent());
        }

        // Every change set is gone, and the cursors name the last.
        if (what is "cursor")
        {
            foreach (string name in SealedChangeSets.FileNames(s.Layout))
                backup.ChangesDirectory.CombineFile(name, PathOptions.None).Delete();
        }

        await s.Owner.RemoveBackupPolicyAsync(Token);
        BackupEntries(s.Layout).ShouldBe(["seq"]);
        var inFile = new SealedChangeSets(s.Layout).InSequenceFile.ShouldNotBeNull();
        inFile.Run.ShouldBe(3);

        // The name of a change set has the number alone.
        if (what is not "change set alone")
            inFile.ShouldBe(last);

        // The numbers go on from there, in another process.
        await s.RestartAsync();
        await s.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, Token);
        (await s.CallAsync()).SealedRun.ShouldBe(4);
    }

    // A change set with the highest number there is was not written by the repository, and must not end its numbers.
    [TestMethod]
    public async Task Detach_DoesNotTakeTheHighestNumberThereIsForTheLastRun()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        File.WriteAllText(s.Layout.Backup.GetChangeSetFile(BackupText.MaxRun).PathExport, "nothing");
        await s.Owner.RemoveBackupPolicyAsync(Token);
        new SealedChangeSets(s.Layout).InSequenceFile.ShouldNotBeNull().Run.ShouldBe(3);
    }

    // --- Faults ---

    // What is in the retained directory is what goes. A change set that is damaged, gone, held open or of another history says nothing that a detach needs.
    [TestMethod]
    [DataRow("damaged")]
    [DataRow("all damaged")]
    [DataRow("gone")]
    [DataRow("held open")]
    [DataRow("another number")]
    [DataRow("another history")]
    public async Task Detach_WithAChangeSetThatCannotBeUsed_FilesEveryRetainedGroup(string what)
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        var file = s.Layout.Backup.GetChangeSetFile(2);
        var previous = new SealedChangeSets(s.Layout).All[0].Header;
        IDisposable? held = null;

        switch (what)
        {
            case "damaged":
                byte[] content = File.ReadAllBytes(file.PathExport);
                content[^12] ^= 1;
                File.WriteAllBytes(file.PathExport, content);
                break;
            case "all damaged":
                foreach (string name in SealedChangeSets.FileNames(s.Layout))
                    File.WriteAllText(s.Layout.Backup.ChangesDirectory.CombineFile(name, PathOptions.None).PathExport, "nothing");

                break;
            case "gone":
                file.Delete();
                break;
            case "held open":
                // It can be deleted, and cannot be read.
                RepoOwnerTestHarness.RequireWindows("An open file is denied");
                held = new FileStream(file.PathExport, FileMode.Open, FileAccess.Read, FileShare.Delete);
                break;
            default:
                var reference = new ChangeSetReference(what is "another number" ? 7 : 2, Guid.NewGuid());
                var before = what is "another history" ? new ChangeSetReference(1, Guid.NewGuid()) : previous.Reference;

                using (var stream = File.Create(file.PathExport))
                using (var writer = new ChangeSetWriter(stream, new ChangeSetHeader(reference, before, previous.Times)))
                    writer.Complete();

                break;
        }

        using (held)
            await s.Owner.RemoveBackupPolicyAsync(Token);

        s.ShouldBeDetached();
        s.Run.WaitingDeletions().ShouldBe([s.Retained, s.Stuck, s.WaitingForAdd], ignoreOrder: true);
        new SealedChangeSets(s.Layout).InSequenceFile.ShouldNotBeNull().Run.ShouldBe(3);

        s.Repo.Time.Advance(_delay + TimeSpan.FromMinutes(1));
        (await s.CallAsync()).ReclaimFailure.ShouldBeNull();
        s.WhereAre(s.Kept, s.Retained).ShouldBe(["files", "gone"]);
    }

    // Something else has copied a group there, whose file is in use. A filed deletion is carried out on the files directory as well. One of a file that is deleted and
    // stuck goes with the stuck group, which the journal names.
    [TestMethod]
    public async Task Detach_LeavesAFileInUse_WhoseGroupWasCopiedIntoTheRetainedDirectory()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));

        foreach (var id in new[] { s.Kept, s.Stuck })
        {
            var copy = s.Layout.GetRetainedGroupDirectory(id);
            copy.Create();

            foreach (string file in Directory.GetFiles(s.Layout.GetGroupDirectory(id).PathExport))
                File.Copy(file, Path.Combine(copy.PathExport, Path.GetFileName(file)));
        }

        await s.Owner.RemoveBackupPolicyAsync(Token);
        s.Run.WaitingDeletions().ShouldBe([s.Retained, s.Stuck, s.WaitingForAdd], ignoreOrder: true);
        s.ReleaseStuck();
        s.Repo.Time.Advance(_delay + TimeSpan.FromMinutes(1));
        await s.CallAsync();
        s.WhereAre(s.Kept, s.Retained, s.Stuck).ShouldBe(["both", "gone", "gone"]);
    }

    // Each try would leave one more segment if the journal were cut first.
    [TestMethod]
    public async Task Detach_ThatCannotListTheRetainedDirectory_SaysSo_AndLeavesTheJournalAsItIs()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        var files = s.Run.JournalFiles();

        using (JournalTestSupport.DenyAccess(s.Layout.GetRetainedGroupDirectory(s.Retained).ParentDirectory!))
        {
            string message = (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message;
            message.ShouldContain($"'{s.Layout.RetainedDirectory.PathDisplay}' cannot be listed. Make it readable: the next housekeeping run");
            (await s.Run.Run.RunAsync(Token)).Failure.ShouldNotBeNull().Message.ShouldBe(message);
            (s.Owner.IsDetaching, s.Run.WaitingFiles().Count).ShouldBe((true, 0));
            s.Run.JournalFiles().ShouldBe(files);
        }

        await s.CallAsync();
        s.ShouldBeDetached();
        s.Run.WaitingDeletions().ShouldContain(s.Retained);
    }

    // The chain of such a cursor is left open, and no run number is lost with it: backup/seq has the last one, and only without it is the cursor needed.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Detach_WithACursorThatCannotBeRead_NeedsIt_OnlyWithoutASequenceFile(bool hasSequenceFile)
    {
        RepoOwnerTestHarness.RequireWindows("An open file is denied");
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual, TimeSpan.FromSeconds(1));
        var cursor = s.Layout.Backup.GetCursorFile("offsite");

        if (!hasSequenceFile)
            File.WriteAllText(s.Layout.Backup.SequenceFile.PathExport, "damaged");

        using (new FileStream(cursor.PathExport, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            if (hasSequenceFile)
            {
                var left = (await s.Owner.RemoveBackupPolicyAsync(Token)).ChainsLeftOpen.ShouldHaveSingleItem();
                (left.TargetId, left.ChainId).ShouldBe(("offsite", null));
            }
            else
            {
                string message = (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message;
                message.ShouldContain($"the file '{cursor.PathDisplay}', which can be all that says which run number was the last, cannot be read. Make it readable, or move");
                (await s.Run.Run.RunAsync(Token)).Failure.ShouldNotBeNull().Message.ShouldBe(message);

                // What was filed by the first try is not filed by the next.
                s.Run.WaitingFiles().Count.ShouldBe(1);
            }
        }

        await s.CallAsync();
        s.ShouldBeDetached();
        new SealedChangeSets(s.Layout).InSequenceFile.ShouldNotBeNull().Run.ShouldBe(3);
    }

    [TestMethod]
    public async Task Detach_AfterAnotherDetachInTheSameSession_FilesWhatIsRetainedSince()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        await s.Owner.RemoveBackupPolicyAsync(Token);
        await s.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, Token);
        await s.CallAsync();
        await s.WaitForTargetsAsync();

        var file = s.Repo.CreateExistingFile();
        await s.Run.CommittedAsync(deletes: file);
        await s.CallAsync();
        s.Run.WhereIs(file).ShouldBe("retained");

        await s.Owner.RemoveBackupPolicyAsync(Token);
        s.ShouldBeDetached();
        s.Run.WaitingDeletions().ShouldContain(file);
    }

    // However often it fails at a file that cannot be deleted, it files once, and leaves the journal as it is.
    [TestMethod]
    public async Task Detach_ThatCannotDeleteAFile_SaysWhatToDo_AndFilesNothingAgain()
    {
        RepoOwnerTestHarness.RequireWindows("An open file is denied");
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual, TimeSpan.FromSeconds(1));
        var cursor = s.Layout.Backup.GetCursorFile("offsite");

        using (new FileStream(cursor.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            string message = (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message;
            message.ShouldContain($"'{cursor.PathDisplay}' cannot be deleted. Allow it to be deleted, or delete it: the next housekeeping run");
            var (waiting, journal) = (s.Run.WaitingFiles(), s.Run.JournalFiles());
            waiting.Count.ShouldBe(1);

            for (int i = 0; i < 2; i++)
                (await s.Run.Run.RunAsync(Token)).Failure.ShouldNotBeNull().Message.ShouldBe(message);

            s.Run.WaitingFiles().ShouldBe(waiting);
            s.Run.JournalFiles().ShouldBe(journal);

            // Another session does not know that, and files it once more, which changes nothing.
            RepoOwnerTestHarness.FailHealthCheck(s.Owner);
            (await s.Run.Run.RunAsync(Token)).Failure.ShouldNotBeNull().Message.ShouldBe(message);
            s.Run.WaitingFiles().Count.ShouldBe(2);
        }

        await s.CallAsync();
        s.ShouldBeDetached();
    }

    // A cursor of another history stops its target, and nothing is reclaimed any more. The detach files what is there all the same.
    [TestMethod]
    public async Task Detach_WithACursorOfAnotherHistory_FilesWhatIsRetained()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        var cursor = new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.AllFiles, new ChangeSetReference(3, Guid.NewGuid()));
        File.WriteAllBytes(s.Layout.Backup.GetCursorFile("offsite").PathExport, cursor.GetContent());

        await s.Owner.RemoveBackupPolicyAsync(Token);
        s.ShouldBeDetached();
        s.Run.WaitingDeletions().ShouldBe([s.Retained, s.Stuck, s.WaitingForAdd], ignoreOrder: true);
    }

    // One that agrees with the others in everything can still name a file that is in use. Nothing of the files directory is taken on its word.
    [TestMethod]
    public async Task Detach_WithAChangeSetThatNamesAFileInUse_LeavesTheFile()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        var last = new SealedChangeSets(s.Layout).LastHeader;
        var header = new ChangeSetHeader(new ChangeSetReference(4, Guid.NewGuid()), last.Reference, last.Times);

        using (var stream = File.Create(s.Layout.Backup.GetChangeSetFile(4).PathExport))
        using (var writer = new ChangeSetWriter(stream, header))
        {
            writer.Write(ChangeSetLine.Deleted(s.Kept));
            writer.Complete();
        }

        await s.Owner.RemoveBackupPolicyAsync(Token);
        s.Repo.Time.Advance(_delay + TimeSpan.FromMinutes(1));
        await s.CallAsync();
        s.WhereAre(s.Kept, s.Retained).ShouldBe(["files", "gone"]);
    }

    // A directory is deleted after a check like a file, also if nothing is in it.
    [TestMethod]
    public async Task Detach_WhoseOwnershipIsLostBeforeItRemovesADirectory_LeavesIt()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);

        s.Owner.StepHook = step =>
        {
            if (step is not RepoOwnerStep.DetachSequenceFileReady)
                return;

            foreach (var file in s.Layout.Backup.ChangesDirectory.GetChildFiles().ToList())
                file.Delete();

            s.Owner.StepHook = null;
            s.Repo.Time.Advance(TimeSpan.FromSeconds(2));
            RepoOwnerTestHarness.FailNextProbe(s.Owner);
        };

        (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message.ShouldContain("session ended");
        s.Layout.Backup.ChangesDirectory.Exists.ShouldBeTrue();
    }

    // A detach finds no deleted group in the files directory by itself. The journal names it, whenever the run that reported it stopped.
    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.ReportCommitted))]
    [DataRow(nameof(RepoHousekeepingStep.CarryWritten))]
    [DataRow(nameof(RepoHousekeepingStep.OwnershipConfirmedBeforeCarry))]
    [DataRow(nameof(RepoHousekeepingStep.CarryMoved))]
    public async Task Detach_AfterARunThatStoppedOnceItHadReported_LosesNoDeletionOfAStuckGroup(string stoppedAt)
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        var stuck = s.Repo.CreateExistingFile();
        using var hold = s.Run.HoldGroup(stuck);
        await s.Run.CommittedAsync(deletes: stuck);
        s.Run.CrashAt(Enum.Parse<RepoHousekeepingStep>(stoppedAt));
        (await s.Run.Run.RunAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.Failed);
        s.Run.Run.StepHook = null;
        new SealedChangeSets(s.Layout).Last.Where(l => l.Kind is ChangeSetLineKind.Deleted).Select(l => l.FileGuid).ShouldBe([stuck, s.Unreported], ignoreOrder: true);
        s.Run.WhereIs(stuck).ShouldStartWith("files");

        await s.Owner.RemoveBackupPolicyAsync(Token);
        s.ShouldBeDetached();
        await s.CallAsync();
        s.Run.WaitingDeletions().ShouldContain(stuck);

        hold.Dispose();
        s.ReleaseStuck();
        s.Repo.Time.Advance(_delay + TimeSpan.FromMinutes(1));
        await s.CallAsync();
        s.WhereAre(stuck, s.Stuck, s.Unreported, s.Retained).ShouldAllBe(w => w == "gone");
    }

    // Damage can hide a line of any transaction, so the session ends as at a run that finds it. The one that follows writes a carry without damage.
    [TestMethod]
    public async Task Detach_WithDamageInTheJournal_EndsTheSession_AndIsFinishedInTheNext()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        var listing = JournalListing.Read(s.Layout.Journal.Directory);
        string carry = JournalFileName.Carry(listing.CarryNumber).GetFile(s.Layout.Journal.Directory).PathExport;
        string text = File.ReadAllText(carry);
        int at = text.IndexOf('\n', text.IndexOf('\n', StringComparison.Ordinal) + 1);
        File.WriteAllText(carry, text.Insert(at + 1, "nothing that the repository wrote\n"));

        (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message.ShouldContain("holds damage");
        s.Owner.IsLockHeld.ShouldBeFalse();
        RepoOwnerTestHarness.DrainNotices(s.Owner).ShouldContain(n => n.Kind == RepoOwnerNoticeKind.DamagedJournalFile);

        // The run goes on once it has finished it, and files the last deletion.
        await s.CallAsync();
        s.ShouldBeDetached();
        s.Run.WaitingDeletions().ShouldBe([s.Retained, s.Stuck, s.WaitingForAdd, s.Unreported], ignoreOrder: true);
    }

    // What something else has put into the directories goes with them, and a link goes without what it leads to.
    [TestMethod]
    public async Task Detach_RemovesDirectoriesThatAreNotItsOwn_AndNothingThatALinkLeadsTo()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        var inside = s.Layout.Backup.ChangesDirectory.CombineDirectory("other", PathOptions.None).CombineDirectory("one", PathOptions.None);
        inside.Create();
        File.WriteAllText(Path.Combine(inside.PathExport, "file"), "something");
        var outside = s.Layout.BaseDirectory.CombineDirectory("outside", PathOptions.None);
        outside.Create();
        string kept = Path.Combine(outside.PathExport, "file");
        File.WriteAllText(kept, "something");
        DirectorySwap.Link(s.Layout.Backup.TargetsDirectory.CombineDirectory("link", PathOptions.None), outside);

        await s.Owner.RemoveBackupPolicyAsync(Token);
        s.ShouldBeDetached();
        File.Exists(kept).ShouldBeTrue();
        Directory.Delete(outside.PathExport, recursive: true);
    }

    // A file of the backup directory that cannot be deleted keeps the detach under way: a cursor that was left would be taken for one of the next policy.
    [TestMethod]
    public async Task Detach_ThatCannotRemoveAFile_Fails_AndIsFinishedOnceItCan()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay), TimeSpan.FromSeconds(1));
        bool isHeld = true;
        int tries = 0;

        s.Owner.StepHook = step =>
        {
            if (step is not RepoOwnerStep.DetachSequenceFileReady || !isHeld)
                return;

            tries++;
            throw new IOException("Something has the file open.");
        };

        (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message.ShouldBe("Something has the file open.");
        tries.ShouldBeGreaterThan(1);
        (s.Owner.IsLockHeld, s.Owner.IsDetaching, Flags(s.Layout)).ShouldBe((true, true, (true, true)));

        // So does a run, which has consumed nothing else.
        var result = await s.Run.Run.RunAsync(Token);
        (result.Outcome, result.HasBackupPolicy, result.SealedRun).ShouldBe((FileRepoRunOutcome.Failed, true, null));
        result.Failure.ShouldNotBeNull().Message.ShouldBe("Something has the file open.");
        s.WhereAre(s.Retained, s.Unreported).ShouldBe(["retained", "files"]);

        isHeld = false;

        // The run goes on once it has finished it, and files the last deletion.
        await s.CallAsync();
        s.ShouldBeDetached();
        s.Run.WaitingDeletions().ShouldBe([s.Retained, s.Stuck, s.WaitingForAdd, s.Unreported], ignoreOrder: true);
    }

    // --- The targets ---

    // A call to a target that does not return holds the detach up for no longer than the access wait, and writes nothing once it does.
    [TestMethod]
    public async Task Detach_WhileThePassOfATargetHangs_IsMade_AndThePassWritesNothing()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay), TimeSpan.FromSeconds(1));
        var held = s.Work.HoldNext("local", ignoresCancellation: true);
        await s.Run.CommittedAsync(adds: 1);
        await s.CallAsync();
        await held.EnteredAsync();
        var chain = CursorChain(s.Layout, "local").ShouldNotBeNull();

        var result = await s.Owner.RemoveBackupPolicyAsync(Token).WaitAsync(Timeout, Token);
        s.ShouldBeDetached();
        var left = result.ChainsLeftOpen.ShouldHaveSingleItem();
        (left.TargetId, left.ChainId).ShouldBe(("local", chain));
        left.Failure.ShouldBeOfType<TimeoutException>();

        // The chain is not touched while the call that may be writing to it has not returned.
        s.Work.Closings.ShouldNotContain(("local", chain));
        held.Release();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !s.Work.IsRunning("local"));
        BackupEntries(s.Layout).ShouldBe(["seq"]);

        await s.CallAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => s.Owner.BackupTargets.GetChainsToClose().Count is 0);
        s.Work.Closings.ShouldContain(("local", chain));
    }

    // What a pass has inside the gate is waited for, since it may be writing a file that the detach reads or removes.
    [TestMethod]
    public async Task Detach_WhileAPassIsInsideTheGate_WaitsForIt_AndChangesNothingIfItStaysThere()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay), TimeSpan.FromSeconds(1));
        var held = s.Work.HoldNext("local", ignoresCancellation: true);
        await s.CallAsync();
        var entry = (await held.EnteredAsync()).EnterGate();

        await Should.ThrowAsync<TimeoutException>(() => s.Owner.RemoveBackupPolicyAsync(Token));
        (Flags(s.Layout), s.Owner.IsDetaching).ShouldBe(((true, false), false));
        s.Owner.BackupPolicy.ShouldNotBeNull();

        var detach = s.Owner.RemoveBackupPolicyAsync(Token);
        entry.Dispose();
        held.Release();
        (await detach.WaitAsync(Timeout, Token)).ChainsLeftOpen.ShouldBeEmpty();
        s.ShouldBeDetached();
    }

    // Nothing can close a chain whose ID is not known, so it is said to be open once, with what is wrong, and no run is made due for it.
    [TestMethod]
    [DataRow("call")]
    [DataRow("run")]
    [DataRow("attach")]
    public async Task ChainOfACursorThatIsDamaged_IsNamedWithoutItsId_ByTheCallThatFindsTheDetachFinished(string finishedBy)
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.Manual);
        var file = s.Layout.Backup.GetCursorFile("offsite");
        File.WriteAllText(file.PathExport, "nothing");
        IReadOnlyList<BackupChainLeftOpen> leftOpen;

        if (finishedBy is "call")
        {
            leftOpen = (await s.Owner.RemoveBackupPolicyAsync(Token)).ChainsLeftOpen;
        }
        else
        {
            InterruptAt(s.Owner, RepoOwnerStep.DetachBackupRemoved);
            await Should.ThrowAsync<InterruptedException>(() => s.Owner.RemoveBackupPolicyAsync(Token));
            await s.CallAsync();

            var result = finishedBy is "run"
                ? await s.Owner.RemoveBackupPolicyAsync(Token)
                : await s.Owner.SetBackupPolicyAsync(NewPolicy("third"), BackupPolicyChanges.None, Token);

            result.Changed.ShouldBe(finishedBy is "attach");
            leftOpen = result.ChainsLeftOpen;
        }

        var left = leftOpen.ShouldHaveSingleItem();
        (left.TargetId, left.ChainId).ShouldBe(("offsite", null));
        left.Failure.ShouldNotBeNull().Message.ShouldContain(file.PathDisplay);

        await RepoOwnerTestHarness.WaitUntilAsync(() => s.Owner.BackupTargets.GetChainsToClose().Count is 0);
        s.Work.Closings.Select(c => c.TargetId).Distinct().ShouldBe(["local"]);

        if (finishedBy is not "attach")
        {
            s.Owner.BackupTargets.IsRunDue.ShouldBeFalse();
            (await s.Owner.RemoveBackupPolicyAsync(Token)).ChainsLeftOpen.ShouldBeEmpty();
        }
    }

    // A chain that is left open is tried again by each run, although the repository has no policy, and each brings the next one until it is closed.
    [TestMethod]
    public async Task ChainsThatADetachCannotClose_AreClosedByALaterRun_WhichTheyBring()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        var chains = new[] { "local", "offsite" }.Select(t => CursorChain(s.Layout, t).ShouldNotBeNull()).ToArray();
        s.Work.Closing = (target, _) => target is "offsite" ? throw new IOException("The target is away.") : Task.CompletedTask;

        var result = await s.Owner.RemoveBackupPolicyAsync(Token);
        var left = result.ChainsLeftOpen.ShouldHaveSingleItem();
        (left.TargetId, left.ChainId, left.Failure?.Message).ShouldBe(("offsite", chains[1], "The target is away."));
        s.Owner.BackupTargets.IsRunDue.ShouldBeTrue();

        for (int i = 0; i < 2; i++)
        {
            int closings = s.Work.Closings.Count;
            await s.CallAsync();
            await RepoOwnerTestHarness.WaitUntilAsync(() => s.Work.Closings.Count == closings + 1);
            s.Owner.BackupTargets.IsRunDue.ShouldBeTrue();
        }

        s.Work.Closing = (_, _) => Task.CompletedTask;
        await s.CallAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => s.Owner.BackupTargets.GetChainsToClose().Count is 0);

        s.Work.Closings.Where(c => c.TargetId is "local").ShouldHaveSingleItem().ChainId.ShouldBe(chains[0]);
        s.Owner.BackupTargets.IsRunDue.ShouldBeFalse();
    }

    // An instance without backup services detaches as well. It can close nothing, and that brings no runs.
    [TestMethod]
    public async Task Detach_OfAnInstanceWithoutServices_NamesTheChainsThatItLeavesOpen()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        await s.RestartAsync(hasServices: false);
        var result = await s.Owner.RemoveBackupPolicyAsync(Token);

        s.ShouldBeDetached();
        result.ChainsLeftOpen.Select(c => c.TargetId).ShouldBe(["local", "offsite"], ignoreOrder: true);
        result.ChainsLeftOpen.ShouldAllBe(c => c.Failure == null);
        (s.Work.Closings.Count, s.Owner.BackupTargets.IsRunDue).ShouldBe((0, false));
    }

    // --- What goes on meanwhile ---

    // From the flag on, nothing is sealed, applied or reclaimed, and a commit does not remove what it deletes until the policy is gone.
    [TestMethod]
    public async Task Commit_UnderRemovalAtCommit_RemovesNothing_UntilTheDetachIsFinished()
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();
        repo.AttachPolicyOnDisk(NewPolicy("local"));
        var owner = repo.NewOwner(removalRule: DeletedFileRemoval.AtCommit, backupServices: new RecordingProvider().ToServices());
        await owner.OpenAsync(create: false, Token);
        await using var h = RepoTransactionTestHarness.For(repo, owner);

        InterruptAt(owner, RepoOwnerStep.DetachChangeSetsRemoved);
        await Should.ThrowAsync<InterruptedException>(() => owner.RemoveBackupPolicyAsync(Token));
        var first = await DeleteAsync();
        repo.HasGroup(first).ShouldBeTrue();

        await owner.RemoveBackupPolicyAsync(Token);
        var second = await DeleteAsync();
        (repo.HasGroup(first), repo.HasGroup(second)).ShouldBe((true, false));

        async Task<Guid> DeleteAsync()
        {
            var file = repo.CreateExistingFile();
            var transaction = h.Begin();
            await transaction.DeleteAsync(new FileId(file));
            await transaction.CommitWithoutDatabaseAsync();

            return file;
        }
    }

    [TestMethod]
    public async Task RemovalOfAPolicy_FromARepositoryThatHasNone_ChangesNothing()
    {
        var repo = new RepoOwnerTestHarness();
        await using var owner = await repo.OpenNewOwnerAsync();
        var run = RepoHousekeepingTestHarness.Over(repo, owner);
        var before = run.JournalFiles();

        var result = await owner.RemoveBackupPolicyAsync(Token);
        (result.Changed, result.Attached, result.TargetsRemoved.Count, result.ChainsLeftOpen.Count).ShouldBe((false, false, 0, 0));
        run.JournalFiles().ShouldBe(before);
        repo.Layout.Backup.Directory.Exists.ShouldBeFalse();
    }

    // It waits for a run, and until it begins to write the caller can end it with nothing changed.
    [TestMethod]
    public async Task Detach_WaitsForARun_AndACancellationBeforeItBegins_ChangesNothing()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        s.Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);
        using var cancellation = new CancellationTokenSource();
        var call = s.Owner.RemoveBackupPolicyAsync(cancellation.Token);
        await Task.Delay(50, Token);
        call.IsCompleted.ShouldBeFalse();
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(call);
        run!.Dispose();

        (s.Owner.BackupPolicy, Flags(s.Layout)).ShouldBe((NewPolicy("local", "offsite"), (true, false)));

        // Once it has begun, the token is no longer observed.
        using var late = new CancellationTokenSource();
        s.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyInfoFileReady)
                late.Cancel();
        };

        (await s.Owner.RemoveBackupPolicyAsync(late.Token)).Changed.ShouldBeTrue();
        s.ShouldBeDetached();
    }

    // The caller is told that it cancelled the call only where nothing was changed. Here the flag has reached the disk.
    [TestMethod]
    public async Task Cancellation_OnceTheFlagIsWritten_AndTheSessionEnds_IsNotReportedAsOne()
    {
        await using var s = await Scene.CreateAsync(DeletedFileRemoval.After(_delay));
        using var cancellation = new CancellationTokenSource();

        s.Owner.StepHook = step =>
        {
            if (step is not RepoOwnerStep.PolicyInfoFileMoved)
                return;

            s.Owner.StepHook = null;
            cancellation.Cancel();
            RepoOwnerTestHarness.FailHealthCheck(s.Owner);
            throw new IOException("The volume has gone.");
        };

        (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(cancellation.Token))).Message.ShouldContain("session ended");
        Flags(s.Layout).ShouldBe((true, true));
        await s.CallAsync();
        s.ShouldBeDetached();
    }

    // A repository with a policy whose two targets have every change set, which are kept, and with everything that can wait for them:
    //
    // - a deleted file that is retained, whose deletion only a change set names;
    // - one that is stuck in the files directory, whose deletion the carry holds as reported;
    // - one that a transaction is still adding, whose deletion the carry holds as released;
    // - one whose deletion was committed after the last run;
    // - a transaction that is open, and one that is staged and deletes a file.
    private sealed class Scene : IAsyncDisposable
    {
        private readonly DeletedFileRemoval _rule;
        private readonly TimeSpan? _accessWait;
        private IDisposable? _hold;

        private Scene(DeletedFileRemoval rule, TimeSpan? accessWait) => (_rule, _accessWait) = (rule, accessWait);

        public RepoOwnerTestHarness Repo { get; } = new();

        public ScriptedBackupTargetWork Work { get; } = new();

        public RecordingProvider Provider { get; } = new();

        public RepoOwner Owner { get; private set; } = null!;

        public RepoHousekeepingTestHarness Run { get; private set; } = null!;

        public RepoLayout Layout => Repo.Layout;

        public Guid Kept { get; private set; }

        public Guid Retained { get; private set; }

        public Guid Stuck { get; private set; }

        public Guid WaitingForAdd => Open.File;

        public Guid Unreported { get; private set; }

        public Guid DeletedByStaged { get; private set; }

        public RepoHousekeepingTestHarness.Tx Open { get; private set; } = null!;

        public RepoHousekeepingTestHarness.Tx Staged { get; private set; } = null!;

        public static async Task<Scene> CreateAsync(DeletedFileRemoval rule, TimeSpan? accessWait = null)
        {
            var s = new Scene(rule, accessWait);
            await s.Repo.CreateRepositoryAsync();
            s.Repo.AttachPolicyOnDisk(NewPolicy("local", "offsite"));
            s.Layout.Backup.ChangesDirectory.Create();
            s.Layout.Backup.TargetsDirectory.Create();
            s.Work.KeepEverything();
            s.OpenOwner(hasServices: true);
            await s.Owner.EnsureLockAsync();

            (await s.CallAsync()).SealedRun.ShouldBe(1);
            await s.WaitForTargetsAsync();

            s.Kept = (await s.Run.CommittedAsync(adds: 1)).File;
            s.Retained = s.Repo.CreateExistingFile();
            await s.Run.CommittedAsync(deletes: s.Retained);
            (await s.CallAsync()).SealedRun.ShouldBe(2);

            s.Stuck = s.Repo.CreateExistingFile();
            s._hold = s.Run.HoldGroup(s.Stuck);
            s.Open = await s.Run.OpenAsync();
            await s.Run.CommittedAsync(deletes: [s.Stuck, s.Open.File]);
            (await s.CallAsync()).SealedRun.ShouldBe(3);
            await s.WaitForTargetsAsync();

            s.Unreported = s.Repo.CreateExistingFile();
            await s.Run.CommittedAsync(deletes: s.Unreported);
            s.DeletedByStaged = s.Repo.CreateExistingFile();
            s.Staged = await s.Run.AttemptingAsync(1, s.DeletedByStaged);

            s.WhereAre(s.Retained, s.Stuck, s.WaitingForAdd, s.Unreported).ShouldBe(["retained", "files, marked", "files", "files"]);
            s.Run.ReleasedDeletions().ShouldBe([s.WaitingForAdd]);
            s.Run.CarryLines().Where(l => l.Kind is JournalSegmentLineKind.ReportedDeletion).ShouldHaveSingleItem().FileGuid.ShouldBe(s.Stuck);
            SealedChangeSets.FileNames(s.Layout).Count.ShouldBe(3);

            return s;
        }

        public async Task<FileRepoRunResult> CallAsync(RepoRunCutOff? cutOff = null)
        {
            var result = await Run.Run.RunAsync(cutOff).WaitAsync(Timeout);
            result.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"{result.NotSealed} {result.Failure}");

            return result;
        }

        public async Task WaitForTargetsAsync()
        {
            foreach (var status in await Owner.WaitForTargetsAsync(null, null, default).WaitAsync(Timeout))
                status.State.ShouldBeOneOf([BackupTargetState.UpToDate, BackupTargetState.ApplyRunning], $"{status.Failure}");

            await RepoOwnerTestHarness.WaitUntilAsync(() => Owner.BackupTargets.GetStatuses().All(s => s.State is BackupTargetState.UpToDate));
        }

        // Ends the two transactions that go on: both commit.
        public async Task CompleteTransactionsAsync()
        {
            (await Run.Journal.CommitAsync(Staged.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
            (await Run.Journal.StageAndBeginAttemptAsync(Open.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            (await Run.Journal.CommitAsync(Open.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        }

        public void ReleaseStuck() => _hold?.Dispose();

        public string[] WhereAre(params Guid[] files) => [.. files.Select(Run.WhereIs)];

        public void ShouldBeDetached()
        {
            (Owner.HasBackupPolicy, Owner.IsDetaching, Owner.BackupPolicy, Flags(Layout)).ShouldBe((false, false, null, (false, false)));
            BackupEntries(Layout).ShouldBe(["seq"]);
            Run.Read().Lines.ShouldAllBe(l => l.Kind != JournalSegmentLineKind.ReleasedDeletion && l.Kind != JournalSegmentLineKind.ReportedDeletion);
        }

        public async Task RestartAsync(bool hasServices = true)
        {
            await Owner.DisposeAsync();
            Work.NoteNewInstance();
            OpenOwner(hasServices);
            await Owner.EnsureLockAsync();
        }

        public async ValueTask DisposeAsync() => await Owner.DisposeAsync();

        private void OpenOwner(bool hasServices)
        {
            Owner = Repo.NewOwner(
                accessWait: _accessWait, removalRule: _rule, backupServices: hasServices ? Provider.ToServices() : null, backupTargetWork: hasServices ? Work : null);

            Run = RepoHousekeepingTestHarness.Over(Repo, Owner);
        }
    }
}
