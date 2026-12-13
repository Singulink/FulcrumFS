namespace FulcrumFS;

/// <content>
/// Opening the repository up front.
/// </content>
public sealed partial class FileRepo
{
    /// <summary>
    /// Opens the repository, creating it if the base directory holds none, and restoring the directories that an existing one is missing.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the wait of this call. It does not stop an attempt to take the repository's
    /// lock that is under way, which goes on for the next operation.</param>
    /// <remarks>
    /// <para>
    /// Operations open the repository themselves, so this is needed only to create a repository, or to find out at startup whether it can be opened. The
    /// base directory is created if it does not exist.</para>
    /// <para>
    /// It waits as an operation does, for the lock that another instance holds and for a volume that is away, for up to
    /// <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>, trying again once in a while. When that time runs out it throws what its last attempt
    /// failed with, so a base directory that is wrong takes that long to report, and it throws a <see cref="TimeoutException"/> only when no attempt
    /// finished. A failure that trying again does not mend is thrown at once.</para>
    /// <para>
    /// A repository of format version 1 or 2 is upgraded in place, which cannot be undone (see <see cref="FileRepoOptions.MinimumFormatVersion"/>). The
    /// open waits for the upgrade, however long it takes, and <see cref="RepositoryUpgraded"/> reports it at the end of the open, or, if the open is
    /// cancelled while the upgrade goes on, at the end of the next operation that finishes.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The base directory contains content that does not belong to a repository; or the call is made from
    /// inside a callback of a housekeeping run and the instance's session has ended.</exception>
    /// <exception cref="IOException">Another instance held the repository's lock, or another I/O error occurred, at the last attempt.</exception>
    /// <exception cref="TimeoutException">No attempt to take the repository's lock finished in time.</exception>
    /// <exception cref="NotSupportedException">The repository has a format that this library cannot own.</exception>
    /// <exception cref="InvalidDataException">The repository's info file is malformed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) => OpenRepositoryAsync(create: true, cancellationToken);

    /// <summary>
    /// Opens the repository, which must exist.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the wait of this call. It does not stop an attempt to take the repository's
    /// lock that is under way, which goes on for the next operation.</param>
    /// <remarks>
    /// <para>
    /// Operations open the repository themselves, so this is needed only to find out at startup whether the repository can be opened.</para>
    /// <para>
    /// It waits as <see cref="EnsureCreatedAsync(CancellationToken)"/> does, and throws what the last attempt failed with when the time runs out, which is
    /// a <see cref="DirectoryNotFoundException"/> for a base directory that does not hold a repository.</para>
    /// <para>
    /// A repository of format version 1 or 2 is upgraded in place, which cannot be undone (see <see cref="FileRepoOptions.MinimumFormatVersion"/>). The
    /// open waits for the upgrade, however long it takes, and <see cref="RepositoryUpgraded"/> reports it at the end of the open, or, if the open is
    /// cancelled while the upgrade goes on, at the end of the next operation that finishes.</para>
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The base directory does not hold a repository, or the repository is missing a directory, at the last
    /// attempt.</exception>
    /// <exception cref="InvalidOperationException">The call is made from inside a callback of a housekeeping run and the instance's session has ended.
    /// </exception>
    /// <exception cref="IOException">Another instance held the repository's lock, or another I/O error occurred, at the last attempt.</exception>
    /// <exception cref="TimeoutException">No attempt to take the repository's lock finished in time.</exception>
    /// <exception cref="NotSupportedException">The repository has a format that this library cannot own.</exception>
    /// <exception cref="InvalidDataException">The repository's info file is malformed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public Task EnsureInitializedAsync(CancellationToken cancellationToken = default) => OpenRepositoryAsync(create: false, cancellationToken);

    // An open is an operation of the application (the plan's 15.1): what its take found is raised at its end, whatever it came to.
    private async Task OpenRepositoryAsync(bool create, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        try
        {
            await _owner.OpenAsync(create, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndOperation();
        }
    }
}
