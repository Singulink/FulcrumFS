namespace FulcrumFS;

/// <summary>
/// A point in a variant operation at which a test may observe progress, hold the operation up, or throw from <see cref="RepoVariants.StepHook"/> to
/// leave what a crash at that point leaves. The hook is never set in production use.
/// </summary>
internal enum RepoVariantStep
{
    /// <summary>
    /// An add holds its variant locks, has run its pipelines and flushed the data files they made in their working directories, and has not made
    /// sure of the lock again or taken the file's lock yet.
    /// </summary>
    AddPipelinesCompleted,

    /// <summary>
    /// An add holds the file's lock and has read its slots again, and has written no touch yet.
    /// </summary>
    AddFileLocked,

    /// <summary>
    /// An add has written its touches and has changed nothing in the group yet.
    /// </summary>
    AddTouched,

    /// <summary>
    /// An add has moved its files into the group and flushed the group's directory, which is its commit point, and has not tidied the group yet.
    /// </summary>
    AddMovedIn,

    /// <summary>
    /// A retirement holds its variant locks and the file's lock, has read its slots, and has written no touch yet.
    /// </summary>
    RetirementFileLocked,

    /// <summary>
    /// A retirement has written its touches and has changed nothing in the group yet.
    /// </summary>
    RetirementTouched,

    /// <summary>
    /// A retirement has written and flushed its delete markers, which is its commit point, and has not tidied the group yet.
    /// </summary>
    RetirementMarked,
}

/// <summary>
/// The variant operations of a format version 3 repository in phase 1: the add of a variant in its three forms, the retirement of variants, and the read
/// of a variant (the plan's section 6, 7.5 and 8.3).
/// </summary>
/// <remarks>
/// <para>
/// <b>What they are.</b> Format version 2's variant operations, changed as the plan's 7.5 says for phase 1:</para>
/// <list type="bullet">
/// <item><b>They write touches</b> (<c>touched/{file-id} {variant-id}</c>, see <see cref="TouchMarker"/>), one for each variant they create or retire,
/// before they change anything in the group, in place of format version 2's hints in its cleanup directory. A touch is one create, and is not
/// flushed: the file system's ordering keeps it ahead of the change.</item>
/// <item><b>They take the file's lock</b> (<see cref="RepoOwner.FileLocks"/>) for the short step from the touch to the change, after their variant
/// locks (<see cref="RepoOwner.VariantLocks"/>), which they hold for the whole operation. The pipeline of an add runs under no file lock. Under the
/// file's lock the operation reads its slots again: an add whose variant has come to exist, or whose alias would name a data file that has gone,
/// starts again from its source, which then gives the answer the start would have given.</item>
/// <item><b>Nothing is promoted or rebased</b> (decision 30): a retired data file stays for as long as an alias names it.</item>
/// <item><b>They remove their own leftovers</b> straight after their commit point (decision 66), by the tidy of the group
/// (<see cref="RepoGroupTidy"/>), and have no delete mode. What the tidy cannot remove waits for the run that the touch brings.</item>
/// </list>
/// <para>
/// <b>Ownership.</b> Each operation makes sure of the lock first (<see cref="RepoOwner.EnsureLockAsync"/>), and an add again after its pipelines, as an
/// add of a transaction does. Before it takes the file's lock it confirms ownership, unless the last confirmation is less than a second old, as a run
/// does before each group: no check is made while a file's lock is held, so the file's lock is used only if it is had at once, and one that had to be
/// waited for is given back and ownership confirmed again. A check that fails fails the operation, with nothing changed in the group.</para>
/// <para>
/// <b>What a variant operation does with a file whose group is not readable</b>: a group with the whole-file delete marker, a group in the retained
/// directory and a file that does not exist are alike. An add throws <see cref="RepoFileNotFoundException"/>, and a retirement retires nothing. A file
/// that an unfinished transaction is adding is a file like any other while its group is there: the operation goes on, and a rollback of the
/// transaction removes the group with the variant in it; the run then removes the touch (the plan's 7.5 step 1 keeps a touch only while that add is
/// unfinished).</para>
/// <para>
/// <b>A variant ID that a touch cannot carry</b>, one longer than <see cref="TouchMarker.MaxVariantIdLength"/> (decision 81), is refused with an
/// <see cref="ArgumentException"/> before anything is done.</para>
/// <para>
/// SEAM (the change-over of the public types): a malformed or dangling alias that an operation finds is the call's own corruption event (see
/// <see cref="RepoEvents"/>), which is not raised here. The operations raise what the owner has queued once their own work is done.</para>
/// <para>
/// The repository has one of these for its owner. It is internal until the change-over of the public types, when <see cref="FileRepo"/> puts its public
/// variant methods on top of it. Thread-safe.</para>
/// </remarks>
internal sealed partial class RepoVariants
{
    /// <summary>
    /// How old the last confirmation of ownership may be for an operation to act on its group on it, as a run's steps have it.
    /// </summary>
    internal static readonly TimeSpan OwnershipRecheckInterval = TimeSpan.FromSeconds(1);

