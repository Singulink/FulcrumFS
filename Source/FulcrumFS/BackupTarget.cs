using FulcrumFS.Backup;

namespace FulcrumFS;

/// <summary>
/// Represents a place that holds the backup chains of repositories, such as a directory on another volume or a storage service. One target can hold the
/// chains of many repositories.
/// </summary>
/// <remarks>
/// <para>
/// The targets are those that the FulcrumFS packages come with. What a repository asks of a target is internal to them, so a target cannot be implemented
/// outside FulcrumFS.</para>
/// <para>
/// A backup policy names its targets by ID, and the instance of the repository is given a provider that answers with the target for an ID.</para>
/// <para>
/// <b>All FulcrumFS packages of an application must have the same version.</b> A target of a package that has another version than <c>Singulink.FulcrumFS</c>
/// cannot be created: its constructor throws an <see cref="InvalidOperationException"/> that names both. Where the versions differ so much that the type of the
/// target does not even load, the runtime throws a <see cref="TypeLoadException"/> before that, which has the same reason and the same remedy.</para>
/// </remarks>
public abstract class BackupTarget
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupTarget"/> class. Only the FulcrumFS packages can call this.
    /// </summary>
    /// <exception cref="InvalidOperationException">The package of the target has another version than this one.</exception>
    private protected BackupTarget()
    {
        BackupPackageVersion.ThrowIfDifferent(GetType().Assembly);
    }

    /// <summary>
    /// Gets a value indicating whether the target trims its chains by itself, so that a run writes the values of the policy to them and trims nothing (the
    /// plan's 10.5). It is the same for as long as the target is there. Such a target refuses what only a trim does: the deletion of a main file or a manifest,
    /// and the removal of a chain.
    /// </summary>
    internal abstract bool TrimsItself { get; }

    /// <summary>
    /// Lists the chains that have a <c>chain.info</c>, in no particular order. A chain that was only half created is not listed, and one whose removal was
    /// interrupted before its <c>chain.info</c> was gone still is. A target that is itself missing has no empty listing: the call fails with
    /// <see cref="BackupTargetErrorKind.Unreachable"/>. A chain that could not be looked at is never left out: it is listed, and whoever reads it is told
    /// why, or the listing fails.
    /// </summary>
    /// <param name="repositoryId">The ID of the repository whose chains to list, or <see langword="null"/> for those of every repository.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <exception cref="BackupTargetException">The listing failed.</exception>
    internal abstract IAsyncEnumerable<BackupChainAddress> ListChainsAsync(Guid? repositoryId, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a chain for reading, without its lease. What is read may be an apply in progress. That the chain is there is not checked: one that is not looks
    /// like a chain that holds nothing. A target that is itself missing does not: the call, or every reading through the reader, fails with
    /// <see cref="BackupTargetErrorKind.Unreachable"/>.
    /// </summary>
    /// <exception cref="BackupTargetException">The target could not be reached or refused the access.</exception>
    internal abstract ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the lease of a chain and opens it for writing. Whoever is refused is not queued. Taking the lease changes nothing that the chain says.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>With <see cref="BackupChainOpenMode.Existing"/> a chain with no <c>chain.info</c> is <see cref="BackupTargetErrorKind.NotFound"/> whether or not
    /// somebody holds it.</b> Whoever opens an existing chain has seen its <c>chain.info</c> before or has a cursor for it, so the chain was removed or lost, and
    /// no wait brings it back. <see cref="BackupTargetErrorKind.LeaseHeld"/> would have the caller try again, and put off that the backups stop.</para>
    /// <para>
    /// <b>By the time the writer is had, everything that it can see is durable,</b> whichever writer has put or deleted it, and however that one ended: before
    /// its flush, in the middle of it, or with a flush that failed. Where an earlier writer can have left something that is visible and not durable, as with the
    /// renames of a file system, the call makes it durable before it returns, and fails if it cannot. The caller has nothing to do for that, and goes by what it
    /// finds: a file that is there need not be put again. It is not enough that what is seen becomes durable before whatever the writer makes durable in the chain
    /// later, since a caller that finds its work done writes nothing more to the chain, and goes on to destroy the other copy of a file.</para>
    /// <para>
    /// <b>By then, nothing that an earlier writer has sent takes effect any more, as far as the target can see to that.</b> A target that cannot tell whether
    /// such a request is over does not give the lease away before it must be, by all that is known of it (see <see cref="BackupChainWriter"/> for what remains,
    /// and for who has to reckon with it).</para>
    /// </remarks>
    /// <param name="chain">The chain.</param>
    /// <param name="mode">What to do if the target has no such chain, which is one with no <c>chain.info</c>.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <exception cref="BackupTargetException">The lease is held by another writer (<see cref="BackupTargetErrorKind.LeaseHeld"/>), the chain is not there and
    /// the mode is <see cref="BackupChainOpenMode.Existing"/> (<see cref="BackupTargetErrorKind.NotFound"/>), the target itself is missing
    /// (<see cref="BackupTargetErrorKind.Unreachable"/>) or lacks something that backups require (<see cref="BackupTargetErrorKind.Unsupported"/>), or the call
    /// failed in another way.</exception>
    internal abstract ValueTask<BackupChainWriter> OpenWriterAsync(BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken);
}
