namespace FulcrumFS;

/// <summary>
/// What became of the group of a file whose committed deletion was carried out (see <see cref="RepoDeletions.CarryOutAsync"/>).
/// </summary>
internal enum RepoDeletionOutcome
{
    /// <summary>
    /// The group was moved out of the files directory and destroyed. The deletion is done.
    /// </summary>
    Removed,

    /// <summary>
    /// The group was in the retained directory, where an earlier attempt had moved it, and has been destroyed. The deletion is done.
    /// </summary>
    RemovedFromRetained,

    /// <summary>
    /// The group is in neither the files directory nor the retained directory, and both could be read: the transaction that added the file rolled
    /// back, or an earlier attempt finished it. The deletion is done.
    /// </summary>
    NotFound,

    /// <summary>
    /// A backup policy is attached, and the group is in the retained directory: it was moved there now, or an earlier attempt had moved it. Readers no
    /// longer find the file. The group is destroyed only once every target holds it, which is not this type's to decide, so the deletion is not done.
    /// </summary>
    Retained,

    /// <summary>
    /// A transaction that no run has reported is adding the file. Nothing was looked at and nothing was done: the deletion waits until that add has
    /// finished.
    /// </summary>
    WaitingForAdd,

    /// <summary>
    /// The group is in the files directory without the whole-file delete marker, so the file is still readable, and the deletion is not released: a
    /// run with no cut-off takes no file away from readers. Nothing was done.
    /// </summary>
    NotReleased,

    /// <summary>
    /// The group could not be moved out of the files directory, and has the whole-file delete marker if it could be written: every reader treats the
    /// file as not found, and only the removal of its group is left.
    /// </summary>
    Stuck,

    /// <summary>
    /// The group has left the files directory and could not be destroyed, or not completely: what is left of it is in the retained directory.
    /// </summary>
    RetainedNotDestroyed,

    /// <summary>
    /// The file's lock could not be had within the time that was allowed for it, so nothing was looked at: the group is as it was.
    /// </summary>
    Busy,

    /// <summary>
    /// The file's lock was not free, was waited for and has been given back, and nothing was looked at: the group is as it was. A deletion never acts
    /// once it has waited, because the instance may have lost the repository meanwhile, and no check of ownership is made while a file's lock is
    /// held. The caller confirms ownership and calls again.
    /// </summary>
    Waited,

    /// <summary>
    /// It cannot be said where the group is: it was not found, and the files directory or the retained directory could not be read, as when the volume
    /// has stopped answering, or a look at the group failed. Nothing is finished on the strength of that.
    /// </summary>
    Unknown,
}

/// <summary>
/// The deletion step for one file (the plan's 7.3): what a committed deletion does to the group of the file it deletes.
/// </summary>
/// <remarks>
/// <para>
/// A group leaves the files directory by one rename of its directory into the retained directory, never by deleting its files in place, so it is never
/// half removed. Without a backup policy a moved group is destroyed straight away, and a deletion is done only once its group is gone. With one, the
/// group stays in the retained directory until every target holds it, and then leaves it by a rename of its own (see
/// <see cref="RepoGroups.MoveRetainedOut"/>).</para>
/// <para>
/// <b>Without a policy the group is destroyed where it is,</b> in the retained directory. A second rename for each file would buy nothing: nothing copies what
/// is there, and what cannot be destroyed is found again by its line in the carry. Once a policy is attached, such a remainder is a deletion like any other,
/// and is destroyed without having been copied, as everything is that was deleted before the first base (the plan's decision 185).</para>
/// <para>
/// <b>The rename itself says what was found, and nothing is looked at before it.</b> What each of its results means is decided in one place, for the
/// removal of a group that nothing references and for this one alike: <see cref="RepoGroups.MoveOut"/>. A group that is there and was not moved gets
/// the whole-file delete marker: it is stuck, every reader treats it as not found, and the deletion is tried again. On Windows that is what the
/// rename of a directory comes to while any file in it is open.</para>
/// <para>
/// <b>Nothing is finished on a look that failed.</b> Where a look is still needed, at a group that is not in the files directory, it is one that
/// tells "not there" from "could not be looked at" (<see cref="IAbsolutePath.State"/>), and not one that answers "no" to both
/// (<see cref="IAbsolutePath.Exists"/>). A deletion whose group could not be looked at is carried forward
/// (<see cref="RepoDeletionOutcome.Unknown"/>): finished, its line would be left out of the next carry with the group still in the files directory
/// and nothing recording the deletion.</para>
/// <para>
/// A housekeeping run calls this for each deletion that it carries out (see <see cref="RepoHousekeeping"/>). It is a type of its own so that a
/// commit under removal at commit can call the same step for the deletions of its own transaction, with a lock wait of zero.</para>
/// <para>
/// <b>The caller confirms ownership</b> before the call, and never while a file's lock is held: no check is made in here. For that reason the step
/// acts only if it has the file's lock at once (see <see cref="RepoDeletionOutcome.Waited"/>).</para>
/// </remarks>
internal sealed class RepoDeletions
{
    private readonly RepoOwner _owner;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoDeletions"/> class over an owner.
    /// </summary>
    public RepoDeletions(RepoOwner owner) => _owner = owner;

