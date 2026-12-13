namespace FulcrumFS;

// SEAM (the version 3 FileRepo class): the summary names the repository's IndeterminateFilesUnresolved event in prose. It refers to the event by cref once that
// exists.

/// <summary>
/// Describes the warning that lost transactions accumulate in a repository, whose files are indeterminate until they are resolved, which the
/// repository's <c>IndeterminateFilesUnresolved</c> event reports.
/// </summary>
/// <remarks>
/// <para>
/// A lost transaction is one whose outcome the repository does not know: its files stay in the repository, and whether they belong there is not
/// known until the resolver of indeterminate files has decided about them (see <see cref="IIndeterminateFileResolver"/>). The repository's journal
/// holds a lost file for each.</para>
/// <para>
/// The instance counts the lost files when it starts a session, and in a housekeeping run that lists them. The warning is given when a count is 100 or
/// more and the instance had made no count before, or its count before was under 100; not again while the counts stay at 100 or more. It is given
/// whether or not the instance has a resolver, since a resolver that fails or keeps waiting is the commoner cause.</para>
/// </remarks>
public sealed class RepoUnresolvedFilesInfo
{
    internal RepoUnresolvedFilesInfo(long lostFileCount, TimeSpan oldestLostFileAge, bool hasResolver, Exception? lastResolverFailure)
    {
        LostFileCount = lostFileCount;
        OldestLostFileAge = oldestLostFileAge;
        HasResolver = hasResolver;
        LastResolverFailure = lastResolverFailure;
    }

    /// <summary>
    /// Gets the number of lost files that the count found. It is not a count of indeterminate files: a lost file can list files that have gone
    /// since. A transaction that has just become lost is counted once a housekeeping run has written its lost file.
    /// </summary>
    public long LostFileCount { get; }

    /// <summary>
    /// Gets how long the oldest lost transaction had been lost when the lost files were counted, by the time in the name of its lost file and the
    /// system clock; zero if that time is ahead of the clock.
    /// </summary>
    public TimeSpan OldestLostFileAge { get; }

    /// <summary>
    /// Gets a value indicating whether the instance has a resolver of indeterminate files. Without one, indeterminate files are never resolved.
    /// </summary>
    public bool HasResolver { get; }

    /// <summary>
    /// Gets the failure of the resolver in the last housekeeping run that asked it before the count, or <see langword="null"/> if that run found it
    /// answering or no run has asked it: what it threw, or an <see cref="InvalidOperationException"/> for an answer that it left unspecified or that
    /// is not an answer, or for a block size below one.
    /// </summary>
    public Exception? LastResolverFailure { get; }
}
