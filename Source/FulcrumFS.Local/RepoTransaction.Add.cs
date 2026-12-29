namespace FulcrumFS;

/// <content>
/// The add.
/// </content>
internal sealed partial class RepoTransaction
{
    /// <summary>
    /// Adds a new file to the repository from a file stream, whose name gives the extension, processing it through the specified pipeline.
    /// </summary>
    /// <param name="stream">The source file stream.</param>
    /// <param name="leaveOpen">Whether to leave the stream open; otherwise the add closes it whether it succeeds or fails.</param>
    /// <param name="pipeline">The pipeline, or the selector that chooses it by extension.</param>
    /// <param name="cancellationToken">A token that cancels the add.</param>
    /// <returns>The new file with the variants that its pipeline declares (see
    /// <see cref="AddAsync(Stream, string, bool, IFileProcessingPipelineSelector, CancellationToken)"/>).</returns>
    public TaskWithProgress<RepoFileGroupInfo> AddAsync(
        FileStream stream, bool leaveOpen, IFileProcessingPipelineSelector pipeline, CancellationToken cancellationToken = default)
    {
        return StartAdd(stream, extension: null, leaveOpen, pipeline, cancellationToken);
    }

    /// <summary>
    /// Adds a new file to the repository from a stream, processing it through the specified pipeline.
    /// </summary>
    /// <param name="stream">The source stream.</param>
    /// <param name="extension">The extension of the source.</param>
    /// <param name="leaveOpen">Whether to leave the stream open; otherwise the add closes it whether it succeeds or fails.</param>
    /// <param name="pipeline">The pipeline, or the selector that chooses it by extension.</param>
    /// <param name="cancellationToken">A token that cancels the add.</param>
    /// <returns>The new file with the variants that its pipeline declares. The file is in the repository and durable when the task completes, and
    /// nothing references it until the transaction commits: a rollback, a dispose or a crash removes it.</returns>
    /// <remarks>
    /// <para>
    /// In order:</para>
    /// <list type="number">
    /// <item><b>The floor of free space.</b> The add is refused while the free space of the repository's volume is below the floor (see
    /// <see cref="RepoOwner.EnsureFreeSpaceForAdd"/>), before anything is written.</item>
    /// <item>The lock is made sure of.</item>
    /// <item>The pipelines run in working directories of their own, which are reserved. The new file has no ID yet, no lock of a file is held and the
    /// transaction has not entered the journal for this file: an add that fails here has nothing on disk but its working directories.</item>
    /// <item>The lock is made sure of again, since a pipeline can run for minutes, and the transaction enters the journal if this is the first
    /// operation of its batch.</item>
    /// <item>The ID of the new file is generated. The add takes the file's lock, which it holds until it returns, and checks that the ID is not taken:
    /// the lock is free and there is no group.</item>
    /// <item>The file enters the journal's set of files being added and the line of the add is appended to the journal, in one hold of the
    /// journal lock, and the add waits for the confirmed flush of that line: the line is on disk, and the instance was the owner by a check that
    /// began after it was. <b>A file being added is listed before it exists.</b></item>
    /// <item>Only then is the group created and are the files moved in, flushed at their destination, and the directories flushed.</item>
    /// </list>
    /// <para>
    /// A rollback of the transaction takes the same lock for each file it removes, so within one process an add and the rollback of its
    /// transaction cannot cross.</para>
    /// <para>
    /// <b>An add whose line is not confirmed fails,</b> and has ended with its session: it creates no group and removes nothing but its own
    /// working directories. Its line stays, which is harmless: a file that is listed and has no group is treated everywhere as not there.</para>
    /// <para>
    /// <b>An add that fails after its line was confirmed</b> removes the group at once, by a rename into the working directory under the file's
    /// lock. If that fails, the group gets the whole-file delete marker and the transaction records a deletion of the file, so that a commit
    /// sends the group through a housekeeping run. The transaction is still usable, unless its session has ended.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished: before the call, or because its session ended while the
    /// pipeline ran, or because the line of the add could not be appended or was not confirmed, which ends the session, or because the owner has
    /// been disposed.</exception>
    /// <exception cref="RepoInsufficientFreeSpaceException">The free space of the repository's volume is below the floor. Nothing was written,
    /// and the transaction is as it was.</exception>
    /// <exception cref="InvalidOperationException">The transaction is staged, or its database commit is running.</exception>
    /// <exception cref="ArgumentException">The extension is not valid, or the pipeline declares a variant twice or with an ID that is too long. It
    /// comes through the task, as every failure of an add does.</exception>
    /// <exception cref="TimeoutException">The repository lock could not be had within the usual access wait. Nothing was added.</exception>
    /// <exception cref="IOException">The file could not be added, which includes a new file ID that turned out to be taken. Nothing was added.
    /// </exception>
    public TaskWithProgress<RepoFileGroupInfo> AddAsync(
        Stream stream, string extension, bool leaveOpen, IFileProcessingPipelineSelector pipeline, CancellationToken cancellationToken = default)
    {
        return StartAdd(stream, extension, leaveOpen, pipeline, cancellationToken);
    }