    private readonly RepoOwner _owner;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoVariants"/> class over an owner.
    /// </summary>
    public RepoVariants(RepoOwner owner) => _owner = owner;

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="RepoVariantStep"/> with the <see cref="FileId.Guid"/> of the file.
    /// <see langword="null"/> in all production use.
    /// </summary>
    internal Action<RepoVariantStep, Guid>? StepHook { get; set; }

    /// <summary>
    /// Reads a variant of a file by the rule of the plan's 8.3 for phase 1, with one listing of its group, or more until its slot is steady (see
    /// <see cref="RepoGroupListing.ReadSteady"/>). Takes no lock and raises nothing.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="variantId">The variant ID, which is normalized.</param>
    /// <param name="state">What was found where the group would be. A group that is not <see cref="RepoGroupState.Live"/> holds no variant.</param>
    /// <returns>What the slot holds.</returns>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    /// <exception cref="RepoCorruptedException">The variant has two data files or aliases.</exception>
    public RepoVariantSlot ReadVariant(FileId fileId, string variantId, out RepoGroupState state)
    {
        variantId = Utilities.VariantId.Normalize(variantId);

        var listing = new RepoGroupListing();
        state = listing.ReadSteady(_owner.Groups, fileId.Guid, [variantId]);

        return state is RepoGroupState.Live ? listing.GetSlot(variantId) : default;
    }

    /// <summary>
    /// Returns the data file that a variant of a file resolves to, or <see langword="null"/> if the variant does not exist (see
    /// <see cref="ReadVariant"/>).
    /// </summary>
    /// <remarks>
    /// SEAM (the change-over of the public types): this is what the public fetch of a variant needs from a version 3 group, without the events, the
    /// exceptions of the public fetch and its options.
    /// </remarks>
    public RepoFileInfo? TryGetVariant(FileId fileId, string variantId)
    {
        variantId = Utilities.VariantId.Normalize(variantId);
        var slot = ReadVariant(fileId, variantId, out _);

        return slot.Exists ? new RepoFileInfo(fileId, variantId, GetGroupFile(fileId.Guid, slot.DataName!)) : null;
    }

    private static RepoFileNotFoundException CreateFileNotFoundException(FileId fileId) => new($"File ID '{fileId}' was not found.");

    private static IOException CreateLockLostException()
    {
        return new IOException(
            "The instance does not own the repository any more: an ownership check failed before the variant operation changed the group. Nothing " +
            "was changed in the group, and the operation can be made again.");
    }

    private IAbsoluteFilePath GetGroupFile(Guid fileGuid, string name) => _owner.Layout.GetGroupDirectory(fileGuid).CombineFile(name, PathOptions.None);

