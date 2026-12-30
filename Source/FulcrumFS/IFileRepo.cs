namespace FulcrumFS;

/// <summary>
/// Represents a transactional file repository. Code written against this interface rather than the local <c>FileRepo</c> keeps working when another
/// implementation, such as a repository served remotely, replaces the local directory one.
/// </summary>
/// <remarks>
/// <para>
/// The interface covers everything an application does with a repository once it exists: transactions that add and delete main files, fetching files and
/// variants, adding, replacing and retiring variants, enumeration, and the event that reports a commit which could not be completed. The read-only part
/// is <see cref="IReadOnlyFileRepo"/>, which this interface inherits. Creating, configuring and opening a repository, and its housekeeping, are not part
/// of either, since they depend on the implementation.</para>
/// <para>
/// What every operation can throw beyond what its member lists is on <see cref="IReadOnlyFileRepo"/>, and holds for the members of this interface too.
/// A member that writes throws an <see cref="InvalidOperationException"/> on a read-only repository (see <see cref="IsReadOnly"/>), and an add or a
/// replacement of a variant throws a <see cref="RepoInsufficientFreeSpaceException"/> while the repository is short of free space.</para>
/// <para>
/// <b>A variant operation that fails may have been done.</b> Variants are not transactional, so an add, a replacement or a retirement of a variant that
/// throws an <see cref="IOException"/> or a <see cref="TimeoutException"/> may have made its change all the same, for the whole of its tree or a part
/// of it: the answer of a repository that is served remotely can be lost on its way back, for example. Fetch the variants to find out, or call a method
/// that can be called again whatever the first call did:
/// <see cref="GetOrAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>,
/// <see cref="ReplaceVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/> or
/// <see cref="DeleteVariantsAsync(FileId, ReadOnlySpan{string}, CancellationToken)"/>.</para>
/// <para>
/// Implementations must be safe for concurrent use, so that one instance can serve a whole application. They must keep the commit model described on
/// <see cref="IFileRepoTransaction"/>: files that a transaction added are referenced by nothing until it commits, the transaction is committed around
/// the application's database commit, and a transaction whose database commit may have happened keeps its files until it is resolved against the
/// database.</para>
/// <para>
/// An implementation that generates file IDs in more than one place that is never coordinated with the others, such as a replicated implementation whose
/// primary and secondary can both generate IDs after a fail-over, must keep enough random bits in each ID that the generators cannot collide. The version 7
/// IDs that <see cref="FileIdMode.Sequential"/> generates keep 70 random bits for this reason, and the version 4 IDs of <see cref="FileIdMode.Secure"/> are
/// random apart from their version and variant bits.</para>
/// </remarks>
public interface IFileRepo : IReadOnlyFileRepo
{
    /// <summary>
    /// Occurs when a commit could not be completed, or could not be confirmed as completed, after the application's database commit had returned. The
    /// database holds the commit, and the files of the transaction are kept until they are resolved against the database.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and a <see cref="RepoTransactionCompletionFailureInfo"/> with the ID of the transaction and the failure. Once the
    /// application's database commit has returned, a commit does not throw for a failure of its own: it is raised through this event instead, once, by the
    /// commit call itself, before that call returns.</para>
    /// <para>
    /// An implementation that could not learn whether the repository recorded the commit, such as one that reaches its repository over a network and
    /// lost the answer, raises the event too. The commit may then have been recorded all the same, in which case nothing is left to resolve.</para>
    /// <para>
    /// <b>An exception that a handler throws comes out of the commit call and undoes nothing.</b> The transaction is committed all the same, so a call
    /// site must not take an exception from a commit to mean that nothing was committed, and must not run its database work again because of it. Every
    /// subscriber is called, one by one, whatever the others throw. Several exceptions come out as one <see cref="AggregateException"/>, and a single one
    /// as itself.</para>
    /// </remarks>
    event RepoEventHandler<IFileRepo, RepoTransactionCompletionFailureInfo>? TransactionCompletionFailed;

