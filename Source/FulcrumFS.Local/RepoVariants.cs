namespace FulcrumFS;

/// <summary>
/// A point in a variant operation at which a test may observe progress, hold the operation up, or throw from <see cref="RepoVariants.StepHook"/> to
/// leave what a crash at that point leaves. The hook is never set in production use.
/// </summary>
internal enum RepoVariantStep
{
    /// <summary>
    /// An add or a replacement holds its variant locks, has run its pipelines and flushed the data files they made in their working directories, and
    /// has not made sure of the lock again or taken the file's lock yet.
    /// </summary>
    AddPipelinesCompleted,

    /// <summary>
    /// An add or a replacement holds the file's lock, has read its slots again and given its files their generations, and has written no touch yet.
    /// </summary>
    AddFileLocked,

    /// <summary>
    /// An add or a replacement has written its touches and has changed nothing in the group yet.
    /// </summary>
    AddTouched,

    /// <summary>
    /// An add or a replacement has moved one of its files into the group, which commits that file's variant, and has not moved the next one or
    /// flushed the group's directory yet. Reached once for each file it moves in, in the order of the moves.
    /// </summary>
    AddEntryMovedIn,

    /// <summary>
    /// An add or a replacement has moved its files into the group and flushed the group's directory, which is its commit point, and has not tidied
    /// the group yet.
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
/// The variant operations of a format version 3 repository: the add of a variant in its three forms, the replacement of a variant, the retirement of
/// variants, and the read of a variant (the plan's section 6, 7.5 and 8.3).
/// </summary>
/// <remarks>
/// <para>
/// <b>What they are.</b> Format version 2's variant operations, changed as the plan's 7.5 and 8.3 say, and the replacement, which format version 2 did
/// not have:</para>
/// <list type="bullet">
/// <item><b>Variants have generations</b> (see <see cref="RepoGroupListing"/>). An add moves each file in at one more than the highest generation of
/// its variant in the group, delete markers included, or at 0 if nothing of the variant is there; a retirement writes its delete marker at the
/// highest generation present. So a retired ID can be added again at once, whatever its retirement left, and nothing in use is renamed or removed to
/// commit either.</item>
/// <item><b>A replacement is an add of its whole tree</b> (decision 174): each variant of the tree is moved in at its next generation, whether it
/// exists, was retired or never existed, and each move commits its variant. It waits for its variant locks as a get-or-add does, and its source may
/// not be a variant of its tree (see <see cref="ReplaceAsync"/>).</item>
/// <item><b>They write touches</b> (<c>touched/{file-id} {variant-id}</c>, see <see cref="TouchMarker"/>), one for each variant they create, replace
/// or retire, before they change anything in the group, in place of format version 2's hints in its cleanup directory. A touch is one create, and is
/// not flushed: the file system's ordering keeps it ahead of the change.</item>
/// <item><b>They take the file's lock</b> (<see cref="RepoOwner.FileLocks"/>) for the short step from the touch to the change, after their variant
/// locks (<see cref="RepoOwner.VariantLocks"/>), which they hold for the whole operation. The pipeline of an add runs under no file lock. Under the
/// file's lock the operation reads its slots again: an add whose variant has come to exist, or an add or a replacement whose alias would name a data
/// file that has gone, starts again from its source, which then gives the answer the start would have given.</item>
/// <item><b>Nothing is promoted or rebased</b> (decision 30): a retired data file stays for as long as an alias names it.</item>
/// <item><b>They remove their own leftovers</b> straight after their commit point (decision 66), by the tidy of the group
/// (<see cref="RepoGroupTidy"/>), and have no delete mode. What the tidy cannot remove waits for the run that the touch brings.</item>
/// </list>
/// <para>
/// <b>Ownership.</b> Each operation makes sure of the lock (<see cref="RepoOwner.EnsureLockAsync"/>) before it reads the group for anything, a get-or-add whose
/// variants all exist included, which opens an instance that is not open yet as a fetch does (the plan's 5.5); and an add or a replacement again after its
/// pipelines, as an add of a transaction does. Only a call that is refused for its arguments, and a retirement that lists no variant, make no take. Before it
/// takes the file's lock it confirms ownership, unless the last confirmation is less than a second old, as a run does before each group: no check is made while
/// a file's lock is held, so the file's lock is used only if it is had at once, and one that had to be waited for is given back and ownership confirmed again.
/// A check that fails fails the operation, with nothing changed in the group.</para>
/// <para>
/// <b>What a variant operation does with a file whose group is not readable</b>: a group with the whole-file delete marker, a group in the retained directory
/// and a file that does not exist are alike. An add or a replacement throws <see cref="RepoFileNotFoundException"/>, and a retirement retires nothing. A file
/// that an unfinished transaction is adding is a file like any other while its group is there: the operation goes on, and a rollback of the transaction removes
/// the group with the variant in it; the run then removes the touch (the plan's 7.5 step 1 keeps a touch only while that add is unfinished).</para>
/// <para>
/// <b>The ID of a new variant</b> has at most <see cref="MaxVariantIdLength"/> characters (decision 81): an add or a replacement refuses a longer one, for the
/// variant it stores and for each variant that its pipeline declares, with an <see cref="ArgumentException"/> before anything is done. A variant that is there
/// already is not held to it: one that format version 2 added with a longer ID is read, fetched, retired and tidied by its ID, and can be the source of an add
/// or a replacement. Only an ID longer than a touch can carry (<see cref="TouchMarker.MaxVariantIdLength"/>) is refused by a retirement, which format version 2
/// could not retire either: its hint in the cleanup directory, <c>{fileId} {variantId}.del</c>, has room for 214 characters of it.</para>
/// <para>
/// <b>Damage that an operation finds in the group is its own corruption event</b> (the plan's 15.1 rule 4): a malformed or dangling alias, or two entries of
/// one generation of a variant (see <see cref="RepoGroupDamage"/>), in a slot that the operation reads to decide what it does, each once however often it reads
/// the slot. An add over a malformed or dangling alias makes the variant at its next generation, and the tidy after it removes the alias; two entries make it
/// fail with a <see cref="RepoCorruptedException"/>, but for a replacement, which supersedes them as it supersedes any entry; a source that is damaged is one
/// that is not found, or one that fails the call for two entries; and a retirement retires a damaged slot as any other. Once its own work is done, its locks
/// are given up and what the owner has queued has been raised, the operation raises its damage (see <see cref="RepoEvents.RaiseOwnCorruption"/>): what a
/// handler throws comes out of the operation if it succeeded, and is listed in the next run's result if it failed.</para>
/// <para>
/// <b>What the public class leaves to these.</b> The repository has one of these for its owner, and <see cref="FileRepo"/> hands its public variant
/// methods to it unchanged. So each operation does here what every operation of the public class does: it checks for a disposed instance first, in
/// the asynchronous part of its work, makes the implicit open (above), and raises what the owner has queued and then its own corruption at its end,
/// whatever it came to (see <see cref="FileRepo.EndOperation"/>). Thread-safe.</para>
/// </remarks>
internal sealed partial class RepoVariants
{
    /// <summary>
    /// The most characters that the ID of a new variant can have (decision 81), which every touch can carry (see
    /// <see cref="TouchMarker.MaxVariantIdLength"/>). It is checked where a variant is defined, by an add, and nowhere else.
    /// </summary>
    public const int MaxVariantIdLength = 100;

