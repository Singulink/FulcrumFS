namespace FulcrumFS;

/// <summary>
/// Represents a staged transaction for an <see cref="ILegacyFileRepo"/>: a transaction for application transactions that delete many files, committed in two calls,
/// <see cref="StageAsync(CancellationToken)"/> before the application commits its database and <see cref="ILegacyFileRepoStage.CommitAsync(CancellationToken)"/>
/// after.
/// </summary>
/// <remarks>
/// <para>
/// The commit ordering rule is the same as for an <see cref="ILegacyFileRepoTransaction"/>: stage, commit the database, then commit the stage. Staging must make
/// the recorded deletions durable, so that once the application has committed its database the deletions are not lost, however many files they cover. A
/// staged transaction has no commit method of its own, so it cannot be committed without being staged first. When nothing needs to happen between the two
/// steps, <see cref="StageAndCommitAsync(CancellationToken)"/> performs both.</para>
/// <para>
/// If the process ends after staging and before the stage has been committed, the files the transaction added or deleted are resolved by a cleanup pass
/// through the callback passed to <see cref="IFileRepoCleaner.CleanAsync(TimeSpan, Func{FileId, Task{IndeterminateResolution}}?, CancellationToken)"/>.
/// Disposing the transaction before its stage has been committed must leave the same state and not roll the transaction back, for the reason given on
/// <see cref="ILegacyFileRepoTransaction"/>: the transaction cannot know whether the application's database committed before it was disposed. The files it added,
/// and once it is staged the files whose deletion it recorded, stay readable, are reported as indeterminate by
/// <see cref="ILegacyFileRepo.EnumerateFilesAsync(CancellationToken)"/> and are resolved by a cleanup pass through the callback; a pass without a callback leaves
/// them as they are. Deletions of a transaction that was disposed before it was staged were never made durable, so nothing happens to those files and they
/// are not indeterminate. An application that knows that its database did not commit calls <see cref="RollbackAsync(CancellationToken)"/> before the
/// transaction is disposed, which discards the added files and the recorded deletions at once. Disposing a transaction that has been committed or rolled
/// back, or that added and deleted nothing, does nothing, and disposal does not throw.</para>
/// <para>
/// How the deletions are made durable is up to the implementation, and the behavior described here does not depend on it. The local
/// <c>FileRepo</c> writes them to one journal file, except on a repository whose format version is 1, which has no journals: there it writes and holds
/// a marker per deleted file, as an ordinary transaction does, at a cost that grows with the number of files.</para>
/// </remarks>
public interface ILegacyFileRepoStagedTransaction : IAsyncDisposable
{
    /// <summary>
    /// Gets the repository the transaction belongs to.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The transaction has been disposed.</exception>
    ILegacyFileRepo Repository { get; }

