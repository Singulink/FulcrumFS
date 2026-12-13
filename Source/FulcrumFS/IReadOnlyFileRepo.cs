namespace FulcrumFS;

/// <summary>
/// Represents the read-only part of a file repository: fetching files and variants, opening their content, and enumerating the repository. Code that
/// only reads, such as a service that serves the repository's files, depends on this interface, and keeps working when a read-only instance or another
/// implementation, such as a repository served remotely, replaces the local directory one.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IFileRepo"/> inherits this interface and adds the members that write: transactions and the variant operations. Creating, configuring,
/// opening and housekeeping a repository are not part of either, since they depend on the implementation, and nothing on them exposes a local path: file
/// content is read through <see cref="IRepoFile.OpenReadAsync(FileAccessPattern, CancellationToken)"/>, <see cref="OpenAsync(FileId, FileAccessPattern, CancellationToken)"/>
/// and <see cref="OpenVariantAsync(FileId, string, FileAccessPattern, CancellationToken)"/>.</para>
/// <para>
/// Fetches do not read file sizes. Finding a file takes only its name, and a size would cost a separate metadata read for every fetched file and every
/// member of a group, which a remote implementation would pay for on every request whether or not anyone wants it. A size is obtained on demand instead,
/// through <see cref="IRepoFile.GetLengthAsync(CancellationToken)"/>, which costs nothing until it is called and is cached by the instance it is called on.
/// The streams that the open methods return are seekable, so <see cref="Stream.Length"/> on an opened stream is the size of the file too.</para>
/// <para>
/// <b>What every operation can throw,</b> beyond what each member lists. An <see cref="ObjectDisposedException"/> for a repository that has been
/// disposed, which an asynchronous operation reports through the task it returns and an enumeration at its first move. A
/// <see cref="TimeoutException"/> when the repository could not be reached in time, or the failure itself where trying again would not mend it, and an
/// <see cref="IOException"/> for an I/O error. An <see cref="OperationCanceledException"/> when its token is cancelled. A
/// <see cref="RepoCorruptedException"/> when the file group that it reads is damaged so that the call cannot answer. An
/// <see cref="ArgumentNullException"/> for an argument that is <see langword="null"/>, which the call itself throws, before it returns a task. And,
/// from a call that succeeded, what a handler of <see cref="CorruptionDetected"/> threw for damage that the call found. An implementation says what
/// else it refuses, as the local one does for a call made from inside a callback of its housekeeping.</para>
/// <para>
/// Implementations must be safe for concurrent use, so that one instance can serve a whole application.</para>
/// </remarks>
public interface IReadOnlyFileRepo
{
    /// <summary>
    /// Occurs when the repository finds corruption: damage in a file group, such as a variant alias whose source data file is missing, or damage in a
    /// file of the repository's own bookkeeping.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and a <see cref="RepoCorruptionInfo"/> that describes the damage. It is raised for each piece of damage that
    /// is found, in addition to whatever the operation that found it does about it, so that monitoring and repair tooling can observe it.</para>
    /// <para>
    /// <b>It is raised only after the work that found the damage is done.</b> Damage that a fetch, an open or a variant operation found itself is that
    /// call's own: it is raised at the end of the call, and an exception that a handler throws comes out of the call and undoes nothing. A call that
    /// fails throws its own exception instead, and its handlers' exceptions are not thrown. Damage that the repository's own work found, in the
    /// background or while it opened the repository, is raised by the next operation that finishes, and an exception that a handler throws for it never
    /// comes out of that operation. Each implementation says where the exceptions that are not thrown are reported.</para>
    /// <para>
    /// Every subscriber is called, one by one, whatever the others throw. Several exceptions come out as one <see cref="AggregateException"/>, and a single
    /// one as itself.</para>
    /// </remarks>
    event RepoEventHandler<IReadOnlyFileRepo, RepoCorruptionInfo>? CorruptionDetected;