    /// <summary>
    /// Gets the algorithm the repository uses to generate file IDs.
    /// </summary>
    /// <remarks>
    /// IDs generated in <see cref="FileIdMode.Sequential"/> mode reveal when they were created, so applications that expose IDs to untrusted parties can check
    /// this before doing so.
    /// </remarks>
    FileIdMode FileIdMode { get; }

    /// <summary>
    /// Gets a value indicating whether the repository is read-only.
    /// </summary>
    /// <remarks>
    /// A read-only repository can be fetched from and enumerated, but every member that would write to it throws an
    /// <see cref="InvalidOperationException"/>, which an asynchronous member reports through the task that it returns:
    /// <see cref="BeginTransactionAsync"/>, the methods that add or replace variants,
    /// <see cref="GetOrAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/> included even where every variant
    /// exists, and <see cref="DeleteVariantsAsync(FileId, ReadOnlySpan{string}, CancellationToken)"/>.
    /// </remarks>
    bool IsReadOnly { get; }

    /// <summary>
    /// Begins a new transaction, in which main files are added and deleted and which is committed around the application's database commit.
    /// </summary>
    /// <remarks>
    /// Beginning a transaction does no work in the repository: a transaction enters it at its first add, deletion or staging.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The repository has been disposed. It comes through the returned task.</exception>
    /// <exception cref="InvalidOperationException">The repository is read-only (see <see cref="IsReadOnly"/>).</exception>
    ValueTask<IFileRepoTransaction> BeginTransactionAsync();

