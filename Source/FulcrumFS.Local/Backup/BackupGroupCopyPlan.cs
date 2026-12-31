#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS.Backup;

/// <summary>
/// What was decided for the copy of a group as a whole (see <see cref="BackupGroupCopyPlan"/>).
/// </summary>
internal enum BackupGroupCopyOutcome
{
    /// <summary>
    /// The group is in neither the files directory nor the retained directory. Nothing is copied and nothing of the chain's copy is removed.
    /// </summary>
    NotFound,

    /// <summary>
    /// The group has no main file. Nothing is copied and nothing of the chain's copy is removed.
    /// </summary>
    NoMainFile,

    /// <summary>
    /// The chain holds what it is to hold of the group. There is nothing to do.
    /// </summary>
    UpToDate,

    /// <summary>
    /// The operations make the chain's copy what it is to be.
    /// </summary>
    Copy,
}

/// <summary>
/// The copy of one group to a chain, as a plan of operations (the plan's 10.3): what is put and what is deleted, in which order, what it does to the bytes of
/// the chain, and what damage the group holds.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is data.</b> <see cref="Create"/> decides from two listings and does no I/O. The same listings give the same plan, and a plan that was carried out in
/// part is not gone on with by itself: the caller lists the source and the chain again and decides again, which gives what is left to do.</para>
/// <para>
/// <b>What the chain is to hold</b> is what is live in the source group or backs something live, by the rules of <see cref="RepoGroupLiveness"/>. It makes no
/// difference what line of a change set names the group, nor whether the group is in the files directory, stuck there or in the retained directory:</para>
/// <list type="table">
/// <listheader><term>The slot in the source</term><description>What the chain holds of it</description></listheader>
/// <item><term>The main file</term><description>It.</description></item>
/// <item><term>Two main files</term><description>Both, and all of them if there are more. Reported.</description></item>
/// <item><term>No main file</term><description>The group is not copied (<see cref="BackupGroupCopyOutcome.NoMainFile"/>).</description></item>
/// <item><term>A data file</term><description>It.</description></item>
/// <item><term>An alias whose data file is there</term><description>The alias, and that data file.</description></item>
/// <item><term>Retired, or nothing of the variant</term><description>Nothing. A data file of it that an alias names is held for that alias, under a delete
/// marker.</description></item>
/// <item><term>An alias whose data file is missing, one whose name does not parse, or two entries of the highest generation</term><description>What the
/// chain holds of the variant already, with the data files that its aliases name. Nothing of the slot is put. Reported.</description></item>
/// </list>
/// <para>
/// <b>A data file is put</b> if the chain does not have it, if its length there is another, or if a <c>V</c> line names its variant: a name can come back with
/// other content. <b>Aliases and delete markers are put empty</b> and only if the chain does not have them, since the name says all.</para>
/// <para>
/// <b>Delete markers.</b> The chain gets a marker of the source while it hides a data file that the chain holds. A variant that the source does not have must
/// not be there to a reader of the chain either, at the end or if the copy stops at any point, unless the chain shows it from before and has not lost it yet.
/// So where that takes a marker that the source does not have, one is made, at the highest generation it has to hide: above a data file that is held only
/// because an alias of a damaged variant rests on it, and for the length of the copy where two generations of a variant are removed, of which the lower would
/// come up when the higher goes first.</para>
/// <para>
/// <b>What stays for a damaged variant gives way to what is live.</b> An alias that the chain holds stays only if the data file it names is there, is not
/// replaced by this copy, and does not get in the way of what the source has in the slot of that file.</para>
/// <para>
/// <b>Everything else in the chain's copy is deleted,</b> but for the checksum markers, which are the target's own and go with their data files
/// (<see cref="BackupChecksumMarker"/>). They are left out of every figure here.</para>
/// </remarks>
internal sealed class BackupGroupCopyPlan
{
    internal BackupGroupCopyPlan(
        Guid fileGuid,
        RepoGroupPlace place,
        BackupGroupCopyOutcome outcome,
        bool isHeldByChain,
        IReadOnlyList<BackupGroupOperation> operations,
        long bytesAdded,
        long bytesRemoved,
        long chainBytes,
        IReadOnlyList<RepoGroupDamage> damage)
    {
        FileGuid = fileGuid;
        Place = place;
        Outcome = outcome;
        IsHeldByChain = isHeldByChain;
        Operations = operations;
        BytesAdded = bytesAdded;
        BytesRemoved = bytesRemoved;
        ChainBytes = chainBytes;
        Damage = damage;
    }

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file.
    /// </summary>
    public Guid FileGuid { get; }

