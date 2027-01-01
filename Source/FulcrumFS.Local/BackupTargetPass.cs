namespace FulcrumFS;

/// <summary>
/// One pass of the worker of a target: the work on that target that one run, or a caller that waits for the targets, has started (see
/// <see cref="RepoBackupTargets"/>). It says what is to be done, and holds the pass's right to change something in the repository, which goes through the
/// gate (the plan's 9.3).
/// </summary>
/// <remarks>
/// <para>
/// <b>The gate.</b> The writing of the cursor, the writing and the removal of the base file, and the destruction of groups and change sets are each made inside
/// an entry of the gate (see <see cref="EnterGate"/>). A pass that has been cancelled gets no entry any more: once a session start, a dispose or a change of the
/// policy has waited for the entries that are held, nothing that the pass does changes the repository.</para>
/// <para>
/// <b>Whoever is inside the gate waits for nothing</b> but the file system: not for a target, a run, a take of the repository lock, the lock between a commit
/// and a policy (<see cref="RepoOwner.PolicyLock"/>) or the lock of a file, and it runs no code of the host. What closes the gate waits for it while it holds the
/// first two of these.</para>
/// </remarks>
internal sealed class BackupTargetPass
{
    // The time between two tries of a file that a reader has open, as for the file of the policy.
    private static readonly TimeSpan FileRetryDelay = TimeSpan.FromMilliseconds(20);

    private readonly RepoBackupTargets _targets;
    private readonly CancellationTokenSource _cancellation = new();

    internal BackupTargetPass(
        RepoBackupTargets targets, BackupPolicyTarget target, BackupPolicy policy, ChangeSetReference through, bool startsBase, bool hasCursor)
    {
        _targets = targets;
        Target = target;
        Policy = policy;
        Through = through;
        StartsBase = startsBase;
        BeganWithoutCursor = !hasCursor;
    }

    /// <summary>
    /// Gets the target as the policy names it.
    /// </summary>
    public BackupPolicyTarget Target { get; }

    /// <summary>
    /// Gets the ID of the target.
    /// </summary>
    public string TargetId => Target.Id;

    /// <summary>
    /// Gets the ID of the repository.
    /// </summary>
    public Guid RepositoryId => _targets.RepositoryId;

    /// <summary>
    /// Gets the policy as it was when the pass began, whose values belong in the chain. A pass that goes on while the policy changes is followed by one that
    /// writes the new values.
    /// </summary>
    public BackupPolicy Policy { get; }

    /// <summary>
    /// Gets the last change set that the pass applies: that of the last run that had completed its steps when the pass began. A later one is left for a later
    /// pass, since its run has not yet removed its touches or carried its unfinished deletions on (the plan's 10.3).
    /// </summary>
    public ChangeSetReference Through { get; }

    /// <summary>
    /// Gets a value indicating whether the pass starts the base of a new chain, at <see cref="Through"/>. If not, <see cref="Position"/> has the cursor to go
    /// on from, or the base that is under way.
    /// </summary>
    public bool StartsBase { get; }

    /// <summary>
    /// Gets how far the target is, as the repository has it on disk, with what the pass has written since.
    /// </summary>
    public BackupTargetPosition Position => _targets.GetPosition(this);

    /// <summary>
    /// Gets the highest number that the repository has sealed a change set under, that of a run which has not completed its steps included. A base reads it once
    /// its walk has ended, for the first run that its chain can restore to.
    /// </summary>
    public long NewestSealedRun => _targets.NewestSealedRun;

    /// <summary>
    /// Gets the token that is cancelled when the pass has to stop: the session ended, the instance was disposed, or the target was removed from the policy. The
    /// end of the pass does not cancel it: the callbacks that the host has registered on it say that something was cut short.
    /// </summary>
    public CancellationToken CancellationToken => _cancellation.Token;

    // The fields below are read and written under the lock of the targets.

    // Whether the pass was cancelled or has ended, and gets no entry of the gate any more.
    internal bool IsRevoked { get; private set; }

    // The reading of the clock at which the pass was cancelled.
    internal long RevokedTimestamp { get; private set; }

    // Whether the target has another chain since the pass began, or none any more, as a session start has found or a call that starts a new chain has made it: what
    // the pass finds of its chain says nothing about the target then.
    internal bool IsOfFormerChain { get; set; }

    // The number of entries of the gate that the pass holds.
    internal int EntriesHeld { get; set; }

    // Whether the pass ended with a result of its own, which a wait for its target goes by, or is under way or was cancelled.
    internal bool HasAnswered { get; set; }

    // Whether the target had no complete base when the pass began.
    internal bool BeganWithoutCursor { get; }

    /// <summary>
    /// Enters the gate, after an ownership check that is made for it. The caller changes something in the repository inside the entry and disposes it at once.
    /// </summary>
    /// <exception cref="OperationCanceledException">The pass was cancelled, or the instance has lost the repository. Nothing may be changed.</exception>
    public BackupGateEntry EnterGate()
    {
        if (!_targets.TryEnterGate(this))
            throw new OperationCanceledException(CancellationToken);

        return new BackupGateEntry(_targets, this);
    }