    /// <inheritdoc cref="AddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> AddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a new variant (and any nested variants declared by the pipeline) to an existing file. Variants are not transactional: the add is committed by the
    /// time it returns.
    /// </summary>
    /// <param name="fileId">The ID of the main file to which the variant is added.</param>
    /// <param name="variantId">The ID of the top-level variant to add. It has at most 100 characters, and so does the ID of each variant that the pipeline
    /// declares.</param>
    /// <param name="sourceVariantId">The ID of the variant to process, or <see langword="null"/> to process the main file.</param>
    /// <param name="pipeline">The processing pipeline for the top-level variant, or the selector that chooses one by extension.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <returns>The stored variants in pre-order (the top-level variant first, then nested variants in declaration order). A variant whose pipeline leaves
    /// its source unchanged is stored as an alias of that source, is included, and resolves to the content of its source.</returns>
    /// <remarks>
    /// <para>
    /// The file can be one whose transaction has not committed yet: a file exists from the moment its add returns. Its variant is stored at once all
    /// the same, and is removed with the file if that transaction is rolled back.</para>
    /// <para>
    /// The returned variants know their sizes without storage access or a network round trip (see
    /// <see cref="IRepoFile.GetLengthAsync(CancellationToken)"/>).</para>
    /// <para>
    /// A variant that was retired can be added again at once under the same ID, whatever its retirement left in the repository. To generate a
    /// variant that exists again, replace it (see
    /// <see cref="ReplaceVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>).</para>
    /// <para>
    /// An alias whose source data file is missing does not exist to the add: a variant with its ID is added in its place, and as the source variant it
    /// fails the add as a variant that does not exist does. Damage that the add cannot read past fails it with a
    /// <see cref="RepoCorruptedException"/>.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">A variant in the requested tree already exists.</exception>
    /// <exception cref="RepoFileNotFoundException">The file or the source variant does not exist.</exception>
    /// <exception cref="FileProcessingException">A processor in the pipeline rejected or failed to process the source.</exception>
    /// <exception cref="ArgumentException">A variant ID is empty, contains characters that are not allowed, or is longer than 100 characters.</exception>
    TaskWithProgress<IReadOnlyList<IRepoFile>> AddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="TryAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    TaskWithProgress<IReadOnlyList<IRepoFile>?> TryAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tries to add a new variant (and any nested variants declared by the pipeline) to an existing file. The operation is all-or-nothing: it returns
    /// <see langword="null"/> without adding anything if any variant ID in the tree already exists or is being added concurrently.
    /// </summary>
    /// <param name="fileId">The ID of the main file to which the variant is added.</param>
    /// <param name="variantId">The ID of the top-level variant to add. It has at most 100 characters, and so does the ID of each variant that the pipeline
    /// declares.</param>
    /// <param name="sourceVariantId">The ID of the variant to process, or <see langword="null"/> to process the main file.</param>
    /// <param name="pipeline">The processing pipeline for the top-level variant, or the selector that chooses one by extension.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <returns>The stored variants in the same order as
    /// <see cref="AddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>, or <see langword="null"/> if nothing was
    /// added.</returns>
    /// <remarks>
    /// The returned variants know their sizes without storage access or a network round trip (see <see cref="IRepoFile.GetLengthAsync(CancellationToken)"/>).
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file or the source variant does not exist.</exception>
    /// <exception cref="FileProcessingException">A processor in the pipeline rejected or failed to process the source.</exception>
    /// <exception cref="ArgumentException">A variant ID is empty, contains characters that are not allowed, or is longer than 100 characters.</exception>
    TaskWithProgress<IReadOnlyList<IRepoFile>?> TryAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="GetOrAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the variants of a tree (a top-level variant and any nested variants declared by the pipeline) that do not exist yet, and returns every variant in
    /// the tree, whether it was added now or existed already.
    /// </summary>
    /// <param name="fileId">The ID of the main file to which the variants are added.</param>
    /// <param name="variantId">The ID of the top-level variant.</param>
    /// <param name="sourceVariantId">The ID of the variant to process, or <see langword="null"/> to process the main file.</param>
    /// <param name="pipeline">The processing pipeline for the top-level variant, or the selector that chooses one by extension.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <returns>Every variant in the tree in the same order as
    /// <see cref="AddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>.</returns>
    /// <remarks>
    /// <para>
    /// Existing variants are returned unchanged and their pipelines do not run. This is the method to use for variants that are generated on demand. If a
    /// variant is missing, the call waits for other operations on the variants of the tree and on its source, and returns what they stored.</para>
    /// <para>
    /// The variants this call added know their sizes without storage access or a network round trip, while those that already existed may read theirs on
    /// demand (see <see cref="IRepoFile.GetLengthAsync(CancellationToken)"/>).</para>
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file or the source variant does not exist.</exception>
    /// <exception cref="FileProcessingException">A processor in the pipeline rejected or failed to process the source.</exception>
    /// <exception cref="ArgumentException">A variant ID is empty, contains characters that are not allowed, or is that of a variant to add and longer
    /// than 100 characters.</exception>
    TaskWithProgress<IReadOnlyList<IRepoFile>> GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ReplaceVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> ReplaceVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates a variant of an existing file again (and any nested variants declared by the pipeline), replacing what the tree held: each variant in
    /// the tree is stored anew, whether it exists, was retired or never existed. Variants are not transactional: the replacement is committed by the
    /// time it returns.
    /// </summary>
    /// <param name="fileId">The ID of the main file whose variant is replaced.</param>
    /// <param name="variantId">The ID of the top-level variant to replace. It has at most 100 characters, and so does the ID of each variant that the
    /// pipeline declares.</param>
    /// <param name="sourceVariantId">The ID of the variant to process, or <see langword="null"/> to process the main file. It cannot be a variant in the
    /// tree that the call stores.</param>
    /// <param name="pipeline">The processing pipeline for the top-level variant, or the selector that chooses one by extension.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <returns>The stored variants in the same order as
    /// <see cref="AddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>, which every variant in the tree is
    /// in.</returns>
    /// <remarks>
    /// <para>
    /// This is the method to use when a variant has to be generated again, for example for a new thumbnail size or a better encoder. There is no
    /// need to retire a variant that exists first, and it goes on existing throughout: a fetch made during the call gets its old content or its new
    /// content. A fetch from a file with a very large number of variants can, in a rare race with the call, still miss the variant or get content older
    /// than the content it replaced.</para>
    /// <para>
    /// A stream that is open when its file is replaced either goes on reading the content it was opened on or fails with an <see cref="IOException"/>.
    /// It never returns content of two versions. An <see cref="IRepoFile"/> fetched before the replacement may no longer open.</para>
    /// <para>
    /// Each variant in the tree is committed on its own. A call that fails part way, or a process that ends part way, leaves some variants of the tree
    /// replaced and the others as they were, each with whole content; calling the method again replaces them all.</para>
    /// <para>
    /// A variant outside the tree is left as it is, one that was made from a variant in the tree included: if it is an alias of a replaced variant, it
    /// goes on resolving to the old content, which stays for as long as an alias names it. The source can be such an alias, which makes the new
    /// variants from the content it resolves to.</para>
    /// <para>
    /// The call waits for other operations on the variants of the tree and on its source, so of two replacements of one variant at once, the one that
    /// is made last stands.</para>
    /// <para>
    /// The returned variants know their sizes without storage access or a network round trip (see
    /// <see cref="IRepoFile.GetLengthAsync(CancellationToken)"/>).</para>
    /// <para>
    /// Damage in what the tree held, such as an alias whose source data file is missing, does not stop the call: the new variant takes its place.
    /// Damage of the source fails the call as it fails an add.</para>
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file or the source variant does not exist.</exception>
    /// <exception cref="FileProcessingException">A processor in the pipeline rejected or failed to process the source.</exception>
    /// <exception cref="ArgumentException">A variant ID is empty, contains characters that are not allowed, or is longer than 100 characters, or the
    /// source variant is in the tree.</exception>
    TaskWithProgress<IReadOnlyList<IRepoFile>> ReplaceVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently retires the specified variants of a file.
    /// </summary>
    /// <param name="fileId">The ID of the file whose variants are retired.</param>
    /// <param name="variantIds">The full set of variant IDs to retire. Duplicates are ignored and ordering is irrelevant.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call while it waits. Variants that were retired before the cancellation
    /// stay retired.</param>
    /// <returns>
    /// The normalized IDs of the variants this call retired, in ordinal order, or an empty list if none needed retiring. Listed IDs that were already retired
    /// or never existed are not included.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A retired variant is not found by any fetch from the moment the call returns, and the call removes its content itself as far as it can. A variant
    /// that is not listed but is an alias of a listed variant goes on resolving to the retired variant's content, which stays for as long as an alias
    /// names it.</para>
    /// <para>
    /// To generate a variant again, for example for a new thumbnail size, replace it with
    /// <see cref="ReplaceVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/> rather than retire it and add it
    /// again: between a retirement and the add that follows it, the variant does not exist. A retired variant can be added again under the same ID at
    /// once.</para>
    /// <para>
    /// Retirement is not part of a transaction: it commits on its own as it runs, so it cannot be ordered with an application's database commit. An
    /// application that records variant IDs in its database must tolerate a recorded variant being gone, for example by regenerating it on demand with
    /// <see cref="GetOrAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>, rather than rely on the retirement
    /// and its database update committing together.</para>
    /// <para>
    /// The method is idempotent: an empty list, variants that are already retired and variant IDs that never existed are skipped and left out of the
    /// returned list.</para>
    /// </remarks>
    /// <exception cref="ArgumentException">A variant ID is empty or contains characters that are not allowed, or is that of the main file. An ID that
    /// is longer than a new variant can have is accepted, so that a variant which exists under it can be retired.</exception>
    ValueTask<IReadOnlyList<string>> DeleteVariantsAsync(FileId fileId, ReadOnlySpan<string> variantIds, CancellationToken cancellationToken = default);
}
