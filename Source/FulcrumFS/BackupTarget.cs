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
/// </remarks>
public abstract class BackupTarget
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupTarget"/> class. Only the FulcrumFS packages can call this.
    /// </summary>
    private protected BackupTarget()
    {
    }

    /// <summary>
    /// Gets a value indicating whether the target trims its chains by itself, so that a run writes the values of the policy to them and trims nothing (the
    /// plan's 10.5).
    /// </summary>
    internal abstract bool TrimsItself { get; }

    /// <summary>
    /// Lists the chains that have a <c>chain.info</c>, in no particular order. A chain that was only half created is not listed, and one whose removal was
    /// interrupted before its <c>chain.info</c> was gone still is.
    /// </summary>
    /// <param name="repositoryId">The ID of the repository whose chains to list, or <see langword="null"/> for those of every repository.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <exception cref="BackupTargetException">The listing failed.</exception>
    internal abstract IAsyncEnumerable<BackupChainAddress> ListChainsAsync(Guid? repositoryId, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a chain for reading, without its lease. What is read may be an apply in progress. That the chain is there is not checked: one that is not looks
    /// like a chain that holds nothing.
    /// </summary>
    /// <exception cref="BackupTargetException">The target could not be reached or refused the access.</exception>
    internal abstract ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the lease of a chain and opens it for writing. Whoever is refused is not queued. Taking the lease changes nothing that the chain says.
    /// </summary>
    /// <param name="chain">The chain.</param>
    /// <param name="mode">What to do if the target has no such chain, which is one with no <c>chain.info</c>.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <exception cref="BackupTargetException">The lease is held by another writer (<see cref="BackupTargetErrorKind.LeaseHeld"/>), the chain is not there and
    /// the mode is <see cref="BackupChainOpenMode.Existing"/> (<see cref="BackupTargetErrorKind.NotFound"/>), or the call failed in another way.</exception>
    internal abstract ValueTask<BackupChainWriter> OpenWriterAsync(BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken);
}
