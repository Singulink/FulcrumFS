using System.Diagnostics;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using FulcrumFS.Utilities;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// The call that attaches and changes a backup policy, on the owner (the plan's 9.1): what it writes and in which order, what it refuses, what it waits for,
// its ownership checks, and what an interruption at each of its steps leaves. The order of the locks against a commit that removes is tested on both sides
// of an attach. The loading at a session start is in the RepoOwnerPolicyLoadTests.
[PrefixTestClass]
public sealed class RepoOwnerPolicyTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    private static readonly RepoOwnerStep[] _attachSteps =
    [
        RepoOwnerStep.PolicyChangeEntered, RepoOwnerStep.PolicyDirectoriesReady,
        RepoOwnerStep.PolicyFileWriting, RepoOwnerStep.PolicyFileReady, RepoOwnerStep.PolicyFileMoved, RepoOwnerStep.PolicyFileWritten,
        RepoOwnerStep.PolicyInfoFileWriting, RepoOwnerStep.PolicyInfoFileReady, RepoOwnerStep.PolicyInfoFileMoved, RepoOwnerStep.PolicyInfoFileWritten,
    ];

    public required TestContext TestContext { get; set; }

    // What it writes

    [TestMethod]
    public async Task Attach_WritesThePolicy_AndThenTheInfoFile_EachRightAfterAnOwnershipCheck_AndLeavesNothingElse()
    {
        var h = new RepoOwnerTestHarness();
        var provider = new RecordingProvider();
        await using var owner = await OpenAsync(h, provider);
        var policy = NewPolicy("offsite", "local");
        var repositoryId = owner.RepositoryId;
        var steps = new List<RepoOwnerStep>();

        owner.TakeRunDue();

        owner.StepHook = step =>
        {
            steps.Add(step);

            switch (step)
            {
                case RepoOwnerStep.PolicyDirectoriesReady:
                    BackupEntries(h.Layout).ShouldBe(["changes/", "targets/"]);
                    owner.PolicyLock.IsHeldForWrite.ShouldBeFalse();
                    break;

                case RepoOwnerStep.PolicyFileWriting:
                    BackupEntries(h.Layout).ShouldBe(["changes/", "targets/"]);
                    (h.Layout.ReadInfoFile().IsBackupPolicyAttached, owner.PolicyLock.IsHeldForWrite).ShouldBe((false, true));
                    break;

                case RepoOwnerStep.PolicyFileWritten or RepoOwnerStep.PolicyInfoFileWriting:
                    PolicyFileOnDisk(h.Layout).Policy.ShouldBe(policy);
                    (h.Layout.ReadInfoFile().IsBackupPolicyAttached, owner.PolicyLock.IsHeldForWrite).ShouldBe((false, true));
                    break;

                case RepoOwnerStep.PolicyInfoFileWritten:
                    // The instance goes by the policy only once it is on disk.
                    (h.Layout.ReadInfoFile().IsBackupPolicyAttached, owner.HasBackupPolicy, owner.PolicyLock.IsHeldForWrite).ShouldBe((true, false, true));
                    break;
            }
        };

        var result = await SetAsync(owner, policy);
        owner.StepHook = null;

        (result.Changed, result.Attached).ShouldBe((true, true));
        result.TargetsAdded.ShouldBe(["local", "offsite"]);
        result.TargetsRemoved.ShouldBeEmpty();
        result.ChainsLeftOpen.ShouldBeEmpty();

        // Five checks: before the first change of all, and for each of the two writes before its temporary file and right before the move.
        steps.ShouldBe([
            RepoOwnerStep.PolicyChangeEntered, RepoOwnerStep.Probing, RepoOwnerStep.SessionIdChecking,
            RepoOwnerStep.PolicyDirectoriesReady,
            RepoOwnerStep.Probing, RepoOwnerStep.SessionIdChecking, RepoOwnerStep.PolicyFileWriting, RepoOwnerStep.PolicyFileReady,
            RepoOwnerStep.Probing, RepoOwnerStep.SessionIdChecking, RepoOwnerStep.PolicyFileMoved, RepoOwnerStep.PolicyFileWritten,
            RepoOwnerStep.Probing, RepoOwnerStep.SessionIdChecking, RepoOwnerStep.PolicyInfoFileWriting, RepoOwnerStep.PolicyInfoFileReady,
            RepoOwnerStep.Probing, RepoOwnerStep.SessionIdChecking, RepoOwnerStep.PolicyInfoFileMoved, RepoOwnerStep.PolicyInfoFileWritten,
        ]);

        // No last number and no cursor: nothing has been sealed, and no target has a chain.
        BackupEntries(h.Layout).ShouldBe(["changes/", "policy", "targets/"]);
        (owner.HasBackupPolicy, owner.BackupPolicy).ShouldBe((true, policy));
        (owner.PolicyLock.IsHeldForWrite, owner.RunDue).ShouldBe((false, RepoRunDue.LeftByOperation));
        (await owner.WaitForRunAsync().WaitAsync(_timeout).ContinueWith(t => t.IsCompletedSuccessfully)).ShouldBeTrue();

        provider.Requests.ShouldBe([("local", repositoryId), ("offsite", repositoryId)]);
    }

    [TestMethod]
    [DoNotParallelize] // DurableIO.Observer is process-wide.
    public async Task Attach_FlushesTheDirectoriesAndThePolicy_BeforeTheInfoFileIsWritten()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        var backup = h.Layout.Backup;
        string root = h.BaseDirectory.PathExport;
        var flushed = new List<string>();

        DurableIO.Observer = path =>
        {
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                flushed.Add(path);
        };

        try
        {
            await SetAsync(owner, NewPolicy("local"));
        }
        finally
        {
            DurableIO.Observer = null;
        }

        flushed.ShouldBe([
            backup.ChangesDirectory.PathExport, backup.TargetsDirectory.PathExport, backup.Directory.PathExport, root,
            BackupDirectory.GetTemporaryFile(backup.PolicyFile).PathExport, backup.Directory.PathExport,
            h.BaseDirectory.CombineFile(InfoFile.TempFileName, PathOptions.None).PathExport, root,
        ]);
    }

    [TestMethod]
    public async Task Attach_KeepsWhatElseIsInTheInfoFileAndInTheBackupDirectory()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        File.AppendAllText(h.Layout.InfoFilePath.PathExport, "# a comment\nfuture-key=17\n");

        // A repository that had a policy before keeps its last number, and what an interrupted attach left is replaced.
        h.Layout.Backup.ChangesDirectory.Create();
        File.WriteAllText(h.Layout.Backup.SequenceFile.PathExport, "seq");
        File.WriteAllText(h.Layout.Backup.PolicyFile.PathExport, "not a policy");
        File.WriteAllText(BackupDirectory.GetTemporaryFile(h.Layout.Backup.PolicyFile).PathExport, "a part of one");

        var before = h.Layout.ReadInfoFile();
        await using var owner = await OpenAsync(h);
        await SetAsync(owner, NewPolicy("local"));

        var info = h.Layout.ReadInfoFile();
        (info.IsBackupPolicyAttached, info.RepositoryId, info.Created).ShouldBe((true, before.RepositoryId, before.Created));
        info.UnknownLines.ShouldBe(["# a comment", "future-key=17"]);

        File.ReadAllText(h.Layout.Backup.SequenceFile.PathExport).ShouldBe("seq");
        PolicyOnDisk(h.Layout).ShouldBe(NewPolicy("local"));
        BackupEntries(h.Layout).ShouldBe(["changes/", "policy", "seq", "targets/"]);
    }

    [TestMethod]
    [DataRow("target")]
    [DataRow("longer retention")]
    [DataRow("shorter retention")]
    [DataRow("offset")]
    [DataRow("time validation")]
    public async Task Change_WritesThePolicyFileAlone_KeepsItsUnknownLines_AndMakesARunDue(string change)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        File.AppendAllText(h.Layout.Backup.PolicyFile.PathExport, "future-key=17\n");

        var provider = new RecordingProvider();
        await using var owner = await OpenAsync(h, provider, new FakeTimeSource());
        string infoFile = File.ReadAllText(h.Layout.InfoFilePath.PathExport);
        var infoFileTime = File.GetLastWriteTimeUtc(h.Layout.InfoFilePath.PathExport);
        var old = RepoOwnerTestHarness.Policy;

        var (policy, allowed) = change switch
        {
            "target" => (NewPolicy("local", "third"), BackupPolicyChanges.None),
            "longer retention" => (old with { Retention = Month + TimeSpan.FromTicks(1) }, BackupPolicyChanges.None),
            "shorter retention" => (old with { Retention = TimeSpan.FromDays(2) }, BackupPolicyChanges.ShortenRetention),
            "offset" => (old with { AllowedClockOffset = TimeSpan.FromSeconds(7) }, BackupPolicyChanges.None),
            _ => (old with { TimeValidation = BackupTimeValidation.ReferenceSource }, BackupPolicyChanges.None),
        };

        owner.TakeRunDue();
        var result = await SetAsync(owner, policy, allowed);

        string[] added = change is "target" ? ["third"] : [];
        (result.Changed, result.Attached).ShouldBe((true, false));
        result.TargetsAdded.ShouldBe(added);

        // Only a target that is added is asked for.
        provider.RequestedIds.ShouldBe(added);

        (owner.BackupPolicy, owner.RunDue).ShouldBe((policy, RepoRunDue.LeftByOperation));
        PolicyFileOnDisk(h.Layout).Policy.ShouldBe(policy);
        PolicyFileOnDisk(h.Layout).UnknownLines.ShouldBe(["future-key=17"]);

        (File.ReadAllText(h.Layout.InfoFilePath.PathExport), File.GetLastWriteTimeUtc(h.Layout.InfoFilePath.PathExport)).ShouldBe((infoFile, infoFileTime));

        // What was written is what the next session loads, to the tick.
        await owner.DisposeAsync();
        await using var next = await h.OpenNewOwnerAsync(create: false);
        next.BackupPolicy.ShouldBe(policy);
    }

    // What it refuses

    [TestMethod]
    public async Task EqualPolicy_ReturnsAtOnce_WhateverIsHeld_AndWithoutServices()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk(NewPolicy("local", "offsite") with { TimeValidation = BackupTimeValidation.ReferenceSource });

        await using var owner = await h.OpenNewOwnerAsync(create: false);
        owner.TakeRunDue();
        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
        using (await owner.PolicyLock.EnterReadGuardAsync(TestContext.CancellationToken))
        {
            var same = NewPolicy("OFFSITE", "Local") with { TimeValidation = BackupTimeValidation.ReferenceSource };
            var result = await SetAsync(owner, same);

            (result.Changed, result.Attached, result.TargetsAdded.Count).ShouldBe((false, false, 0));
        }

        owner.RunDue.ShouldBe(RepoRunDue.None);
    }

    [TestMethod]
    public async Task Attach_WithoutWhatThePolicyNeeds_IsRefused_AndChangesNothing()
    {
        var h = new RepoOwnerTestHarness();

        await using (var owner = await OpenAsync(h, provider: null))
        {
            string before = Snapshot(h);
            (await RefusedAsync(owner, NewPolicy("local"))).ShouldContain("the instance has no backup services");
            Snapshot(h).ShouldBe(before);
        }

        var provider = new RecordingProvider();
        await using var served = await OpenAsync(h, provider);
        string untouched = Snapshot(h);

        // The default of a policy is to validate times against a reference.
        (await RefusedAsync(served, new BackupPolicy(Month, "local"))).ShouldContain("reference time source");
        provider.Requests.ShouldBeEmpty();

        // Every target is asked for, and all that are not known are named.
        (await RefusedAsync(served, NewPolicy("nowhere", "local", "elsewhere"))).ShouldEndWith("knows no target with the ID 'elsewhere' or 'nowhere'.");
        provider.RequestedIds.ShouldBe(["elsewhere", "local", "nowhere"]);

        // More targets than the file can hold.
        var many = NewPolicy([.. Enumerable.Range(0, 2000).Select(i => $"target-{i:D50}")]);
        await RefusedAsync(served, many);

        Snapshot(h).ShouldBe(untouched);
        (served.HasBackupPolicy, served.IsLockHeld).ShouldBe((false, true));

        // With the time source, the same policy attaches.
        await served.DisposeAsync();
        await using var timed = await OpenAsync(h, provider, new FakeTimeSource());
        (await SetAsync(timed, new BackupPolicy(Month, "local"))).Attached.ShouldBeTrue();
    }

    [TestMethod]
    public async Task ChangeThatCannotBeUndone_IsRefusedUnlessAllowed_AndNamesEachOfThem()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk(NewPolicy("local", "offsite"));

        var provider = new RecordingProvider();
        await using var owner = await OpenAsync(h, provider);
        string before = Snapshot(h);

        var shorter = NewPolicy(TimeSpan.FromDays(29), "local", "offsite");
        string message = await RefusedAsync(owner, shorter);
        message.ShouldContain("from 30.00:00:00 to 29.00:00:00: allow it with BackupPolicyChanges.ShortenRetention.");
        message.ShouldNotContain("RemoveTargets");
        await RefusedAsync(owner, shorter, BackupPolicyChanges.RemoveTargets);

        // A target that is removed, one whose content changes, and a shorter retention, in one change.
        var all = new BackupPolicy(TimeSpan.FromDays(29), new BackupPolicyTarget("offsite") { Content = BackupTargetContent.DeletedFilesOnly })
        {
            TimeValidation = BackupTimeValidation.SystemClock,
        };

        message = await RefusedAsync(owner, all);
        message.ShouldContain("The target 'local' would be removed: allow it with BackupPolicyChanges.RemoveTargets.");
        message.ShouldContain("The content of the target 'offsite' would change from AllFiles to DeletedFilesOnly");
        message.ShouldContain("ShortenRetention");

        (await RefusedAsync(owner, all, BackupPolicyChanges.RemoveTargets)).ShouldNotContain("RemoveTargets");

        provider.Requests.ShouldBeEmpty();
        Snapshot(h).ShouldBe(before);
        owner.BackupPolicy.ShouldBe(NewPolicy("local", "offsite"));

        // All of it, once it is allowed. The provider is asked for the target that is added again.
        const BackupPolicyChanges Both = BackupPolicyChanges.RemoveTargets | BackupPolicyChanges.ShortenRetention;
        var result = await SetAsync(owner, all, Both);
        (result.Changed, result.Attached).ShouldBe((true, false));
        result.TargetsRemoved.ShouldBe(["local", "offsite"]);
        result.TargetsAdded.ShouldBe(["offsite"]);
        result.ChainsLeftOpen.ShouldBeEmpty();
        provider.RequestedIds.ShouldBe(["offsite"]);
        (owner.BackupPolicy, PolicyOnDisk(h.Layout)).ShouldBe((all, all));
    }

    [TestMethod]
    public async Task Change_AsksAnInstanceForWhatIsNewAlone()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        var policy = new BackupPolicy(Month, "local");
        h.AttachPolicyOnDisk(policy);

        // The policy needs services and a time source that the instance does not have. It needed them before the change as well.
        await using var owner = await h.OpenNewOwnerAsync(create: false);
        var longer = policy with { Retention = 2 * Month };

        (await SetAsync(owner, longer)).Changed.ShouldBeTrue();
        (await RefusedAsync(owner, longer with { Targets = [new("local"), new("offsite")] })).ShouldContain("no backup services");

        (await SetAsync(owner, longer with { TimeValidation = BackupTimeValidation.SystemClock })).Changed.ShouldBeTrue();
        (await RefusedAsync(owner, longer)).ShouldContain("reference time source");
    }

    // The provider

    [TestMethod]
    public async Task Provider_IsAskedWithNothingHeld_AndItsFailureComesOut()
    {
        var h = new RepoOwnerTestHarness();
        var provider = new RecordingProvider();
        await using var owner = await OpenAsync(h, provider);
        string before = Snapshot(h);
        var failure = new FormatException("The credentials cannot be read.");
        int entered = 0;

        provider.Inside = (id, _) =>
        {
            // The provider can use the repository: neither a run nor a commit waits for it.
            owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);
            run!.Dispose();
            entered++;

            owner.PolicyLock.IsHeldForWrite.ShouldBeFalse();
            return id is "offsite" ? Task.FromException(failure) : Task.CompletedTask;
        };

        (await Should.ThrowAsync<FormatException>(() => SetAsync(owner, NewPolicy("local", "offsite")))).ShouldBeSameAs(failure);

        entered.ShouldBe(2);
        Snapshot(h).ShouldBe(before);
        (owner.HasBackupPolicy, owner.IsLockHeld).ShouldBe((false, true));
    }

    [TestMethod]
    public async Task Provider_ThatCancelsByItself_IsNotReportedAsACancellationOfTheCall()
    {
        var h = new RepoOwnerTestHarness();
        var provider = new RecordingProvider();
        await using var owner = await OpenAsync(h, provider);
        var timeout = new TaskCanceledException("The request timed out.", new TimeoutException());
        provider.Inside = (_, _) => Task.FromException(timeout);

        var error = await Should.ThrowAsync<IOException>(() => SetAsync(owner, NewPolicy("local")));

        error.Message.ShouldContain("cancelled a request for a target by itself");
        error.InnerException.ShouldBeSameAs(timeout);
        (owner.IsLockHeld, PolicyOnDisk(h.Layout)).ShouldBe((true, null));
    }

    [TestMethod]
    public async Task Provider_IsCancelledByTheCallersToken_AndByADispose()
    {
        var h = new RepoOwnerTestHarness();
        var provider = new RecordingProvider();
        await using var owner = await OpenAsync(h, provider);
        using var cancellation = new CancellationTokenSource();
        var asked = new SemaphoreSlim(0);

        provider.Inside = async (_, token) =>
        {
            asked.Release();
            await Task.Delay(Timeout.Infinite, token);
        };

        var canceled = owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, cancellation.Token);
        (await asked.WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBeTrue();
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => canceled.WaitAsync(_timeout));

        var disposed = SetAsync(owner, NewPolicy("local"));
        (await asked.WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBeTrue();
        await owner.DisposeAsync().AsTask().WaitAsync(_timeout, TestContext.CancellationToken);
        await Should.ThrowAsync<ObjectDisposedException>(() => disposed.WaitAsync(_timeout));

        PolicyOnDisk(h.Layout).ShouldBeNull();
    }

    // Between runs

    [TestMethod]
    public async Task Attach_WaitsForARunThatIsInsideItsSteps_AndARunThatComesMeanwhileWaitsForTheAttach()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        using var cancellation = new CancellationTokenSource();

        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        var canceled = owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, cancellation.Token);
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.PolicyFileWriting);
        var attach = SetAsync(owner, NewPolicy("local"));

        // The wait has no bound but the caller's token.
        await Task.Delay(50, TestContext.CancellationToken);
        (canceled.IsCompleted, attach.IsCompleted).ShouldBe((false, false));
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => canceled.WaitAsync(_timeout));
        BackupEntries(h.Layout).ShouldBeEmpty();

        run!.Dispose();
        gate.WaitUntilReached();

        owner.TryEnterRun(out _).ShouldBe(RepoRunEntry.RunInProgress);
        var called = new RepoHousekeeping(owner, h.Time).RunAsync(TestContext.CancellationToken);
        await Task.Delay(50, TestContext.CancellationToken);
        called.IsCompleted.ShouldBeFalse();

        gate.Open();
        (await attach.WaitAsync(_timeout, TestContext.CancellationToken)).Attached.ShouldBeTrue();

        // The run that waited goes by the policy.
        var result = await called.WaitAsync(_timeout, TestContext.CancellationToken);
        (result.Outcome, result.HasBackupPolicy, result.Targets.Count).ShouldBe((FileRepoRunOutcome.Completed, true, 1));
    }

    [TestMethod]
    public async Task CallsThatOverlap_EachCompareWithWhatTheOneBeforeLeft()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.PolicyFileWriting);

        var first = SetAsync(owner, NewPolicy("local"));
        gate.WaitUntilReached();

        // Both compared with a repository that has no policy, or are about to.
        var same = SetAsync(owner, NewPolicy("local"));
        var other = SetAsync(owner, NewPolicy("offsite"));
        await Task.Delay(50, TestContext.CancellationToken);
        gate.Open();

        (await first.WaitAsync(_timeout, TestContext.CancellationToken)).Attached.ShouldBeTrue();
        (await same.WaitAsync(_timeout, TestContext.CancellationToken)).Changed.ShouldBeFalse();

        // It would now remove a target, which it did not allow.
        (await Should.ThrowAsync<InvalidOperationException>(() => other.WaitAsync(_timeout))).Message.ShouldContain("'local' would be removed");
        PolicyOnDisk(h.Layout).ShouldBe(NewPolicy("local"));
    }

    // Against a commit that removes

    [TestMethod]
    public async Task Attach_WhileACommitIsRemoving_WaitsUntilItHasStopped_AndTheCommitRemovesEverything()
    {
        await using var h = await CreateRemovingAsync();
        var (transaction, deleted) = await DeletingAsync(h, 2);
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        h.Owner.Groups.MovingHook = moving =>
        {
            if (moving != deleted[0].Guid)
                return;

            reached.Set();
            release.Wait(_timeout).ShouldBeTrue();
        };

        var commit = Task.Run(async () => await transaction.CommitAsync(_ => Task.CompletedTask), TestContext.CancellationToken);
        reached.Wait(_timeout, TestContext.CancellationToken).ShouldBeTrue();

        var attach = SetAsync(h.Owner, NewPolicy("local"));
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Owner.PolicyLock.WaitingWriteCount is 1);

        // Nothing is written while the commit removes by the rule of a repository without a policy.
        (h.Repo.Layout.Backup.PolicyFile.Exists, attach.IsCompleted).ShouldBe((false, false));
        release.Set();

        (await commit.WaitAsync(_timeout, TestContext.CancellationToken)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await attach.WaitAsync(_timeout, TestContext.CancellationToken)).Attached.ShouldBeTrue();
        deleted.ShouldAllBe(f => !h.HasGroup(f));
        PolicyOnDisk(h.Repo.Layout).ShouldNotBeNull();
    }

    [TestMethod]
    public async Task SessionStart_ThatLoadsAPolicyWhileACommitIsRemoving_WaitsForTheGroupItIsOn_AndTheRemovalStopsThere()
    {
        await using var h = await CreateRemovingAsync();
        var (transaction, deleted) = await DeletingAsync(h, 2);
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        h.Owner.Groups.MovingHook = moving =>
        {
            if (moving != deleted[0].Guid)
                return;

            reached.Set();
            release.Wait(_timeout).ShouldBeTrue();
        };

        var commit = Task.Run(async () => await transaction.CommitAsync(_ => Task.CompletedTask), TestContext.CancellationToken);
        reached.Wait(_timeout, TestContext.CancellationToken).ShouldBeTrue();

        // The session ends, and another instance attaches a policy before this one takes the lock again.
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        h.Repo.AttachPolicyOnDisk();

        var take = h.Owner.EnsureLockAsync(TestContext.CancellationToken).AsTask();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Owner.PolicyLock.WaitingWriteCount is 1);
        (take.IsCompleted, h.Owner.HasBackupPolicy).ShouldBe((false, false));
        release.Set();

        (await commit.WaitAsync(_timeout, TestContext.CancellationToken)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        await take.WaitAsync(_timeout, TestContext.CancellationToken);

        (h.Owner.HasBackupPolicy, h.Owner.SessionCount).ShouldBe((true, 2));
        (h.HasGroup(deleted[0]), h.HasGroup(deleted[1])).ShouldBe((false, true));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_ThatComesWhileAnAttachWrites_WaitsForIt_AndGoesByWhatItCameTo(bool attachFails)
    {
        await using var h = await CreateRemovingAsync();
        var (transaction, deleted) = await DeletingAsync(h, 2);
        var gate = RepoOwnerTestHarness.HoldAt(h.Owner, RepoOwnerStep.PolicyFileWritten);

        if (attachFails)
            InterruptAt(h.Owner, RepoOwnerStep.PolicyInfoFileWriting);

        var attach = SetAsync(h.Owner, NewPolicy("local"));
        gate.WaitUntilReached();

        var commit = Task.Run(async () => await transaction.CommitAsync(_ => Task.CompletedTask), TestContext.CancellationToken);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Owner.PolicyLock.WaitingReadCount is 1);
        deleted.ShouldAllBe(f => h.HasGroup(f));
        gate.Open();

        if (attachFails)
            await Should.ThrowAsync<InterruptedException>(() => attach.WaitAsync(_timeout));
        else
            (await attach.WaitAsync(_timeout, TestContext.CancellationToken)).Attached.ShouldBeTrue();

        // Under the policy the commit removes nothing. Without it, it removes what it deleted.
        (await commit.WaitAsync(_timeout, TestContext.CancellationToken)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        deleted.ShouldAllBe(f => h.HasGroup(f) == !attachFails);
    }

    [TestMethod]
    public async Task Commit_NeverWaitsForARun_OnAccountOfAnAttachThatWaitsForIt()
    {
        await using var h = await CreateRemovingAsync();
        var (transaction, deleted) = await DeletingAsync(h, 2);
        h.Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        var attach = SetAsync(h.Owner, NewPolicy("local"));
        await Task.Delay(50, TestContext.CancellationToken);

        (await transaction.CommitAsync(_ => Task.CompletedTask).AsTask().WaitAsync(_timeout, TestContext.CancellationToken))
            .Outcome.ShouldBe(JournalCommitOutcome.Committed);

        deleted.ShouldAllBe(f => !h.HasGroup(f));
        (attach.IsCompleted, h.Owner.PolicyLock.WaitingWriteCount).ShouldBe((false, 0));

        run!.Dispose();
        (await attach.WaitAsync(_timeout, TestContext.CancellationToken)).Attached.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Attach_ThatCannotHaveThePolicyLockInTime_Throws_WithNothingAttached_AndCanBeMadeAgain()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h, accessWait: _shortWait);

        using (await owner.PolicyLock.EnterReadGuardAsync(TestContext.CancellationToken))
        {
            var watch = Stopwatch.StartNew();
            await Should.ThrowAsync<TimeoutException>(() => SetAsync(owner, NewPolicy("local")).WaitAsync(_timeout));
            watch.Elapsed.ShouldBeGreaterThanOrEqualTo(_shortWait - TimeSpan.FromMilliseconds(50));
        }

        (owner.HasBackupPolicy, owner.IsLockHeld, owner.PolicyLock.WaitingWriteCount).ShouldBe((false, true, 0));
        BackupEntries(h.Layout).ShouldBe(["changes/", "targets/"]);

        // The entry was left: a run can start, and so can the next call.
        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);
        run!.Dispose();
        (await SetAsync(owner, NewPolicy("local"))).Attached.ShouldBeTrue();
    }

    // Ownership

    [TestMethod]
    [DataRow("PolicyChangeEntered")]
    [DataRow("PolicyDirectoriesReady")]
    [DataRow("PolicyFileReady")]
    [DataRow("PolicyFileWritten")]
    [DataRow("PolicyInfoFileReady")]
    public async Task Attach_WhoseOwnershipIsLostBeforeAChange_StopsThere_AndTheCallCanBeMadeAgain(string lostAt)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        var policy = NewPolicy("local");
        WriteTargetFiles(h.Layout, "gone");

        FailProbeAfter(owner, Enum.Parse<RepoOwnerStep>(lostAt));
        var error = await Should.ThrowAsync<IOException>(() => SetAsync(owner, policy).WaitAsync(_timeout));

        error.Message.ShouldContain("session ended while the backup policy was being changed");
        (owner.IsLockHeld, owner.HasBackupPolicy, owner.PolicyLock.IsHeldForWrite).ShouldBe((false, false, false));
        PolicyOnDisk(h.Layout).ShouldBeNull();

        List<string> left = lostAt switch
        {
            // The leftover may be a file that the new owner has written.
            "PolicyChangeEntered" => ["targets/", "targets/gone"],
            "PolicyDirectoriesReady" => ["changes/", "targets/"],

            // Written while the instance was the owner, and not moved into place once it was not.
            "PolicyFileReady" => ["changes/", "policy.tmp", "targets/"],
            _ => ["changes/", "policy", "targets/"],
        };

        BackupEntries(h.Layout).ShouldBe(left);

        // The next call takes the lock and attaches.
        (await SetAsync(owner, policy)).Attached.ShouldBeTrue();
        (owner.SessionCount, PolicyOnDisk(h.Layout)).ShouldBe((2, policy));
    }

    [TestMethod]
    [DataRow("PolicyDirectoriesReady")]
    [DataRow("PolicyFileReady")]
    public async Task Change_WhoseOwnershipIsLostBeforeTheMove_LeavesThePolicyAsItWas(string lostAt)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = await OpenAsync(h);

        FailProbeAfter(owner, Enum.Parse<RepoOwnerStep>(lostAt));
        await Should.ThrowAsync<IOException>(() => SetAsync(owner, NewPolicy("local", "offsite")).WaitAsync(_timeout));

        PolicyOnDisk(h.Layout).ShouldBe(RepoOwnerTestHarness.Policy);
        (await SetAsync(owner, NewPolicy("local", "offsite"))).TargetsAdded.ShouldBe(["offsite"]);
    }

    [TestMethod]
    public async Task Attach_WhoseSessionEndsWhileItWaitsForThePolicyLock_SaysSo()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);

        using (await owner.PolicyLock.EnterReadGuardAsync(TestContext.CancellationToken))
        {
            var attach = SetAsync(owner, NewPolicy("local"));
            await RepoOwnerTestHarness.WaitUntilAsync(() => owner.PolicyLock.WaitingWriteCount is 1);

            RepoOwnerTestHarness.FailHealthCheck(owner);
            (await Should.ThrowAsync<IOException>(() => attach.WaitAsync(_timeout))).Message.ShouldContain("session ended");
        }

        (await SetAsync(owner, NewPolicy("local"))).Attached.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Dispose_WhileACallWaits_EndsIt_AndNothingIsWritten()
    {
        var h = new RepoOwnerTestHarness();

        // For the policy lock.
        var owner = await OpenAsync(h);

        using (await owner.PolicyLock.EnterReadGuardAsync(TestContext.CancellationToken))
        {
            var attach = SetAsync(owner, NewPolicy("local"));
            await RepoOwnerTestHarness.WaitUntilAsync(() => owner.PolicyLock.WaitingWriteCount is 1);

            await owner.DisposeAsync().AsTask().WaitAsync(_timeout, TestContext.CancellationToken);
            await Should.ThrowAsync<ObjectDisposedException>(() => attach.WaitAsync(_timeout));
        }

        // For a run.
        var next = await OpenAsync(h);
        next.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);
        var waiting = SetAsync(next, NewPolicy("local"));
        await Task.Delay(50, TestContext.CancellationToken);

        var dispose = next.DisposeAsync().AsTask();
        run!.Dispose();
        await dispose.WaitAsync(_timeout, TestContext.CancellationToken);
        await Should.ThrowAsync<ObjectDisposedException>(() => waiting.WaitAsync(_timeout));
        await Should.ThrowAsync<ObjectDisposedException>(() => SetAsync(next, NewPolicy("local")));

        PolicyOnDisk(h.Layout).ShouldBeNull();
    }

    [TestMethod]
    public async Task Cancellation_OnceTheWritesHaveBegun_IsNoLongerObserved()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        using var cancellation = new CancellationTokenSource();

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyFileWriting)
                cancellation.Cancel();
        };

        (await owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, cancellation.Token)).Attached.ShouldBeTrue();
        PolicyOnDisk(h.Layout).ShouldBe(NewPolicy("local"));

        await Should.ThrowAsync<OperationCanceledException>(() => owner.SetBackupPolicyAsync(NewPolicy("local", "third"), default, cancellation.Token));
    }

    [TestMethod]
    public async Task Cancellation_WhileTheCallWaitsForThePolicyLock_EndsIt_AndNothingIsWritten()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        using var cancellation = new CancellationTokenSource();

        using (await owner.PolicyLock.EnterReadGuardAsync(TestContext.CancellationToken))
        {
            var attach = owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, cancellation.Token);
            await RepoOwnerTestHarness.WaitUntilAsync(() => owner.PolicyLock.WaitingWriteCount is 1);

            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => attach.WaitAsync(_timeout));
        }

        (owner.IsLockHeld, owner.HasBackupPolicy, owner.PolicyLock.IsHeldForWrite).ShouldBe((true, false, false));
        BackupEntries(h.Layout).ShouldBe(["changes/", "targets/"]);
    }

    [TestMethod]
    public async Task Cancellation_OnceAWriteHasReachedTheDisk_AndTheSessionEnds_IsNotReportedAsOne()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = await OpenAsync(h);
        using var cancellation = new CancellationTokenSource();

        // A cancellation says that the policy was not changed. Here it was.
        owner.StepHook = step =>
        {
            if (step is not RepoOwnerStep.PolicyFileMoved)
                return;

            owner.StepHook = null;
            cancellation.Cancel();
            RepoOwnerTestHarness.FailHealthCheck(owner);
            throw new IOException("The directory could not be flushed.");
        };

        var error = await Should.ThrowAsync<IOException>(
            () => owner.SetBackupPolicyAsync(NewPolicy("local", "third"), BackupPolicyChanges.None, cancellation.Token).WaitAsync(_timeout));

        error.Message.ShouldContain("session ended while the backup policy was being changed");
        PolicyOnDisk(h.Layout).ShouldBe(NewPolicy("local", "third"));
    }

    // Writes that fail

    [TestMethod]
    [DataRow("PolicyFileWriting", 8)]
    [DataRow("PolicyFileMoved", 11)]
    [DataRow("PolicyInfoFileWriting", 8)]
    [DataRow("PolicyInfoFileMoved", 11)]
    public async Task Write_ThatFails_IsMadeAgain_EachTimeAfterNewOwnershipChecks(string failing, int checks)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        int failures = 0;
        int probes = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                probes++;

            if (step == Enum.Parse<RepoOwnerStep>(failing) && ++failures <= 3)
                throw new IOException("A reader has the file open.");
        };

        (await SetAsync(owner, NewPolicy("local"))).Attached.ShouldBeTrue();
        (failures, probes).ShouldBe((4, checks));
        PolicyOnDisk(h.Layout).ShouldBe(NewPolicy("local"));
        (owner.BackupPolicy, owner.SessionCount).ShouldBe((NewPolicy("local"), 1));
    }

    [TestMethod]
    [DataRow("PolicyFileMoved", false)]
    [DataRow("PolicyInfoFileMoved", false)]
    [DataRow("PolicyFileMoved", true)]
    public async Task Write_ThatReachesTheDiskAndGoesOnFailing_GivesTheSessionUp_OnlyIfTheRepositoryHasThePolicyThen(string failing, bool isChange)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        if (isChange)
            h.AttachPolicyOnDisk();

        await using var owner = await OpenAsync(h, accessWait: _shortWait);
        var before = owner.BackupPolicy;
        var policy = NewPolicy("local", "third");
        var failure = new IOException("The directory could not be flushed.");

        owner.StepHook = step =>
        {
            if (step == Enum.Parse<RepoOwnerStep>(failing))
                throw failure;
        };

        (await Should.ThrowAsync<IOException>(() => SetAsync(owner, policy).WaitAsync(_timeout))).ShouldBeSameAs(failure);
        owner.StepHook = null;

        // An attach has happened only once the info file says so: without it the policy file that is there means nothing.
        bool isInForce = isChange || failing is "PolicyInfoFileMoved";
        PolicyFileOnDisk(h.Layout).Policy.ShouldBe(policy);
        PolicyOnDisk(h.Layout).ShouldBe(isInForce ? policy : null);
        (owner.IsLockHeld, owner.BackupPolicy, owner.PolicyLock.IsHeldForWrite).ShouldBe((!isInForce, before, false));

        // The next take loads what is on disk.
        (await owner.TryEnsureLockAsync(_timeout, TestContext.CancellationToken)).Status.ShouldBe(RepoLockStatus.Held);
        (owner.BackupPolicy, owner.SessionCount).ShouldBe((isInForce ? policy : null, isInForce ? 2 : 1));
    }

    [TestMethod]
    public async Task Write_ThatFails_AndLeavesAPolicyThatCannotBeRead_GivesTheSessionUp()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = await OpenAsync(h);

        owner.StepHook = step =>
        {
            if (step is not RepoOwnerStep.PolicyFileWriting)
                return;

            File.WriteAllText(h.Layout.Backup.PolicyFile.PathExport, "not a policy");
            throw new InterruptedException();
        };

        await Should.ThrowAsync<InterruptedException>(() => SetAsync(owner, NewPolicy("local", "third")).WaitAsync(_timeout));
        (owner.IsLockHeld, owner.PolicyLock.IsHeldForWrite).ShouldBe((false, false));
    }

    [TestMethod]
    [DataRow("PolicyFileWriting")]
    [DataRow("PolicyInfoFileWriting")]
    public async Task Write_ThatGoesOnFailing_ComesOutAfterTheAccessWait_AndTheRepositoryHasNoPolicy(string failing)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h, accessWait: _shortWait);
        var failure = new IOException("The volume is full.");

        owner.StepHook = step =>
        {
            if (step == Enum.Parse<RepoOwnerStep>(failing))
                throw failure;
        };

        (await Should.ThrowAsync<IOException>(() => SetAsync(owner, NewPolicy("local")).WaitAsync(_timeout))).ShouldBeSameAs(failure);
        owner.StepHook = null;

        // The session goes on: what is on disk is what the instance knows.
        (owner.IsLockHeld, owner.HasBackupPolicy, owner.PolicyLock.IsHeldForWrite).ShouldBe((true, false, false));
        PolicyOnDisk(h.Layout).ShouldBeNull();
        (await SetAsync(owner, NewPolicy("local"))).Attached.ShouldBeTrue();
        owner.SessionCount.ShouldBe(1);
    }

    [TestMethod]
    public async Task Write_WhileAReaderHasTheFileOpen_WaitsForTheReader()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open keeps another from being renamed over it");

        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = await OpenAsync(h);
        using var retried = new ManualResetEventSlim();
        int tries = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyFileWriting && Interlocked.Increment(ref tries) is 2)
                retried.Set();
        };

        Task<BackupPolicyChangeResult> change;

        using (new FileStream(h.Layout.Backup.PolicyFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            change = SetAsync(owner, NewPolicy("local", "third"));
            retried.Wait(_timeout, TestContext.CancellationToken).ShouldBeTrue();
        }

        (await change.WaitAsync(_timeout, TestContext.CancellationToken)).Changed.ShouldBeTrue();
        PolicyOnDisk(h.Layout).ShouldBe(NewPolicy("local", "third"));
        BackupEntries(h.Layout).ShouldNotContain("policy.tmp");
    }

    // Interruptions

    [TestMethod]
    [DataRow("PolicyChangeEntered", false)]
    [DataRow("PolicyDirectoriesReady", false)]
    [DataRow("PolicyFileWriting", false)]
    [DataRow("PolicyFileReady", false)]
    [DataRow("PolicyFileMoved", false)]
    [DataRow("PolicyFileWritten", false)]
    [DataRow("PolicyInfoFileWriting", false)]
    [DataRow("PolicyInfoFileReady", false)]
    [DataRow("PolicyInfoFileMoved", true)]
    [DataRow("PolicyInfoFileWritten", true)]
    public async Task Attach_InterruptedAtAStep_IsWhollyMadeOrNotAtAll_ForTheNextInstance(string interruptedAt, bool isAttached)
    {
        _attachSteps.ShouldContain(Enum.Parse<RepoOwnerStep>(interruptedAt));

        var h = new RepoOwnerTestHarness();
        var policy = NewPolicy("local");

        await using (var owner = await OpenAsync(h))
        {
            InterruptAt(owner, Enum.Parse<RepoOwnerStep>(interruptedAt));
            await Should.ThrowAsync<InterruptedException>(() => SetAsync(owner, policy).WaitAsync(_timeout));

            // The instance that was interrupted does not go on with a session that knows something else than what is on disk.
            (owner.IsLockHeld, owner.HasBackupPolicy).ShouldBe((!isAttached, false));
            owner.PolicyLock.IsHeldForWrite.ShouldBeFalse();
        }

        var provider = new RecordingProvider();
        await using var next = await OpenAsync(h, provider);
        next.BackupPolicy.ShouldBe(isAttached ? policy : null);

        // The call made again finishes what is left.
        var result = await SetAsync(next, policy);
        (result.Changed, result.Attached).ShouldBe((!isAttached, !isAttached));
        PolicyOnDisk(h.Layout).ShouldBe(policy);
        BackupEntries(h.Layout).ShouldBe(["changes/", "policy", "targets/"]);
    }

    [TestMethod]
    [DataRow("PolicyChangeEntered", false)]
    [DataRow("PolicyDirectoriesReady", false)]
    [DataRow("PolicyFileWriting", false)]
    [DataRow("PolicyFileReady", false)]
    [DataRow("PolicyFileMoved", true)]
    [DataRow("PolicyFileWritten", true)]
    public async Task Change_InterruptedAtAStep_LeavesTheOldPolicyOrTheNewOne_AndTheInstanceLoadsIt(string interruptedAt, bool isChanged)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = await OpenAsync(h);
        var policy = NewPolicy("local", "offsite");

        InterruptAt(owner, Enum.Parse<RepoOwnerStep>(interruptedAt));
        await Should.ThrowAsync<InterruptedException>(() => SetAsync(owner, policy).WaitAsync(_timeout));

        // A write that was made and that the call did not see the end of gives the hold up, and the next take loads the policy as it is.
        owner.IsLockHeld.ShouldBe(!isChanged);
        await owner.EnsureLockAsync(TestContext.CancellationToken);
        owner.BackupPolicy.ShouldBe(isChanged ? policy : RepoOwnerTestHarness.Policy);
        owner.BackupPolicy.ShouldBe(PolicyOnDisk(h.Layout));
    }

    // Leftovers of targets

    [TestMethod]
    public async Task Attach_RemovesEveryLeftoverOfATarget_AndAChangeThoseThatThePolicyBeforeDoesNotName()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);

        WriteTargetFiles(h.Layout, "local", "local.base", "local.tmp", "old", "old.base.tmp", "Not a target");
        await SetAsync(owner, NewPolicy("local"));
        TargetFiles(h.Layout).ShouldBe(["Not a target"]);

        // The target that is added must not find a cursor of an earlier chain of the same ID.
        WriteTargetFiles(h.Layout, "local", "local.base", "local.tmp", "offsite", "offsite.base", "offsite.tmp", "offsite.base.tmp");
        await SetAsync(owner, NewPolicy("local", "offsite"));
        TargetFiles(h.Layout).ShouldBe(["Not a target", "local", "local.base", "local.tmp"]);

        // Nor does a change leave the files of a chain of another content kind.
        WriteCursorAndBase(h.Layout, "local", BackupTargetContent.AllFiles);
        WriteCursorAndBase(h.Layout, "offsite", BackupTargetContent.DeletedFilesOnly);
        await SetAsync(owner, NewPolicy(2 * Month, "local", "offsite"));
        TargetFiles(h.Layout).ShouldBe(["Not a target", "local", "local.base"]);
    }

    [TestMethod]
    public async Task Attach_WhoseLeftoverCannotBeDeleted_Fails_AndAttachesNothing()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        WriteTargetFiles(h.Layout, "local");

        using (new FileStream(h.Layout.Backup.GetCursorFile("local").PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Should.ThrowAsync<IOException>(() => SetAsync(owner, NewPolicy("local")));

        (owner.IsLockHeld, owner.HasBackupPolicy, PolicyOnDisk(h.Layout)).ShouldBe((true, false, null));
        (await SetAsync(owner, NewPolicy("local"))).Attached.ShouldBeTrue();
        TargetFiles(h.Layout).ShouldBeEmpty();
    }

    // The pass of a target that stays in the policy goes on during a change, and replaces its cursor and deletes its base file.
    [TestMethod]
    public async Task Change_WhileAFileOfATargetThatStaysIsNotThere_GoesOn_AndKeepsTheOthers()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h);
        await SetAsync(owner, NewPolicy("local", "offsite"));
        WriteCursorAndBase(h.Layout, "local", BackupTargetContent.AllFiles);
        WriteCursorAndBase(h.Layout, "offsite", BackupTargetContent.AllFiles);

        // The files are listed, and each file of one target goes right before it is read.
        owner.StepHook = step =>
        {
            if (step is not RepoOwnerStep.TargetFileReading)
                return;

            h.Layout.Backup.GetCursorFile("local").Delete();
            h.Layout.Backup.GetBaseFile("local").Delete();
            owner.StepHook = null;
        };

        (await SetAsync(owner, NewPolicy(2 * Month, "local", "offsite"))).Changed.ShouldBeTrue();

        owner.StepHook.ShouldBeNull();
        PolicyOnDisk(h.Layout).ShouldBe(NewPolicy(2 * Month, "local", "offsite"));
        TargetFiles(h.Layout).ShouldBe(["offsite", "offsite.base"]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Change_WhileTheCursorOfATargetThatStaysIsDenied_TriesAgain_AndFailsOnlyIfItGoesOn(bool endsInTime)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await OpenAsync(h, endsInTime ? _timeout : _shortWait);
        await SetAsync(owner, NewPolicy("local"));
        WriteCursorAndBase(h.Layout, "local", BackupTargetContent.AllFiles);

        int reads = 0;

        // As the open of a file that is being replaced can be.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TargetFileReading && (++reads < 3 || !endsInTime))
                throw new UnauthorizedIOAccessException("Access is denied.");
        };

        if (endsInTime)
        {
            (await SetAsync(owner, NewPolicy(2 * Month, "local")).WaitAsync(_timeout)).Changed.ShouldBeTrue();
            reads.ShouldBeGreaterThanOrEqualTo(3);
        }
        else
        {
            // This shows only that the call does not give up before its wait is over. It is no test of the retries, which the other row is: how many fit in
            // the wait is up to the machine, and a call that only waited would pass.
            var watch = Stopwatch.StartNew();
            await Should.ThrowAsync<UnauthorizedIOAccessException>(() => SetAsync(owner, NewPolicy(2 * Month, "local")).WaitAsync(_timeout));
            watch.Elapsed.ShouldBeGreaterThanOrEqualTo(_shortWait - TimeSpan.FromMilliseconds(50));
        }

        owner.StepHook = null;
        PolicyOnDisk(h.Layout).ShouldBe(NewPolicy(endsInTime ? 2 * Month : Month, "local"));
        TargetFiles(h.Layout).ShouldBe(["local", "local.base"]);
    }

    private static async Task<RepoOwner> OpenAsync(RepoOwnerTestHarness h, TimeSpan? accessWait = null)
    {
        return await OpenAsync(h, new RecordingProvider(), accessWait: accessWait);
    }

    // An owner whose backup services are the provider and the time source, or that has none without a provider. A short access wait is for what the test
    // makes run out, and an open that it is too short for is waited for with the usual one.
    private static async Task<RepoOwner> OpenAsync(
        RepoOwnerTestHarness h, RecordingProvider? provider, IReferenceTimeSource? timeSource = null, TimeSpan? accessWait = null)
    {
        if (!h.Layout.IsRepository)
            await h.CreateRepositoryAsync();

        var owner = h.NewOwner(accessWait: accessWait, backupServices: provider?.ToServices(timeSource));
        (await owner.TryEnsureLockAsync(_timeout)).Status.ShouldBe(RepoLockStatus.Held);

        return owner;
    }

    private Task<BackupPolicyChangeResult> SetAsync(RepoOwner owner, BackupPolicy policy, BackupPolicyChanges allowed = BackupPolicyChanges.None)
    {
        return owner.SetBackupPolicyAsync(policy, allowed, TestContext.CancellationToken);
    }

    private async Task<string> RefusedAsync(RepoOwner owner, BackupPolicy policy, BackupPolicyChanges allowed = BackupPolicyChanges.None)
    {
        return (await Should.ThrowAsync<InvalidOperationException>(() => SetAsync(owner, policy, allowed))).Message;
    }

    // What a call that is refused must not have touched.
    private static string Snapshot(RepoOwnerTestHarness h)
    {
        string backup = h.Layout.Backup.Directory.Exists ? RepoOwnerTestHarness.TreeSnapshot(h.Layout.Backup.Directory) : "none";
        return File.ReadAllText(h.Layout.InfoFilePath.PathExport) + backup;
    }

    private static void InterruptAt(RepoOwner owner, RepoOwnerStep where)
    {
        var previous = owner.StepHook;

        owner.StepHook = step =>
        {
            previous?.Invoke(step);

            if (step == where)
            {
                owner.StepHook = null;
                throw new InterruptedException();
            }
        };
    }

    // Makes the first ownership check after a step fail, as with a lock handle that has died.
    private static void FailProbeAfter(RepoOwner owner, RepoOwnerStep where)
    {
        owner.StepHook = step =>
        {
            if (step == where)
            {
                owner.StepHook = null;
                RepoOwnerTestHarness.FailNextProbe(owner);
            }
        };
    }

    // A repository without a policy whose commits remove what they delete, and whose owner can attach one.
    private static async Task<RepoTransactionTestHarness> CreateRemovingAsync()
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();

        var owner = repo.NewOwner(removalRule: DeletedFileRemoval.AtCommit, backupServices: new RecordingProvider().ToServices());
        await owner.OpenAsync(create: false);

        return RepoTransactionTestHarness.For(repo, owner);
    }

    private static async Task<(RepoTransaction Transaction, List<FileId> Deleted)> DeletingAsync(RepoTransactionTestHarness h, int count)
    {
        var transaction = h.Begin();
        var deleted = new List<FileId>(count);

        for (int i = 0; i < count; i++)
        {
            var file = new FileId(h.Repo.CreateExistingFile());
            await transaction.DeleteAsync(file);
            deleted.Add(file);
        }

        return (transaction, deleted);
    }

    // Not an exception of input or output, which a write would be tried again for.
    private sealed class InterruptedException() : Exception("The call was interrupted.");
}
