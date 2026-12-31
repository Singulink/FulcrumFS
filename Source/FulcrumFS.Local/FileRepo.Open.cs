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
    /// <para>
    /// A read-only instance creates nothing: the call fails with an <see cref="InvalidOperationException"/> (see <see cref="OpenReadOnly"/>).</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The base directory contains content that does not belong to a repository; or the call is made from
    /// inside a callback of a housekeeping run and the instance's session has ended; or the instance is read-only.</exception>
    /// <exception cref="IOException">Another instance held the repository's lock, or another I/O error occurred, at the last attempt.</exception>
    /// <exception cref="TimeoutException">No attempt to take the repository's lock finished in time.</exception>
    /// <exception cref="NotSupportedException">The repository has a format that this library cannot own, or the directory is a backup chain of a
    /// repository.</exception>
    /// <exception cref="InvalidDataException">The repository's info file is malformed, or the repository has a backup policy whose file is missing or
    /// malformed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return Task.FromException(refusal);

        return OpenRepositoryAsync(create: true, cancellationToken);
    }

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
    /// <para>
    /// <b>A read-only instance</b> (see <see cref="OpenReadOnly"/>) reads the repository's info file and looks for its files directory, without waiting for
    /// the repository's lock, and upgrades nothing. An info file that is missing or denied beside a lock file is looked for again for a moment, since the
    /// instance that owns the repository may be replacing it. A read-only instance refuses a repository of format version 1, and accepts one of format
    /// version 2 and one whose upgrade is under way. Its operations read the info file only until one open has succeeded; each call of this method reads it
    /// again, and what it finds takes the place of what the instance knew. That is how an instance that opened a repository of format version 2 comes to know
    /// the <see cref="RepositoryId"/> that the upgrade gave it.</para>
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The base directory does not hold a repository, or the repository is missing a directory, at the last
    /// attempt.</exception>
    /// <exception cref="InvalidOperationException">The call is made from inside a callback of a housekeeping run and the instance's session has ended.
    /// </exception>
    /// <exception cref="IOException">Another instance held the repository's lock, or another I/O error occurred, at the last attempt.</exception>
    /// <exception cref="TimeoutException">No attempt to take the repository's lock finished in time.</exception>
    /// <exception cref="NotSupportedException">The repository has a format that this library cannot own, or that a read-only instance does not read,
    /// such as format version 1, or the directory is a backup chain of a repository.</exception>
    /// <exception cref="InvalidDataException">The repository's info file is malformed, or the repository has a backup policy whose file is missing or
    /// malformed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public Task EnsureInitializedAsync(CancellationToken cancellationToken = default) => OpenRepositoryAsync(create: false, cancellationToken);

    // An open is an operation of the application (the plan's 15.1): what its take found is raised at its end, whatever it came to.
    private async Task OpenRepositoryAsync(bool create, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        if (_readOnly is not null)
        {
            // An open that the application asks for reads the repository again, where an operation's own open reads it once.
            await _readOnly.ReopenAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await Owner.OpenAsync(create, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndOperation();
        }
    }
}
