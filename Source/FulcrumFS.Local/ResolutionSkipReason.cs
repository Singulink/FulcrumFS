namespace FulcrumFS;

/// <summary>
/// Specifies why a housekeeping run resolved no indeterminate file (see <see cref="FileRepoRunResult.ResolutionSkipped"/>).
/// </summary>
/// <remarks>
/// A run resolves the files of a lost transaction, one whose outcome the repository does not know, once the transaction has been lost for the longest
/// database commit time, by asking the resolver of indeterminate files about them (see <see cref="IIndeterminateFileResolver"/>).
/// </remarks>
public enum ResolutionSkipReason
{
    /// <summary>
    /// The run resolved the files of at least one lost transaction.
    /// </summary>
    None,

    /// <summary>
    /// The run did not get to resolving: it did not start, it stopped before that step or inside it, or the repository has a backup policy, under
    /// which a run of this instance does not resolve.
    /// </summary>
    NotReached,

    /// <summary>
    /// Every lost transaction that had been lost long enough waits: one of its files is still being added by a transaction that is open, another
    /// lost transaction that lists one of its files has not been lost long enough, or the run could not finish its resolution and left it for
    /// the next run.
    /// </summary>
    Waiting,

    /// <summary>
    /// No lost transaction had been lost long enough to be resolved, or there was none.
    /// </summary>
    NothingDue,

    /// <summary>
    /// The instance has no resolver of indeterminate files.
    /// </summary>
    NoResolver,

    /// <summary>
    /// The file of the repository's journal that records a lost transaction could not be read, or holds damage while the transaction has not been
    /// lost long enough, so the run resolved nothing: a transaction whose files are not all known could be the one that shows that a file is still
    /// in use.
    /// </summary>
    LostFileUnreadable,

    /// <summary>
    /// The resolver failed, and the run resolved nothing: it threw, left an answer unspecified, gave a value that is not an answer, or gave a block
    /// size below one. A run asks the resolver nothing more after its first failure. <see cref="FileRepoRunResult.ResolverFailure"/> holds the
    /// failure.
    /// </summary>
    ResolverFailed,
}
