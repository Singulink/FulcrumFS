using FulcrumFS.Journal;
using Singulink.Threading;

namespace FulcrumFS;

// Stands in for the repository: it has the groups of the files directory, the lock of each file, and what a take of the repository lock comes to.
// What a session asks of the lock itself it asks of its hold (see FakeJournalLockHold).
internal sealed class FakeJournalHost : IJournalHost
{
    private readonly Lock _sync;
    private readonly HashSet<Guid> _groups;
    private readonly HashSet<Guid> _stuck;
    private readonly List<Guid> _removals = [];
    private readonly List<JournalFileName> _damagedFiles = [];
    private int _busy;

    public FakeJournalHost()
    {
        _sync = new();
        _groups = [];
        _stuck = [];
    }

    // A host for another instance on the same repository: it sees the same groups, as two processes see one files directory, and has locks of
    // its own, since the lock of a file orders things within one process only.
    public FakeJournalHost(FakeJournalHost sameRepository)
    {
        _sync = sameRepository._sync;
        _groups = sameRepository._groups;
        _stuck = sameRepository._stuck;
    }

    // The lock of each file. An add holds it from before its line is written until it returns, and a rollback takes it for each file it removes.
    public KeyLocker<Guid> FileLocks { get; } = new();

    // False makes every removal fail the way a volume that has stopped answering does.
    public bool FilesReachable { get; set; } = true;

    // Called at each removal with the file's lock held, before anything is removed.
    public Action<Guid>? Removing { get; set; }

    // What a take of the repository lock comes to when the journal asks for one, which it does for a late commit only. A test makes the
    // take here, by starting a session of the journal, or says why none could be made. Without it the take is not complete in time.
    public Func<ValueTask<RepoLockResult>>? Taking { get; set; }

    // The removals that were given up because the file's lock was not had within the time the journal allowed.
    public int BusyRemovals => Volatile.Read(ref _busy);

    public int GroupCount
    {
        get {
            lock (_sync)
                return _groups.Count;
        }
    }

    public IReadOnlyList<Guid> Removals
    {
        get {
            lock (_sync)
                return [.. _removals];
        }
    }

    // The segments and carries of the journal that were reported as holding damage.
    public IReadOnlyList<JournalFileName> DamagedFiles
    {
        get {
            lock (_sync)
                return [.. _damagedFiles];
        }
    }

    public void CreateGroup(Guid fileGuid)
    {
        lock (_sync)
            _groups.Add(fileGuid);
    }

    public bool HasGroup(Guid fileGuid)
    {
        lock (_sync)
            return _groups.Contains(fileGuid);
    }

    // A stuck group cannot be moved out, as when a reader holds one of its files open.
    public void SetStuck(Guid fileGuid, bool stuck)
    {
        lock (_sync)
        {
            if (stuck)
                _stuck.Add(fileGuid);
            else
                _stuck.Remove(fileGuid);
        }
    }

    public async ValueTask<JournalGroupRemoval> RemoveGroupAsync(Guid fileGuid, TimeSpan lockWait, CancellationToken cancellationToken)
    {
        bool isLocked = false;

        try
        {
            using var fileLock = await FileLocks.LockAsync(fileGuid, lockWait, cancellationToken);
            isLocked = true;

            Removing?.Invoke(fileGuid);

            lock (_sync)
            {
                _removals.Add(fileGuid);

                if (!FilesReachable)
                    throw new IOException("The files directory cannot be reached.");

                if (!_groups.Contains(fileGuid))
                    return JournalGroupRemoval.NotFound;

                if (_stuck.Contains(fileGuid))
                    return JournalGroupRemoval.Stuck;

                _groups.Remove(fileGuid);
                return JournalGroupRemoval.Removed;
            }
        }
        catch (TimeoutException) when (!isLocked)
        {
            // The lock was not had within the time the journal allowed, which only a session start with a budget limits.
            Interlocked.Increment(ref _busy);
            return JournalGroupRemoval.Busy;
        }
    }

    public ValueTask<RepoLockResult> TryEnsureLockAsync(CancellationToken cancellationToken)
    {
        return Taking?.Invoke() ?? new(new RepoLockResult(RepoLockStatus.TimedOut));
    }

    public void ReportDamagedJournalFile(JournalFileName name)
    {
        lock (_sync)
            _damagedFiles.Add(name);
    }
}
