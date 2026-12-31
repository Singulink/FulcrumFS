using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// An owner of a repository with a backup policy, whose work on the targets is scripted, for the tests of the workers. The runs are not made: a test says that one
// has completed its steps, which is all that the workers get to know of a run.
internal sealed class BackupTargetWorkTestHarness : IAsyncDisposable
{
    private readonly TimeSpan? _accessWait;

    private BackupTargetWorkTestHarness(TimeSpan? accessWait) => _accessWait = accessWait;

    public RepoOwnerTestHarness Repo { get; } = new();

    public ScriptedBackupTargetWork Work { get; } = new();

    public RecordingProvider Provider { get; } = new();

    public RepoOwner Owner { get; private set; } = null!;

    public RepoBackupTargets Targets => Owner.BackupTargets;

    // With the targets that the policy names; without any, the repository has no policy. A short access wait is for what the test makes run out.
    public static Task<BackupTargetWorkTestHarness> OpenAsync(params string[] targets) => OpenAsync(null, targets);

    public static async Task<BackupTargetWorkTestHarness> OpenAsync(TimeSpan? accessWait, params string[] targets)
    {
        var h = new BackupTargetWorkTestHarness(accessWait);
        await h.Repo.CreateRepositoryAsync();

        if (targets.Length > 0)
        {
            h.Repo.AttachPolicyOnDisk(NewPolicy(targets));
            h.Repo.Layout.Backup.ChangesDirectory.Create();
            h.Repo.Layout.Backup.TargetsDirectory.Create();
        }

        await h.OpenOwnerAsync();
        return h;
    }

    // The same, with a chain for each target that is up to the run 1.
    public static Task<BackupTargetWorkTestHarness> OpenWithChainsAsync(params string[] targets) => OpenWithChainsAsync(null, targets);

    public static async Task<BackupTargetWorkTestHarness> OpenWithChainsAsync(TimeSpan? accessWait, params string[] targets)
    {
        var h = await OpenAsync(accessWait, targets);
        h.CompleteRun(1, targets);
        await h.SettleAsync(1, targets);

        return h;
    }

    // Opens the repository in an instance of its own, once the one before has been disposed.
    public async Task OpenOwnerAsync(bool hasManualTimers = false)
    {
        Work.NoteNewInstance();

        Owner = Repo.NewOwner(
            accessWait: _accessWait, backupServices: Provider.ToServices(), backupTargetWork: Work, hasManualTimers: hasManualTimers);

        (await Owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
    }

    // The change set that the run with a number has sealed, the same for each call.
    public static ChangeSetReference ChangeSet(long run) => new(run, new Guid((int)run, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10));

    // What a run does that has sealed a change set and completed its steps.
    public void CompleteRun(long number, params string[] basesStarted)
    {
        Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
            CompleteRun(run!, number, basesStarted);
    }

    // The same, in the entry of a run that the test has.
    public void CompleteRun(RepoRun run, long number, params string[] basesStarted)
    {
        BackupKeyFile.Write(Repo.Layout.Backup.SequenceFile, new BackupSequenceFile(ChangeSet(number)).GetContent());
        Targets.NoteSequenceFile(number);
        Targets.NoteSealed(ChangeSet(number));
        Owner.StartTargetWork(run, ChangeSet(number), basesStarted);
    }

    public BackupTargetStatus StatusOf(string targetId) => Targets.GetStatuses().Single(s => s.TargetId == targetId);

    public (BackupTargetState State, long? AppliedThroughRun) StateOf(string targetId)
    {
        var status = StatusOf(targetId);
        return (status.State, status.AppliedThroughRun);
    }

    // Waits until the targets are up to a run and nothing works on them, the last work on each of them having succeeded.
    public Task SettleAsync(long run, params string[] targets)
    {
        return RepoOwnerTestHarness.WaitUntilAsync(() => Array.TrueForAll(targets, t => StateOf(t) is (BackupTargetState.UpToDate
            or BackupTargetState.Behind, { } applied) && applied >= run));
    }

    public Task WaitForStateAsync(string targetId, BackupTargetState state)
    {
        return RepoOwnerTestHarness.WaitUntilAsync(() => StatusOf(targetId).State == state);
    }

    public Task<IReadOnlyList<BackupTargetStatus>> WaitAsync(long? throughRun = null, string? targetId = null, CancellationToken cancellationToken = default)
    {
        return Owner.WaitForTargetsAsync(throughRun, targetId, cancellationToken).WaitAsync(RepoOwnerTestHarness.Timeout, CancellationToken.None);
    }

    public BackupCursorFile? CursorOnDisk(string targetId)
    {
        var file = Repo.Layout.Backup.GetCursorFile(targetId);
        return file.Exists ? BackupCursorFile.Parse(File.ReadAllBytes(file.PathExport)).File.ShouldNotBeNull() : null;
    }

    // What a change of the policy does to the workers that names other targets, as the call that removes one is to do it.
    public async Task ChangeTargetsAsync(params string[] targets)
    {
        var policy = NewPolicy(targets);
        string[] takenAway = [.. Owner.BackupPolicy!.Targets.Except(policy.Targets).Select(t => t.Id)];

        using var closing = await Targets.CloseForAsync(takenAway, CancellationToken.None);
        using var policyHold = await Owner.PolicyLock.TryEnterWriteGuardAsync(RepoOwnerTestHarness.Timeout, CancellationToken.None);

        policyHold.IsEntered.ShouldBeTrue();
        Owner.SetLoadedPolicy(new BackupPolicyFile(policy));
    }

    // Puts files of a chain that a target has or had in the repository.
    public static void WriteCursor(RepoOwnerTestHarness repo, string targetId, Guid chainId, long run)
    {
        repo.Layout.Backup.TargetsDirectory.Create();
        var cursor = new BackupCursorFile(chainId, BackupTargetContent.AllFiles, ChangeSet(run));
        BackupKeyFile.Write(repo.Layout.Backup.GetCursorFile(targetId), cursor.GetContent());
    }

    public static void WriteBase(RepoOwnerTestHarness repo, string targetId, Guid chainId, long run)
    {
        repo.Layout.Backup.TargetsDirectory.Create();
        var file = new BackupBaseFile(chainId, BackupTargetContent.AllFiles, ChangeSet(run));
        BackupKeyFile.Write(repo.Layout.Backup.GetBaseFile(targetId), file.GetContent());
    }

    public async ValueTask DisposeAsync()
    {
        await Owner.DisposeAsync();
        Work.HasOverlapped.ShouldBeFalse("two passes were made for one target at the same time");
    }
}