    /// <summary>
    /// Gets an existing main file.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call while it waits for the repository to be opened, where the
    /// implementation opens it for the call.</param>
    /// <remarks>
    /// A deleted main file can still be fetched until it is removed, at a time that depends on the implementation and its settings.
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file does not exist.</exception>
    ValueTask<IRepoFile> GetAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets an existing file together with all of its variants.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call while it waits for the repository to be opened, where the
    /// implementation opens it for the call.</param>
    /// <remarks>
    /// A variant alias whose source data file is missing is not listed in <see cref="IRepoFileGroup.VariantFiles"/> but in
    /// <see cref="IRepoFileGroup.DanglingAliases"/>, and it is reported through <see cref="CorruptionDetected"/>.
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file does not exist.</exception>
    ValueTask<IRepoFileGroup> GetGroupAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets an existing variant of a file.
    /// </summary>
    /// <param name="fileId">The ID of the main file.</param>
    /// <param name="variantId">The ID of the variant. Variant IDs consist of ASCII letters, digits, hyphens and underscores and are case-insensitive.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call while it waits for the repository to be opened, where the
    /// implementation opens it for the call.</param>
    /// <remarks>
    /// A variant stored as an alias resolves to the content of its source. A retired variant is not found, even while its content has not been physically
    /// removed yet.
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file or the variant does not exist.</exception>
    /// <exception cref="DanglingAliasException">The variant is an alias whose source data file is missing (a subtype of
    /// <see cref="RepoFileNotFoundException"/>).</exception>
    /// <exception cref="ArgumentException"><paramref name="variantId"/> is empty or contains characters that are not allowed.</exception>
    ValueTask<IRepoFile> GetVariantAsync(FileId fileId, string variantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a read-only, seekable stream over the content of an existing main file. The caller owns the stream and must dispose it.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="accessPattern">How the caller is going to read the stream: from start to end, or by seeking within it. This is a hint that the
    /// implementation may use to choose how it reads the content; the stream can be read either way.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call while it waits for the repository to be opened, where the
    /// implementation opens it for the call.</param>
    /// <remarks>
    /// This is equivalent to <see cref="GetAsync(FileId, CancellationToken)"/> followed by <see cref="IRepoFile.OpenReadAsync(FileAccessPattern, CancellationToken)"/>, and
    /// the stream behaves the same way: it is seekable, may support only asynchronous reads, and the access pattern is only a hint.
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file does not exist.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="accessPattern"/> is not a defined value.</exception>
    ValueTask<Stream> OpenAsync(FileId fileId, FileAccessPattern accessPattern, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a read-only, seekable stream over the content of an existing variant of a file. The caller owns the stream and must dispose it.
    /// </summary>
    /// <param name="fileId">The ID of the main file.</param>
    /// <param name="variantId">The ID of the variant.</param>
    /// <param name="accessPattern">How the caller is going to read the stream: from start to end, or by seeking within it. This is a hint that the
    /// implementation may use to choose how it reads the content; the stream can be read either way.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call while it waits for the repository to be opened, where the
    /// implementation opens it for the call.</param>
    /// <remarks>
    /// This is equivalent to <see cref="GetVariantAsync(FileId, string, CancellationToken)"/> followed by
    /// <see cref="IRepoFile.OpenReadAsync(FileAccessPattern, CancellationToken)"/>, and the stream behaves the same way: it is seekable, may support only
    /// asynchronous reads, and the access pattern is only a hint.
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file or the variant does not exist.</exception>
    /// <exception cref="DanglingAliasException">The variant is an alias whose source data file is missing (a subtype of
    /// <see cref="RepoFileNotFoundException"/>).</exception>
    /// <exception cref="ArgumentException"><paramref name="variantId"/> is empty or contains characters that are not allowed.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="accessPattern"/> is not a defined value.</exception>
    ValueTask<Stream> OpenVariantAsync(
        FileId fileId, string variantId, FileAccessPattern accessPattern, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enumerates every file group in the repository. Intended for recovery and audit tooling.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the enumeration.</param>
    /// <remarks>
    /// <para>
    /// This is for rare, deliberate operations such as reconciling the repository with an application database restored to an earlier point in time. It
    /// reads the whole repository, which on a large one is a long operation, so it is not meant for routine use.</para>
    /// <para>
    /// The order of the results is unspecified, and files added or deleted while the enumeration is in progress may or may not appear. Each entry
    /// says whether the file was pending deletion or indeterminate when it was found; <see cref="RepoFileEntry"/> says what an application may do
    /// with an entry of each kind, and what it may not do with the entries of a read-only instance, whose flags are only its best reading.</para>
    /// </remarks>
    IAsyncEnumerable<RepoFileEntry> EnumerateFilesAsync(CancellationToken cancellationToken = default);
}