    private TaskWithProgress<RepoFileGroupInfo> StartAdd(
        Stream stream, string? extension, bool leaveOpen, IFileProcessingPipelineSelector pipeline, CancellationToken cancellationToken)
    {
        var source = new AddSourceStream(stream, leaveOpen);

        // The task is not given the token: a task whose token is cancelled throws before it starts the add, which could then not close the stream.
        // The add looks at the token itself, first, so that every failure goes through the catch below.
        return new(CancellationToken.None, async (_, progressCallback) =>
        {
            // Whether the add raises what is queued when it is done: not if it is a call from inside the delegate of the database commit, where
            // the commit holds the transaction's lock (the plan's 15.1 rule 9). Every other add does, also one that is refused for its token or
            // its stream.
            bool raisesEvents = false;

            try
            {
                ThrowIfInDatabaseCommit();
                raisesEvents = true;

                cancellationToken.ThrowIfCancellationRequested();

                // Read here and not when the add is called, so that a stream whose name is not a path fails the add like any other failure.
                extension ??= FilePath.ParseAbsolute(((FileStream)stream).Name, PathOptions.None).Extension;

                await EnterAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    return await AddCoreAsync(source, extension, pipeline, progressCallback, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    Exit();
                }
            }
            catch
            {
                // Until the processing context of the main file has taken the stream over, the add closes it.
                await source.CloseIfNotTakenOverAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                if (raisesEvents)
                    _owner.Events.RaiseQueued();
            }
        });
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK.
    private async ValueTask<RepoFileGroupInfo> AddCoreAsync(
        AddSourceStream source,
        string extension,
        IFileProcessingPipelineSelector selector,
        Func<ProgressValue, ValueTask>? progressCallback,
        CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        ThrowIfStaged();

        // What is wrong with the arguments is said first: an extension that is not valid, and a pipeline that declares a variant twice or with an
        // ID that is too long, are refused whatever the state of the volume and of the lock.
        extension = FileExtension.Normalize(extension);
        var pipeline = selector.GetPipeline(extension);
        RepoFileAdd.ValidateVariants(pipeline);

        // The floor of free space: the first thing an add does in the repository, before its pipeline writes anything to the working directory. It
        // asks for no lock and writes nothing, so an add that is refused here has cost a comparison.
        _owner.EnsureFreeSpaceForAdd();

        await EnsureLockAsync(cancellationToken).ConfigureAwait(false);

        var add = new RepoFileAdd(_owner, progressCallback, cancellationToken);

        try
        {
            // In the working directory, with no lock of a file held and nothing in the journal. Format version 2 holds the file's lock for the
            // whole pipeline; here it is needed only from the line of the add on.
            await add.RunAsync(source, extension, pipeline).ConfigureAwait(false);

            _factory.StepHook?.Invoke(RepoTransactionStep.AddPipelineCompleted, this);

            // The pipeline can have run for minutes, in which the session can have ended. The next operation of the application makes the take,
            // and this is one. Not under the file's lock: a take starts a session, which waits for the locks of the files it removes.
            //
            // A session that ended while the pipeline ran took what the batch had added before with it: the transaction has ended. One that had
            // not entered the journal yet had nothing in the session that ended, and enters the journal now, in the session that the instance
            // has; unless the owner was disposed meanwhile, which ends every transaction of it.
            await EnsureLockAsync(cancellationToken).ConfigureAwait(false);

            bool entersJournal = _journal is null;
            var journal = EnterJournal();

            try
            {
                return await AddToGroupAsync(add, journal, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // A transaction that entered the journal for this add and has nothing in it leaves the journal again, so that the transaction is
                // in the journal only while it has something there: a commit with nothing in it never reaches the journal. Not one that the
                // journal refused because its session had ended: that one is finished.
                if (entersJournal && EndedBy is null && journal.State is JournalTransactionState.Open && !journal.HasLines && !journal.HasDeletions)
                {
                    // Forgotten first: a look from outside must not find a journal transaction that this call is ending for no reason of its own.
                    // Nothing of it is in the journal, so the journal only forgets it.
                    _journal = null;
                    await _engine.RollbackAsync(journal, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await add.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The second half of an add: under the file's lock, the journal first and the group only if the journal says so.
    private async ValueTask<RepoFileGroupInfo> AddToGroupAsync(RepoFileAdd add, JournalTransaction journal, CancellationToken cancellationToken)
    {
        // The new file gets its ID here, where the lock below is the first thing that needs it.
        var fileId = _factory.CreateFileId();
        var fileGuid = fileId.Guid;
        bool isLocked = false;

        try
        {
            // Only if it is free: nothing else can know the ID of a file that does not exist yet, so a lock that is held is another file's.
            using var fileLock = await _owner.FileLocks.LockAsync(fileGuid, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            isLocked = true;

            // The check that the new ID is not taken is made here, under the file's lock, before the file enters the journal's set and before its
            // line is written. Made any later, the add's own clean-up or the rollback of its transaction would remove the other file's group. A
            // file that an unfinished transaction lists is taken as well, whether or not its group is there: an add of that transaction that
            // failed, or was discarded, has removed the group and left the line.
            //
            // It is a look and not the outcome of the move that follows, because it has to come before the line: once the line is written, the
            // journal lists the ID, and the rollback of its transaction removes whatever group has it. The move looks again (see
            // RepoFileAdd.MoveIn).
            if (_owner.Layout.GetGroupDirectory(fileGuid).Exists || _engine.TryGetFileStatus(fileGuid, out _))
                throw RepoFileAdd.CreateIdTakenException(fileId);

            // The ID is passed to the journal once and never again, whatever comes of it: its line may be in the journal.
            //
            // Anything but "added" means that the transaction has ended, with its session or before this call: the session had ended, the
            // append failed, or the line was not confirmed. NOTHING IS CREATED, and nothing is removed but the working directories of this add.
            if (await _engine.AddAsync(journal, fileGuid).ConfigureAwait(false) is not JournalAddResult.Added)
                throw CreateEndedException(journal);

            try
            {
                _factory.StepHook?.Invoke(RepoTransactionStep.AddLineConfirmed, this);

                // ACTS BY PATH: the group is created and the files are moved into it. WHAT COVERS IT IS THE CONFIRMED FLUSH OF THE LINE OF THE
                // ADD, which the journal has just answered: the line is on disk, and the instance was the owner by a check that began after it
                // was. Had another instance taken the lock before that check, the check would have read its session ID and failed. Since it
                // passed, that instance had not begun to read the journal: it reads the line and rolls the transaction back. A group that is
                // created after that is listed by no unfinished transaction of the new owner and is never referenced, which costs its space.
                var hook = _factory.StepHook;
                return add.MoveIn(fileId, hook is null ? null : () => hook(RepoTransactionStep.AddFilesMoved, this));
            }
            catch
            {
                // The add failed after its line was confirmed.
                //
                // ACTS BY PATH, WITH NO OWNERSHIP CHECK: the group is removed at once, under the file's lock that is still held. None is needed.
                // The transaction is not staged, since nothing can stage it while this add holds its lock, so no database references the file;
                // and an instance that has taken the repository lock meanwhile read the line of the add with no staging after it, and rolls
                // the transaction back, which removes the same group.
                //
                // Not a group that the move found to be there already: that one is another file's, and the add has put nothing into it. The
                // journal is told nothing about it either: the file stays in the set until the transaction is finished, which is harmless.
                if (!add.FoundForeignGroup)
                {
                    // The file leaves the journal's set if its group is gone or was never created. If the group could not be moved it has the
                    // whole-file delete marker, the file stays in the set so that a rollback removes it, and the transaction holds a deletion
                    // of it, so that a commit sends the group through a run like any other deletion and never reports it as added. If the
                    // session has ended, the journal changes nothing: the next session start rolls the transaction back.
                    if (_engine.DiscardAdd(journal, fileGuid, _owner.Groups.Remove(fileGuid)) is JournalDiscardResult.DeletionRecorded)
                        _owner.NoteRunDue(RepoRunDue.LeftByOperation);
                }

                throw;
            }
        }
        catch (TimeoutException) when (!isLocked)
        {
            throw RepoFileAdd.CreateIdTakenException(fileId);
        }
    }
}