    /// <summary>
    /// How old the last confirmation of ownership may be for an operation to act on its group on it, as a run's steps have it.
    /// </summary>
    internal static readonly TimeSpan OwnershipRecheckInterval = TimeSpan.FromSeconds(1);

    private readonly RepoOwner _owner;
    private readonly RepoGroupReader _reader;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoVariants"/> class over an owner.
    /// </summary>
    public RepoVariants(RepoOwner owner)
    {
        _owner = owner;
        _reader = new RepoGroupReader(owner.Layout);
    }

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="RepoVariantStep"/> with the <see cref="FileId.Guid"/> of the file.
    /// <see langword="null"/> in all production use.
    /// </summary>
    internal Action<RepoVariantStep, Guid>? StepHook { get; set; }

    /// <summary>
    /// Reads a variant of a file by the rule of the plan's 8.3, through the reader of the groups (see
    /// <see cref="RepoGroupReader.ReadVariant"/>). Takes no lock and raises nothing: the damage it finds is in what it returns.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="variantId">The variant ID, which is normalized.</param>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public RepoFileRead ReadVariant(FileId fileId, string variantId) => _reader.ReadVariant(fileId, variantId);

    /// <summary>
    /// Returns the data file that a variant of a file resolves to, or <see langword="null"/> if the variant does not exist or its slot holds a
    /// malformed or a dangling alias (see <see cref="ReadVariant"/>). Raises nothing.
    /// </summary>
    /// <remarks>
    /// For the tests. The public fetch of a variant (<see cref="FileRepo.GetVariantAsync"/>) reads through <see cref="RepoFileFetch"/>, and adds what
    /// this leaves out: the implicit open, the events, queued and its own, and the exceptions of a variant that is not found.
    /// </remarks>
    /// <exception cref="RepoCorruptedException">The slot of the variant holds two entries.</exception>
    public RepoFileInfo? TryGetVariant(FileId fileId, string variantId)
    {
        var read = ReadVariant(fileId, variantId);

        if (read.Damage is { Kind: RepoGroupDamageKind.DuplicateEntry } damage)
            throw damage.CreateException();

        return read.IsFound ? new RepoFileInfo(fileId, read.VariantId, read.Path) : null;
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
                throw new ObjectDisposedException(RepoOwner.DisposedObjectName);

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