    /// <summary>
    /// Gets or sets the test hook that is called with the file's GUID when a group has been moved into the retained directory and has not been
    /// destroyed yet. <see langword="null"/> in all production use. The hook for a move that is about to be made is that of the groups
    /// (<see cref="RepoGroups.MovingHook"/>).
    /// </summary>
    internal Action<Guid>? MovedHook { get; set; }

    /// <summary>
    /// Returns <see langword="true"/> if the outcome finishes the deletion, so that its line needs no further run.
    /// </summary>
    public static bool IsDone(RepoDeletionOutcome outcome)
    {
        return outcome is RepoDeletionOutcome.Removed or RepoDeletionOutcome.RemovedFromRetained or RepoDeletionOutcome.NotFound;
    }

    /// <summary>
    /// Carries out the committed deletion of a file: takes the file's lock and, if it has it at once, does what the table below says.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="isReleased">Whether the deletion may take the file away from readers: the run has a cut-off, which made the deletion due or
    /// which the deletion, carried forward, was waiting for. A deletion that is not released is carried out only if readers have lost the file
    /// already.</param>
    /// <param name="hasBackupPolicy">Whether a backup policy is attached. With one, a group is moved to the retained directory and never destroyed here.
    /// </param>
    /// <param name="lockWait">The longest time to wait for the file's lock: <see cref="Timeout.InfiniteTimeSpan"/> to wait until the token is
    /// cancelled, which a run asks for, or zero to take the lock only if it is free. A lock that is not had in that time gives
    /// <see cref="RepoDeletionOutcome.Busy"/>, and one that is had after a wait gives <see cref="RepoDeletionOutcome.Waited"/>.</param>
    /// <param name="cancellationToken">A token that cancels the wait for the file's lock.</param>
    /// <remarks>
    /// <para>
    /// In the order in which they are looked at:</para>
    /// <list type="table">
    /// <listheader><term>What is found</term><description>What is done</description></listheader>
    /// <item><term>The file's lock is not free</term><description>It is waited for and given back, and nothing else is done
    /// (<see cref="RepoDeletionOutcome.Waited"/>, or <see cref="RepoDeletionOutcome.Busy"/> if the wait ran out).</description></item>
    /// <item><term>A transaction that no run has reported is adding the file</term><description>Nothing
    /// (<see cref="RepoDeletionOutcome.WaitingForAdd"/>). The set of files being added is asked before the disk, so that a group that an add has not
    /// created yet is never taken for one that is gone.</description></item>
    /// <item><term>The deletion is not released, and the group is in the files directory without the marker</term><description>Nothing
    /// (<see cref="RepoDeletionOutcome.NotReleased"/>). A look at the marker that fails counts as no marker.</description></item>
    /// <item><term>The group is in the files directory</term><description>It is moved into the retained directory by one rename, and without a policy
    /// destroyed there (<see cref="RepoDeletionOutcome.Removed"/>, <see cref="RepoDeletionOutcome.RetainedNotDestroyed"/>,
    /// <see cref="RepoDeletionOutcome.Retained"/>). If it is there and was not moved, it gets the whole-file delete marker
    /// (<see cref="RepoDeletionOutcome.Stuck"/>).</description></item>
    /// <item><term>Something is in the retained directory under the group's name already</term><description>Without a policy it is what an earlier
    /// removal of the same file left, since file IDs are not used twice: it is destroyed and the move made once more. With a policy nothing in the
    /// retained directory is destroyed here, and the group is stuck.</description></item>
    /// <item><term>The group is not in the files directory, and is in the retained directory</term><description>Without a policy it is destroyed
    /// (<see cref="RepoDeletionOutcome.RemovedFromRetained"/>, <see cref="RepoDeletionOutcome.RetainedNotDestroyed"/>); with one it is left
    /// (<see cref="RepoDeletionOutcome.Retained"/>).</description></item>
    /// <item><term>The group is in neither</term><description>Nothing (<see cref="RepoDeletionOutcome.NotFound"/>), provided both directories can be
    /// read and no look failed; otherwise <see cref="RepoDeletionOutcome.Unknown"/>.</description></item>
    /// </list>
    /// <para>
    /// It never throws for the file system. Every outcome can be met again: a deletion that is carried out a second time finds the group where the
    /// first attempt left it.</para>
    /// <para>
    /// When the file's lock is free the call completes synchronously. It allocates what the lock and the paths of the group cost, and, for a group
    /// that is not in the files directory, what the look at the retained directory costs: the path library answers "not there" from an exception
    /// that it catches.</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">The token was cancelled while the file's lock was waited for.</exception>
    public ValueTask<RepoDeletionOutcome> CarryOutAsync(
        Guid fileGuid, bool isReleased, bool hasBackupPolicy, TimeSpan lockWait, CancellationToken cancellationToken)
    {
        var pending = _owner.FileLocks.LockAsync(fileGuid, lockWait, cancellationToken);

        // The lock of a file is free nearly every time, and then nothing of this call outlives it.
        if (!pending.IsCompletedSuccessfully)
            return WaitAsync(pending);

        using var fileLock = pending.Result;
        return new(CarryOutLocked(fileGuid, isReleased, hasBackupPolicy));
    }

