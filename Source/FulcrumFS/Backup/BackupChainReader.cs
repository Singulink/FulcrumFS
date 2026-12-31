namespace FulcrumFS.Backup;

/// <summary>
/// Reads a chain on a target (the plan's 10.1). A <see cref="BackupChainWriter"/> is one as well.
/// </summary>
/// <remarks>
/// <para>
/// <b>What can be seen is complete and durable.</b> A key becomes visible only when its content is, so what a reading shows can be relied on, by an attempt
/// after a power loss too. When it becomes visible is said at <see cref="BackupChainWriter"/>.</para>
/// <para>
/// <b>What belongs to a target's own machinery is never shown:</b> what holds the lease, what is being written, the file that marks a chain, the checksum
/// markers. A text that is not the key of an object of a chain (see <see cref="BackupChainLayout.IsKey"/>) is that of a key that is missing.</para>
/// <para>
/// <b>Every failure of the target is a <see cref="BackupTargetException"/>,</b> that of a reading of a stream included, so that a caller can tell it from one
/// of where it copies to. After a dispose every call throws an <see cref="ObjectDisposedException"/>. Several calls can run at once.</para>
/// </remarks>
internal abstract class BackupChainReader : IAsyncDisposable
{
    /// <summary>
    /// Gets what is there under a key, or <see langword="null"/> if nothing is. It is cheap: nothing of the content of a file in a group is read.
    /// </summary>
    /// <exception cref="BackupTargetException">The call failed.</exception>
    public abstract ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Lists every object whose key begins with a prefix, in the order of the UTF-8 bytes of the keys (see <see cref="BackupKeyOrder"/>).
    /// </summary>
    /// <param name="prefix">Any text, such as the key of a directory with a <c>/</c> after it. An empty one lists the whole chain.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <remarks>
    /// A key that was flushed before the listing began and that nobody has deleted since is in it, once. One whose deletion was flushed before it began is not.
    /// One that changes while it runs may be in it or not. The pages of a target are not seen, and one that fails is asked for again.
    /// </remarks>
    /// <exception cref="BackupTargetException">The listing failed, at its start or after some of its objects.</exception>
    public abstract IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the content of an object for reading from an offset, so that a download that broke off can go on.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="offset">Where to begin. At the length of the object there is nothing to read.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <remarks>
    /// If the object is replaced or deleted while the stream is open, the stream either goes on with the content it was opened on or fails. It never gives
    /// content of two objects. Whoever goes on at an offset compares the length and the tag with those of before.
    /// </remarks>
    /// <exception cref="BackupTargetException">The key is missing (<see cref="BackupTargetErrorKind.NotFound"/>), the object is shorter than
    /// <paramref name="offset"/> (<see cref="BackupTargetErrorKind.Mismatch"/>), or the call failed in another way.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> is negative.</exception>
    public abstract ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken);

    /// <summary>
    /// Closes the reader. That of a writer gives its lease up as well. It does not throw, and a second call does nothing.
    /// </summary>
    public abstract ValueTask DisposeAsync();
}
