namespace FulcrumFS;

/// <summary>
/// Represents a transaction of an <see cref="IFileRepo"/>: adds and deletions of main files that take effect together when the transaction is committed
/// around the application's database commit.
/// </summary>
/// <remarks>
/// <para>
/// <b>Commit around the database commit.</b> Pass the application's database commit to
/// <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>. The transaction is made durable as staged first, the database commit runs,
/// and the transaction commits; so the repository always knows whether a database commit was attempted, and a rollback or a dispose never has to guess.
/// A framework that owns the database commit and offers only hooks around it calls <see cref="StageAsync(CancellationToken)"/> before each attempt and
/// ends the staging through the <see cref="IFileRepoStage"/> it gets. A caller that has no database commit at all calls
/// <see cref="CommitWithoutDatabaseAsync(CancellationToken)"/>.</para>
/// <para>
/// <b>The rule for applications:</b> every database commit that adds a reference to a file the transaction added, or removes the last reference to a
/// file it deletes, happens inside the commit call, or between <see cref="StageAsync(CancellationToken)"/> and the end of the stage. Never commit such a
/// database change first and the transaction afterwards: a failure between the two then rolls back files that committed rows reference.</para>
/// <para>
/// <b>Rolling back and disposing</b> end a transaction that has not committed by what is known of its database commit. A transaction that is not staged
/// is rolled back: what it added is removed and its deletions are forgotten. A staged one is rolled back too when every database commit attempt since
/// its staging is known not to have committed. Otherwise it is lost: its files are kept, and the implementation resolves them against the database
/// later. A dispose never throws.</para>
/// <para>
/// <b>A transaction can be used again only after a commit that succeeded,</b> which leaves it empty for its next batch, so bulk work can be committed in
/// batches. A rollback, a dispose, the end of the repository's session, becoming lost and being rolled back as idle finish it: every later add,
/// deletion, staging and commit throws a <see cref="RepoTransactionFinishedException"/> that says why, while a rollback or a dispose of a finished transaction does nothing and does not
/// throw. A database commit that throws does not finish the transaction: it stays staged, and the commit can be made again. A unit of work whose
/// transaction ended with the session (<see cref="RepoTransactionEndReason.SessionEnded"/>) can be run again on a new transaction, unless the
/// repository itself was disposed, which ends its session for good.</para>
/// <para>
/// <b>End every transaction.</b> A repository can also roll back a transaction that is not staged and through which no call has been made for a long
/// time, which a transaction that the application has forgotten about comes to (<see cref="RepoTransactionEndReason.Idle"/>). A local repository does
/// so after its <c>MaxTransactionIdleTime</c>, 24 hours by default. A call that is under way keeps the transaction from being idle, however long it takes,
/// and a transaction that holds nothing is never idle: one through which nothing was added or deleted yet, or whose last batch was committed.</para>
/// <para>
/// Beginning a transaction does no work in the repository: it enters the repository at its first add, deletion or staging.</para>
/// </remarks>
public interface IFileRepoTransaction : IAsyncDisposable
{
    /// <summary>
    /// Gets the repository the transaction belongs to.
    /// </summary>
    IFileRepo Repository { get; }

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
    /// The repository generates the new file's ID. The file is durable once the add returns, and nothing references it until the transaction commits: a
    /// rollback, a dispose of a transaction that is not staged, or a crash before the transaction is staged removes it.</para>
    /// <para>
    /// The files of the returned group know their sizes without storage access or a network round trip (see
    /// <see cref="IRepoFile.GetLengthAsync(CancellationToken)"/>).</para>
    /// <para>
    /// The pipeline runs before the file is stored. Progress of each processor can be observed by enumerating the returned task before awaiting it (see
    /// <see cref="TaskWithProgress{T}"/>).</para>
    /// </remarks>
    /// <exception cref="FileProcessingException">A processor in the pipeline rejected or failed to process the source.</exception>
    /// <exception cref="FileSourceUnchangedException">The pipeline made no changes to the source and its
    /// <see cref="FileProcessingPipeline.UnchangedMainSourceMode"/> is <see cref="UnchangedMainSourceMode.Throw"/>.</exception>
    /// <exception cref="RepoInsufficientFreeSpaceException">The repository is short of free space. Nothing was written, and the transaction is as it
    /// was.</exception>
    /// <exception cref="ArgumentException">The extension is not valid, or the pipeline declares a variant twice or with an ID that is too long. Like
    /// every failure of an add, it comes through the returned task.</exception>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished.</exception>
    /// <exception cref="InvalidOperationException">The transaction is staged, or its database commit is running.</exception>
    /// <exception cref="TimeoutException">The repository could not be reached in time. Nothing was done, and the transaction is as it was.</exception>
    /// <exception cref="IOException">An I/O error occurred. Nothing was done, and the transaction is as it was, unless it says that it is finished.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    TaskWithProgress<IRepoFileGroup> AddAsync(
        Stream stream,
        string extension,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an existing file, or a file added by this transaction, when the transaction commits. Throws if the file does not exist.
    /// </summary>
    /// <param name="fileId">The ID of the file to delete.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call before the deletion is recorded.</param>
    /// <remarks>
    /// Use this method when the application believes the file exists, so that a mismatch surfaces as an exception. To delete a file that may already be
    /// gone, use <see cref="TryDeleteAsync(FileId, CancellationToken)"/>, which says what a deletion does.
    /// </remarks>
    /// <exception cref="RepoFileNotFoundException">The file does not exist: it never existed, or its deletion has already been carried out.</exception>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished.</exception>
    /// <exception cref="InvalidOperationException">The transaction is staged, or its database commit is running.</exception>
    /// <exception cref="TimeoutException">The repository could not be reached in time. Nothing was done, and the transaction is as it was.</exception>
    /// <exception cref="IOException">An I/O error occurred. Nothing was done, and the transaction is as it was, unless it says that it is finished.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    Task DeleteAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an existing file, or a file added by this transaction, when the transaction commits, if the file exists, and reports whether it does.
    /// </summary>
    /// <param name="fileId">The ID of the file to delete.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call before the deletion is recorded.</param>
    /// <returns>
    /// <see langword="true"/> if the file exists and its deletion is recorded, or this transaction added it and the add is now discarded;
    /// <see langword="false"/> if no such file exists, in which case nothing is recorded.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Until the transaction commits the file stays as it is, and a rollback forgets the deletion. Once it has committed, the file is removed at a time
    /// that depends on the implementation and its settings, and it can be read until then.</para>
    /// <para>
    /// A file that another open transaction is adding exists: the call does not wait for that transaction, and the deletion takes effect whatever the
    /// order of the two commits. If the adding transaction rolls back, the deletion finds no file and is done. A file that is deleted twice, by one
    /// transaction or by two, is simply deleted.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished.</exception>
    /// <exception cref="InvalidOperationException">The transaction is staged, or its database commit is running.</exception>
    /// <exception cref="TimeoutException">The repository could not be reached in time. Nothing was done, and the transaction is as it was.</exception>
    /// <exception cref="IOException">An I/O error occurred. Nothing was done, and the transaction is as it was, unless it says that it is finished.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    Task<bool> TryDeleteAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits the transaction around the application's database commit: stages the transaction, runs the database commit, and commits. This is the normal
    /// and preferred way to commit.
    /// </summary>
    /// <param name="databaseCommit">The application's database commit. It is run once for each call, and only once the transaction is durably staged. It
    /// must not call this transaction.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call until the database commit is called, and that is passed to the database
    /// commit. Once the database commit has returned it is not observed.</param>
    /// <remarks>
    /// <para>
    /// <b>What the repository throws before the database commit runs</b> has a type of its own, so that a call site can tell "the database commit was not
    /// run" from an exception of the database commit itself: a <see cref="RepoTransactionFinishedException"/> if the transaction is finished, and a
    /// <see cref="RepoTransactionStagingException"/> if it is still usable, as it was before the call. The one exception without a type of its own is a
    /// cancellation seen before the database commit is called.</para>
    /// <para>
    /// <b>If the database commit throws,</b> its exception is rethrown and the transaction stays staged. The call can be made again, which runs the
    /// database commit again and commits; or the transaction is rolled back or disposed, which acts on what is known of the attempts.</para>
    /// <para>
    /// <b>Once the database commit has returned, the commit does not throw a failure of its own</b> and observes no cancellation. A commit that cannot be
    /// completed then leaves the transaction's files to be resolved against the database, which holds the commit, and is reported through
    /// <see cref="IFileRepo.TransactionCompletionFailed"/>. An exception that a handler of that event throws comes out of this call and undoes nothing:
    /// do not take an exception from this call to mean that nothing was committed.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished. The database commit was not run.</exception>
    /// <exception cref="RepoTransactionStagingException">The repository could not be reached in time. The database commit was not run, and the
    /// transaction is as it was before the call.</exception>
    /// <exception cref="InvalidOperationException">The database commit of the transaction is running already, or the transaction has a stage open (see
    /// <see cref="StageAsync(CancellationToken)"/>), whose staging is ended through the stage. The database commit was not run.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="databaseCommit"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the database commit was called. The database commit was not run.
    /// The transaction is as it was, or is staged if the cancellation was seen after the staging: it can be committed again or rolled back.</exception>
    Task CommitAsync(Func<CancellationToken, Task> databaseCommit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits the transaction around the application's database commit, which is given a state so that it needs no closure.
    /// </summary>
    /// <typeparam name="TState">The type of the state.</typeparam>
    /// <param name="state">The state that is passed to the database commit.</param>
    /// <param name="databaseCommit">The application's database commit.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call until the database commit is called, and that is passed to the database
    /// commit.</param>
    /// <remarks>
    /// See <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>, also for what it throws.
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished. The database commit was not run.</exception>
    /// <exception cref="RepoTransactionStagingException">The repository could not be reached in time. The database commit was not run, and the
    /// transaction is as it was before the call.</exception>
    /// <exception cref="InvalidOperationException">The database commit of the transaction is running already, or the transaction has a stage open. The
    /// database commit was not run.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="databaseCommit"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the database commit was called. The database commit was not run.
    /// The transaction is as it was, or is staged if the cancellation was seen after the staging: it can be committed again or rolled back.</exception>
    Task CommitAsync<TState>(TState state, Func<TState, CancellationToken, Task> databaseCommit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits a transaction that has no database commit at all: stages it and commits.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the call until the transaction is staged.</param>
    /// <remarks>
    /// <para>
    /// <b>It must never be called after the application has committed its database by itself.</b> A failure between that database commit and this call
    /// rolls the transaction back, because it was never staged, and removes files that committed rows reference. A call site that has a database commit
    /// passes it to <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>.</para>
    /// <para>
    /// It is refused on a transaction that is staged, for which a database commit was attempted already. A database commit that was verified by other
    /// means is confirmed through <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/> with a database commit that only returns.
    /// </para>
    /// <para>
    /// Once the transaction is staged the call runs to its end as a commit after a database commit does, and reports a commit that cannot be completed in
    /// the same way: through <see cref="IFileRepo.TransactionCompletionFailed"/>, and an exception that a handler of that event throws comes out of
    /// this call.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished.</exception>
    /// <exception cref="RepoTransactionStagingException">The repository could not be reached in time. The transaction is as it was before the call.
    /// </exception>
    /// <exception cref="InvalidOperationException">The transaction is staged: a database commit was attempted for it.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the transaction was staged. The transaction is as it was.
    /// </exception>
    Task CommitWithoutDatabaseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stages the transaction for a database commit that the caller makes itself, and returns the stage that the hooks around that database commit end the
    /// staging through. Call it before every attempt at the database commit.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the call until the stage is returned. When the call is cancelled, the database
    /// commit must not run.</param>
    /// <returns>The stage of the current staging. A transaction that is staged with its stage open returns the same stage again.</returns>
    /// <remarks>
    /// <para>
    /// This is for a framework that owns the database commit and offers only hooks around it. Every database commit that references the transaction's
    /// files happens between this call and the end of the stage (see <see cref="IFileRepoStage"/>). Each call notes another attempt at the database
    /// commit: report each attempt that fails through <see cref="IFileRepoStage.ReportFailure(Exception)"/>.</para>
    /// <para>
    /// What the repository throws, it throws before the stage is returned, and the database commit must then not run.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished.</exception>
    /// <exception cref="RepoTransactionStagingException">The repository could not be reached in time. The transaction is as it was before the call.
    /// </exception>
    /// <exception cref="InvalidOperationException">The database commit of the transaction is running.</exception>
    Task<IFileRepoStage> StageAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends the transaction without committing it. A dispose does the same.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the call while it waits for another call on the transaction to finish. Nothing
    /// is done then.</param>
    /// <remarks>
    /// <para>
    /// A transaction that is not staged is rolled back: the files it added are removed and its deletions are forgotten. A staged one is rolled back as well
    /// if every database commit attempt since its staging is known not to have committed; otherwise it is lost, and its files are kept until they are
    /// resolved against the database. A transaction whose last batch committed has nothing to undo.</para>
    /// <para>
    /// In every case the transaction is finished afterwards. On a transaction that is finished already the call does nothing and does not throw, so a
    /// catch block that rolls back is safe in every case.</para>
    /// <para>
    /// A rollback that finds corruption in the repository reports it through <see cref="IReadOnlyFileRepo.CorruptionDetected"/> once it is done, and an
    /// exception that a handler of that event throws comes out of this call. The transaction is rolled back all the same. An implementation whose
    /// rollback reads nothing of the files, as that of a local repository, never does.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The database commit of the transaction is running.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled while the call waited for another call on the transaction.</exception>
    Task RollbackAsync(CancellationToken cancellationToken = default);
}