    // Waits for a lock that was not free, and gives it back. Nothing is done under it: the confirmation of ownership that the caller made before
    // the call is as old as the wait was long, and none can be made while a file's lock is held.
    private static async ValueTask<RepoDeletionOutcome> WaitAsync(ValueTask<KeyLock<Guid>> pending)
    {
        try
        {
            using var fileLock = await pending.ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return RepoDeletionOutcome.Busy;
        }

        return RepoDeletionOutcome.Waited;
    }

    private static bool TryDestroy(IAbsoluteDirectoryPath retained)
    {
        try
        {
            retained.Delete(recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What is left of it stays in the retained directory, and the deletion is tried again.
            return false;
        }
    }

    // MUST BE CALLED WITH THE FILE'S LOCK HELD, which is what orders the step against an add, a rollback and a variant operation on the same file.
    private RepoDeletionOutcome CarryOutLocked(Guid fileGuid, bool isReleased, bool hasBackupPolicy)
    {
        // The set first, and under the file's lock: an add enters its file in the set while it holds that lock, before its group exists.
        if (IsBeingAdded(fileGuid))
            return RepoDeletionOutcome.WaitingForAdd;

        var layout = _owner.Layout;

        try
        {
            if (!isReleased)
            {
                // A group that has the marker is one that readers have lost already: removing it makes nothing unreadable. Only such a group is
                // moved, so here the group is looked at before the move. A look at the marker that fails says "no marker", which keeps the file.
                var group = layout.GetGroupDirectory(fileGuid);

                if (!RepoLayout.GetDeletedMarker(group).Exists)
                {
                    // Seen: the group is there, and is still readable.
                    if (group.Exists)
                        return RepoDeletionOutcome.NotReleased;

                    // Not seen, which a look that failed says too. Only a look that tells the two apart may send the deletion on to be finished.
                    switch (group.State)
                    {
                        case EntryState.Exists:
                            return RepoDeletionOutcome.NotReleased;

                        case EntryState.ParentDoesNotExist when !layout.FilesDirectory.Exists:
                            return RepoDeletionOutcome.Unknown;

                        default:
                            return FinishOutsideFiles(fileGuid, hasBackupPolicy);
                    }
                }
            }

            var destination = layout.GetRetainedGroupDirectory(fileGuid);
            var move = _owner.Groups.MoveOut(fileGuid, destination);

            if (move is RepoGroupMove.DestinationExists && !hasBackupPolicy && TryDestroy(destination))
            {
                // The name was taken by what is left of an earlier removal of the same file, which is as deleted as this group is. File IDs are
                // not used twice, so nothing else can be there.
                move = _owner.Groups.MoveOut(fileGuid, destination);
            }

            switch (move)
            {
                case RepoGroupMove.Moved:
                    MovedHook?.Invoke(fileGuid);

                    if (hasBackupPolicy)
                        return RepoDeletionOutcome.Retained;

                    return TryDestroy(destination) ? RepoDeletionOutcome.Removed : RepoDeletionOutcome.RetainedNotDestroyed;

                case RepoGroupMove.NotFound:
                    return FinishOutsideFiles(fileGuid, hasBackupPolicy);

                case RepoGroupMove.Unreachable:
                    return RepoDeletionOutcome.Unknown;

                case RepoGroupMove.DestinationExists:
                    // The group is there and was not moved. Under a policy nothing in the retained directory is destroyed here to make room.
                    _owner.Groups.TryWriteDeletedMarker(fileGuid);
                    return RepoDeletionOutcome.Stuck;

                default:
                    return RepoDeletionOutcome.Stuck;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A look failed. Nothing is known, and nothing is finished.
            return RepoDeletionOutcome.Unknown;
        }
    }

    // Whether a transaction that no run has reported is adding the file, so that a deletion of it waits until that add has finished: one that is
    // not staged, or staged and not marked as reported. A transaction that is being rolled back holds nothing up, and neither does one that is
    // lost and has no lost file yet: its entry in the set stops a resolution from asking about the file and stops nothing else (the plan's 5.3),
    // so a deletion of the file is carried out like that of a file that a lost file lists.
    private bool IsBeingAdded(Guid fileGuid) => _owner.Journal.TryGetFileStatus(fileGuid, out var status) && status.HoldsDeletions;

    // The group is not in the files directory, which could be read. It is in the retained directory, where an earlier attempt moved it, or in
    // neither. "In neither" means that the directory does not exist while the directories that would hold it can be read: a volume that has stopped
    // answering reports every directory as missing, and must not finish anything. So the look is one that says why nothing was found, and that
    // throws if it could not look.
    private RepoDeletionOutcome FinishOutsideFiles(Guid fileGuid, bool hasBackupPolicy)
    {
        var layout = _owner.Layout;
        var retained = layout.GetRetainedGroupDirectory(fileGuid);

        switch (retained.State)
        {
            case EntryState.Exists:
                if (hasBackupPolicy)
                    return RepoDeletionOutcome.Retained;

                return TryDestroy(retained) ? RepoDeletionOutcome.RemovedFromRetained : RepoDeletionOutcome.RetainedNotDestroyed;

            case EntryState.ParentExists:
                return RepoDeletionOutcome.NotFound;

            case EntryState.ParentDoesNotExist:
                // The directories that the retained directory spreads its groups over are created with the first group in them, so this is the
                // usual answer for a group that was never moved. It is also what a retained directory that cannot be reached looks like, and a
                // look at that one which fails says that it is not there.
                return layout.RetainedDirectory.Exists ? RepoDeletionOutcome.NotFound : RepoDeletionOutcome.Unknown;

            default:
                // Something that is not a directory has the name. Nothing here puts it there, and nothing is decided from it.
                return RepoDeletionOutcome.Unknown;
        }
    }
}