    /// <summary>
    /// Gets where the source group was when it was listed.
    /// </summary>
    public RepoGroupPlace Place { get; }

    /// <summary>
    /// Gets what was decided for the group as a whole.
    /// </summary>
    public BackupGroupCopyOutcome Outcome { get; }

    /// <summary>
    /// Gets a value indicating whether the chain held the group when it was listed: whether it had a main file of the source at the source's length. Where
    /// the source has no main file or is gone, whether it had any main file.
    /// </summary>
    public bool IsHeldByChain { get; }

    /// <summary>
    /// Gets a value indicating whether the source had no file of the group when it was listed, but perhaps the whole-file delete marker: the group is gone, or it
    /// is an empty directory.
    /// </summary>
    public bool IsSourceEmpty { get; init; }

    /// <summary>
    /// Gets the operations in the order in which they are made, which is that of their stages. None unless <see cref="Outcome"/> is
    /// <see cref="BackupGroupCopyOutcome.Copy"/>.
    /// </summary>
    public IReadOnlyList<BackupGroupOperation> Operations { get; }

    /// <summary>
    /// Gets the bytes that the operations put into the chain, those that take the place of a data file of the same name included.
    /// </summary>
    public long BytesAdded { get; }

    /// <summary>
    /// Gets the bytes that the operations remove from the chain, those of data files that are replaced included.
    /// </summary>
    public long BytesRemoved { get; }

    /// <summary>
    /// Gets the size of the group in the chain once the operations are carried out.
    /// </summary>
    public long ChainBytes { get; }

    /// <summary>
    /// Gets the damage that the source group holds, to be reported: that of the main file first, and the rest in the order of the names.
    /// </summary>
    public IReadOnlyList<RepoGroupDamage> Damage { get; }

    /// <summary>
    /// Decides the copy of a group.
    /// </summary>
    /// <param name="source">The listing of the group in the repository, taken under the file's lock (see <see cref="BackupGroupListing.ReadSourceAsync"/>).
    /// What it shows is final, damage included.</param>
    /// <param name="chain">The files that the chain holds of the group: complete and durable ones only, as a target lists them.</param>
    /// <param name="changedVariantIds">The normalized IDs of the variants that the <c>V</c> lines of the change set name for the file, or
    /// <see langword="null"/> for none.</param>
    /// <exception cref="ArgumentException">The listings are of different files.</exception>
    public static BackupGroupCopyPlan Create(BackupGroupListing source, BackupGroupListing chain, IReadOnlyCollection<string>? changedVariantIds = null)
    {
        return new BackupGroupCopyPlanner(source, chain, changedVariantIds).Create();
    }

    /// <summary>
    /// Opens the source file of an operation that is <see cref="BackupGroupOperation.IsFromSource"/>, or returns <see langword="null"/> if the group has changed
    /// since it was listed: the file is gone, by a tidy or because its group was moved, or another file of another length has its name. The caller then lists
    /// the group and the chain again and decides again, and makes nothing more of this plan. The file's lock is not needed.
    /// </summary>
    /// <remarks>
    /// A file of the same length that took the name of another is not told apart. The operation that made it left a touch, so a later run names the variant and
    /// the file is put again.
    /// </remarks>
    /// <exception cref="IOException">The file is there and could not be opened.</exception>
    public FileStream? TryOpenSource(RepoLayout layout, BackupGroupOperation operation)
    {
        if (!operation.IsFromSource)
            throw new ArgumentException("The operation does not read the source.", nameof(operation));

        var group = Place is RepoGroupPlace.Retained ? layout.GetRetainedGroupDirectory(FileGuid) : layout.GetGroupDirectory(FileGuid);
        FileStream stream;

        try
        {
            stream = group.CombineFile(operation.Name, PathOptions.None)
                .OpenAsyncStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, options: FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        if (stream.Length == operation.Length)
            return stream;

        stream.Dispose();
        return null;
    }
}