    /// <summary>
    /// Writes the cursor of the target, inside the gate. A file that a reader has open is tried again for the usual access wait.
    /// </summary>
    /// <exception cref="ArgumentException">The cursor is past <see cref="Through"/>, before the one that is there, of another chain than the one that is there or
    /// that the base file names, or of another content kind than the target.</exception>
    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="OperationCanceledException">The pass was cancelled.</exception>
    public ValueTask WriteCursorAsync(BackupCursorFile cursor)
    {
        var position = Position;

        if (cursor.AsOf.Run > Through.Run)
            throw new ArgumentException("The cursor is past the last change set of the pass.", nameof(cursor));

        if (cursor.Content != Target.Content)
            throw new ArgumentException("The cursor is not that of a chain with the content of the target.", nameof(cursor));

        if (position.Cursor is { } current && (current.ChainId != cursor.ChainId || current.AsOf.Run > cursor.AsOf.Run))
            throw new ArgumentException("The cursor does not follow the one that the target has.", nameof(cursor));

        if (position is { Cursor: null, Base: { } begun } && begun.ChainId != cursor.ChainId)
            throw new ArgumentException("The cursor is not that of the chain whose base is under way.", nameof(cursor));

        byte[] content = cursor.GetContent();

        return ChangeAsync(
            () => BackupKeyFile.Write(_targets.Directory.GetCursorFile(TargetId), content), p => p with { Cursor = cursor }, isCursor: true);
    }

    /// <summary>
    /// Writes the base file of the target, inside the gate: before the chain is created on the target, and again before each write of its <c>chain.info</c> until the
    /// target has a cursor (see <see cref="BackupBaseFile"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The file is of another content kind than the target.</exception>
    /// <exception cref="InvalidOperationException">The target has a cursor, or the base of another chain or at another run is under way.</exception>
    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="OperationCanceledException">The pass was cancelled.</exception>
    public ValueTask WriteBaseAsync(BackupBaseFile file)
    {
        var position = Position;

        if (position is { Cursor: null, Base: { } begun })
        {
            if ((begun.ChainId, begun.Content, begun.Run) != (file.ChainId, file.Content, file.Run))
                throw new InvalidOperationException("The base of another chain is under way.");
        }
        else if (!StartsBase || !position.HasNoChain)
        {
            throw new InvalidOperationException("The base of a new chain can only begin in the pass that starts it.");
        }

        if (file.Content != Target.Content)
            throw new ArgumentException("The base is not one with the content of the target.", nameof(file));

        byte[] content = file.GetContent();
        return ChangeAsync(() => BackupKeyFile.Write(_targets.Directory.GetBaseFile(TargetId), content), p => p with { Base = file });
    }

    /// <summary>
    /// Removes the base file of the target, inside the gate, once the cursor says that the base is complete.
    /// </summary>
    /// <exception cref="InvalidOperationException">The target has no cursor.</exception>
    /// <exception cref="IOException">The file could not be deleted.</exception>
    /// <exception cref="OperationCanceledException">The pass was cancelled.</exception>
    public ValueTask RemoveBaseAsync()
    {
        if (Position.Cursor is null)
            throw new InvalidOperationException("The base file of a target stays until the target has a cursor.");

        return ChangeAsync(() => _targets.Directory.GetBaseFile(TargetId).Delete(), p => p with { Base = null });
    }

    /// <summary>
    /// Reports what the pass knows of the chain, for the status of the target. It can be called at any time, and the last report stands.
    /// </summary>
    public void ReportChain(BackupChainReport report) => _targets.ReportChain(this, report);

    // Makes one change of the target's files in the repository, each try in an entry of its own: nothing is held while it waits for the next.
    private async ValueTask ChangeAsync(Action change, Func<BackupTargetPosition, BackupTargetPosition> move, bool isCursor = false)
    {
        var retry = RetryTimer.Start(_targets.AccessWait, FileRetryDelay);

        while (true)
        {
            try
            {
                using (EnterGate())
                {
                    change();
                    _targets.Move(this, move, isCursor);
                }

                return;
            }
            catch (IOException)
            {
                if (!await retry.TryWaitAsync(CancellationToken).ConfigureAwait(false))
                    throw;
            }
        }
    }

    // MUST BE CALLED WITHIN THE LOCK OF THE TARGETS. Notes that the pass has returned: what it may have left behind gets no entry of the gate from here on.
    internal void End() => IsRevoked = true;

    // MUST BE CALLED WITHIN THE LOCK OF THE TARGETS. The callbacks of the token run on the thread pool.
    internal void Revoke()
    {
        if (IsRevoked)
            return;

        IsRevoked = true;
        RevokedTimestamp = _targets.Time.GetTimestamp();
        _cancellation.CancelAsync().ObserveFailure();
    }
}

/// <summary>
/// An entry of the gate, inside which a pass changes something in the repository (see <see cref="BackupTargetPass.EnterGate"/>).
/// </summary>
internal sealed class BackupGateEntry : IDisposable
{
    private RepoBackupTargets? _targets;
    private readonly BackupTargetPass _pass;

    internal BackupGateEntry(RepoBackupTargets targets, BackupTargetPass pass)
    {
        _targets = targets;
        _pass = pass;
    }

    /// <summary>
    /// Leaves the gate. What waits for it to be empty goes on.
    /// </summary>
    public void Dispose() => Interlocked.Exchange(ref _targets, null)?.ExitGate(_pass);
}