    /// <summary>
    /// Adds a new file to the repository from the specified file stream, taking the extension from the stream's file name, and processes it through the
    /// specified pipeline.
    /// </summary>
    /// <param name="stream">The source file stream.</param>
    /// <param name="leaveOpen">Indicates whether to leave the stream open after the operation completes. If <see langword="false"/>, the stream is closed
    /// whether the add succeeds or fails.</param>
    /// <param name="pipeline">The processing pipeline, or the selector that chooses one by extension.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <returns>The resulting file group, including the main file and any variants declared by the pipeline.</returns>
    /// <remarks>
    /// See <see cref="AddAsync(Stream, string, bool, IFileProcessingPipelineSelector, CancellationToken)"/>.
    /// </remarks>
    TaskWithProgress<IRepoFileGroup> AddAsync(
        FileStream stream,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a new file to the repository from the specified stream and extension, and processes it through the specified pipeline.
    /// </summary>
    /// <param name="stream">The source stream.</param>
    /// <param name="extension">The source file extension including the leading period, or an empty string if it has none.</param>
    /// <param name="leaveOpen">Indicates whether to leave the stream open after the operation completes. If <see langword="false"/>, the stream is closed
    /// whether the add succeeds or fails.</param>
    /// <param name="pipeline">The processing pipeline, or the selector that chooses one by extension.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <returns>The resulting file group, including the main file and any variants declared by the pipeline.</returns>
    /// <remarks>
    /// <para>
    /// The file is added exactly as by <see cref="ILegacyFileRepoTransaction.AddAsync(Stream, string, bool, IFileProcessingPipelineSelector, CancellationToken)"/>
    /// and is committed or rolled back together with the transaction's deletions.</para>
    /// <para>
    /// The files of the returned group know their sizes without storage access or a network round trip (see
    /// <see cref="IRepoFile.GetLengthAsync(CancellationToken)"/>).</para>
    /// </remarks>
    /// <exception cref="FileProcessingException">A processor in the pipeline rejected or failed to process the source.</exception>
    /// <exception cref="FileSourceUnchangedException">The pipeline made no changes to the source and its
    /// <see cref="FileProcessingPipeline.ThrowWhenMainSourceUnchanged"/> option is set.</exception>
    /// <exception cref="InvalidOperationException">The transaction has been staged or rolled back.</exception>
    /// <exception cref="ObjectDisposedException">The transaction has been disposed.</exception>
    TaskWithProgress<IRepoFileGroup> AddAsync(
        Stream stream,
        string extension,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an existing file, or a file added by this transaction, by its file ID.
    /// </summary>
    /// <param name="fileId">The ID of the file to delete.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <remarks>
    /// <para>
    /// The file must exist when this method is called. The deletion is recorded by the transaction and made durable by
    /// <see cref="StageAsync(CancellationToken)"/>; an implementation does not have to write anything before then.</para>
    /// <para>
    /// Use this method when the application believes the file exists, so that a mismatch surfaces as an exception. To delete a file that may already be gone,
    /// use <see cref="TryDeleteAsync(FileId, CancellationToken)"/> instead. Deleting a file that this transaction added discards the add. Deleting a file
    /// that this transaction has already deleted or discarded does nothing.</para>
    /// <para>
    /// Deleting a file that another transaction has also deleted succeeds, including when that deletion has committed and the file is pending cleanup.
    /// Implementations must make the deletions converge in every delete mode, whichever kind of transaction made them. Only a file that is gone, or never
    /// existed, throws.</para>
    /// <para>
    /// A file that another transaction has added and not committed yet exists. An implementation either accepts its deletion, which then wins (once this
    /// transaction has committed, the file is deleted whatever the adding transaction does afterwards, and that transaction's commit succeeds without
    /// bringing the file back), or does not accept it while the adding transaction is open: it may wait briefly for that transaction to finish, and
    /// refuses the deletion with a <see cref="RepoFileBusyException"/> if it is still open then, as described on
    /// <see cref="ILegacyFileRepoTransaction.DeleteAsync(FileId, CancellationToken)"/>. It does so in this method or in
    /// <see cref="StageAsync(CancellationToken)"/>, which is before the application commits its database. A deletion that has committed is never undone
    /// by the add.</para>
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file was not found in the repository: it never existed, or its deletion has already been carried
    /// out.</exception>
    /// <exception cref="RepoFileBusyException">Another transaction is adding the file and has not finished, and the implementation does not accept the
    /// deletion of such a file. Nothing has been recorded.</exception>
    /// <exception cref="InvalidOperationException">The transaction has been staged or rolled back.</exception>
    /// <exception cref="ObjectDisposedException">The transaction has been disposed.</exception>
    Task DeleteAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an existing file, or a file added by this transaction, by its file ID if it exists, and reports whether it did.
    /// </summary>
    /// <param name="fileId">The ID of the file to delete.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <returns>
    /// <see langword="true"/> if the file existed and its deletion is now recorded by this transaction (or was added by this transaction and has been
    /// discarded); <see langword="false"/> if no such file exists.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Use this method instead of <see cref="DeleteAsync(FileId, CancellationToken)"/> when a missing file is not an error for the caller, for example when
    /// deleting a record whose file may be gone after the database was restored from a backup taken later than the repository's. Nothing is recorded when
    /// <see langword="false"/> is returned.</para>
    /// <para>
    /// A file that another transaction has deleted exists until its deletion has been carried out, so this method returns <see langword="true"/> for a file
    /// whose deletion has committed and is pending cleanup, and the deletions converge as described on
    /// <see cref="DeleteAsync(FileId, CancellationToken)"/>.</para>
    /// <para>
    /// A file that another transaction has added and not committed yet exists as well: it is never reported as missing while that transaction is open, and
    /// its deletion is accepted, waited for or refused as described on <see cref="DeleteAsync(FileId, CancellationToken)"/>.</para>
    /// </remarks>
    /// <exception cref="RepoFileBusyException">Another transaction is adding the file and has not finished, and the implementation does not accept the
    /// deletion of such a file. Nothing has been recorded.</exception>
    /// <exception cref="InvalidOperationException">The transaction has been staged or rolled back.</exception>
    /// <exception cref="ObjectDisposedException">The transaction has been disposed.</exception>
    Task<bool> TryDeleteAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stages the transaction: makes the deletions it recorded durable and returns the stage that commits the transaction. Call this before committing the
    /// application's database, and commit the stage after.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the call before the transaction has been staged. Once it is staged, the call is
    /// not interrupted.</param>
    /// <returns>The stage that commits the transaction.</returns>
    /// <remarks>
    /// <para>
    /// Once the transaction is staged, files can no longer be added to it or deleted by it.</para>
    /// <para>
    /// A failure to stage is thrown, and so is a cancellation. Nothing has been staged in that case and the transaction is as it was before the call: it can
    /// be staged again or rolled back, and the application must not commit its database. Disposing it then records nothing for its deletions and leaves the
    /// files it added indeterminate (see <see cref="ILegacyFileRepoStagedTransaction"/>); roll it back first to discard them at once.</para>
    /// <para>
    /// An implementation that does not accept the deletion of a file that another transaction is adding, and finds that out when it stages, may wait
    /// briefly for that transaction to finish before it throws a <see cref="RepoFileBusyException"/> (see
    /// <see cref="DeleteAsync(FileId, CancellationToken)"/>). Nothing has been staged then either, and the transaction can be staged again once the
    /// adding transaction has finished.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The transaction has already been staged, or it has been rolled back.</exception>
    /// <exception cref="RepoFileBusyException">One of the deletions is of a file that another transaction is adding and has not finished, which the
    /// implementation does not accept (see <see cref="DeleteAsync(FileId, CancellationToken)"/>). Nothing has been staged.</exception>
    /// <exception cref="IOException">The deletions could not be made durable.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the transaction had been staged. Nothing has been staged.</exception>
    /// <exception cref="ObjectDisposedException">The transaction has been disposed.</exception>
    Task<ILegacyFileRepoStage> StageAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stages the transaction and commits the stage, for callers that have no database commit to make between the two steps.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the call before the transaction has been staged, or before the commit has
    /// started.</param>
    /// <remarks>
    /// <para>
    /// This is equivalent to calling <see cref="StageAsync(CancellationToken)"/> and then <see cref="ILegacyFileRepoStage.CommitAsync(CancellationToken)"/> on the
    /// returned stage, and fails in the same ways.</para>
    /// <para>
    /// The stage is not returned, so a commit that failed cannot be made again. When this method throws, dispose the transaction: that leaves its files
    /// for a cleanup pass, as described on <see cref="ILegacyFileRepoStagedTransaction"/>, and on <see cref="ILegacyFileRepoStage.CommitAsync(CancellationToken)"/> if
    /// the commit had started and failed. A caller that wants them discarded at once calls <see cref="RollbackAsync(CancellationToken)"/> first, which
    /// rolls the transaction back unless the commit had started. Call the two methods separately if a failed commit is to be retried.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The transaction has already been staged, or it has been rolled back.</exception>
    /// <exception cref="IOException">The transaction could not be staged or committed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the transaction had been staged, or before the commit had
    /// started.</exception>
    /// <exception cref="ObjectDisposedException">The transaction has been disposed.</exception>
    Task StageAndCommitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Rolls back the transaction, discarding the files it added and the deletions it recorded. The transaction cannot be used afterwards.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <remarks>
    /// <para>
    /// Rolling back is possible before and after staging. Once <see cref="ILegacyFileRepoStage.CommitAsync(CancellationToken)"/> has been called, this method does
    /// nothing, because the application has committed its database by then.</para>
    /// <para>
    /// Rolling back is how an application that knows that its database did not commit discards the transaction's files at once: disposing the transaction
    /// without rolling it back does not discard them but leaves them for a cleanup pass to resolve (see <see cref="ILegacyFileRepoStagedTransaction"/>). Do not
    /// roll back once the database commit has been attempted and its outcome is not known, or files that a committed row references are deleted and
    /// deletions that it committed are abandoned.</para>
    /// <para>
    /// A failure to roll back an individual file is not thrown: the file is left for the cleaner and the failure is reported through
    /// <see cref="ILegacyFileRepo.TransactionCompletionFailed"/>.</para>
    /// </remarks>
    Task RollbackAsync(CancellationToken cancellationToken = default);
}