    // Takes the locks of variants in ordinal order of their IDs, which the set is sorted in, so that two operations on one file cannot deadlock. A
    // lock that is not had within the wait throws a TimeoutException, and the locks taken before it are given back.
    private async ValueTask<List<KeyLock<(Guid File, string Variant)>>> LockVariantsAsync(
        Guid fileGuid, SortedSet<string> variantIds, TimeSpan wait, CancellationToken cancellationToken)
    {
        var locks = new List<KeyLock<(Guid File, string Variant)>>(variantIds.Count);

        try
        {
            foreach (string variantId in variantIds)
                locks.Add(await _owner.VariantLocks.LockAsync((fileGuid, variantId), wait, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            ReleaseVariants(locks);
            throw;
        }

        return locks;
    }

    private static void ReleaseVariants(List<KeyLock<(Guid File, string Variant)>> locks)
    {
        locks.ReverseDisposeAll();
        locks.Clear();
    }

    // Takes the file's lock for the step from the touch to the change. Ownership is confirmed first, and never while a file's lock is held, so the lock
    // is used only if it is had at once: one that had to be waited for is given back, and ownership is confirmed again before the next try.
    //
    // The check covers what the operation then does by path in the group and in the touched directory, as the check before each group covers a
    // run's: whatever another instance did to the group before it, the operation reads again under the lock.
    //
    // A dispose of the owner waits for the step (see RepoOwner.TryEnterActing), so that nothing is written by path once the repository lock is free:
    // the owner is told before the check and until the returned hold is disposed, and not while the lock is waited for.
    private async ValueTask<FileHold> LockFileAsync(Guid fileGuid, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (!_owner.TryEnterActing())
                throw new ObjectDisposedException(typeof(RepoOwner).FullName);

            ValueTask<KeyLock<Guid>> pending;

            try
            {
                if (!_owner.ConfirmOwnership(OwnershipRecheckInterval))
                    throw CreateLockLostException();

                pending = _owner.FileLocks.LockAsync(fileGuid, Timeout.InfiniteTimeSpan, cancellationToken);

                if (pending.IsCompletedSuccessfully)
                    return new FileHold(_owner, pending.Result);
            }
            catch
            {
                _owner.ExitActing();
                throw;
            }

            _owner.ExitActing();
            (await pending.ConfigureAwait(false)).Dispose();
        }
    }

    // What an operation says of a group that is not there to it. A files directory that cannot be reached is what a volume that has stopped answering
    // looks like, which lists every group as missing: that is a failure, and not a file that is not found.
    private Exception CreateGroupNotFoundException(FileId fileId)
    {
        return _owner.Layout.FilesDirectory.Exists
            ? CreateFileNotFoundException(fileId)
            : new IOException("The files directory of the repository cannot be reached, so the variant operation changed nothing.");
    }

    // MUST BE CALLED WITH THE FILE'S LOCK HELD, before the change that the touches cover. Writes them, and notes that a run is due: a touch is left for
    // the next run whatever the operation comes to.
    //
    // ACTS BY PATH: the touches are created. The check made before the file's lock was taken covers it.
    private void WriteTouches(List<TouchMarker> touches)
    {
        if (touches.Count is 0)
            return;

        try
        {
            foreach (var touch in touches)
                _owner.Layout.Touched.TryCreate(touch);
        }
        finally
        {
            // The schedule hears of a touch through the note, which makes a run due by rule 1 as a line does (the plan's 7.7).
            _owner.NoteRunDue(RepoRunDue.LeftByOperation);
        }
    }

    // The file's lock for the locked step of an operation, with the owner's note that something acts by path, which ends after the lock is given back.
    private sealed class FileHold : IDisposable
    {
        private readonly RepoOwner _owner;
        private KeyLock<Guid> _fileLock;

        public FileHold(RepoOwner owner, KeyLock<Guid> fileLock)
        {
            _owner = owner;
            _fileLock = fileLock;
        }

        public void Dispose()
        {
            _fileLock.Dispose();
            _owner.ExitActing();
        }
    }
}
