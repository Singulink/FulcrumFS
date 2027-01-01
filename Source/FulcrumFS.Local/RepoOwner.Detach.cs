namespace FulcrumFS;

/// <content>
/// The detach of the backup policy (the plan's 9.1): the call that removes it, and the finishing of a detach that was interrupted.
/// </content>
internal sealed partial class RepoOwner
{
    // How many lines of deletions a detach holds before it writes them to its waiting file.
    private const int DetachLineBufferSize = 4096;

    // How old the last confirmation of ownership may be before a detach deletes the next file of the backup directory.
    private static readonly TimeSpan DetachRecheckInterval = TimeSpan.FromSeconds(1);

    // Written by a session start, and inside the entry of a run.
    private volatile bool _isDetaching;

    // The targets whose chain the last detach gave up without knowing it, for the next call that removes or attaches a policy to name. Forgotten with the instance.
    private IReadOnlyList<BackupChainLeftOpen> _unknownChainsOfDetach = [];

    /// <summary>
    /// Gets a value indicating whether a detach of the backup policy is under way, or was interrupted and is still to be finished, as the info file says it. The
    /// instance has no policy to go by then, and nothing is sealed or applied, but the repository still counts as one with a policy (see
    /// <see cref="HasBackupPolicy"/>). The next run finishes it before it does anything else, and so does the next call about the policy.
    /// </summary>
    public bool IsDetaching => _isDetaching;

    /// <summary>
    /// Detaches the backup policy from the repository (the plan's 9.1), or finishes a detach that was interrupted. Needs no backup services and nothing of a target.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the call until it begins to write. It has changed nothing then.</param>
    /// <remarks>
    /// <para>
    /// <b>Between runs,</b> inside an entry of a run, as a change of the policy is made (see <see cref="SetBackupPolicyAsync"/>). In this order:</para>
    /// <list type="number">
    /// <item>The work on every target is cancelled and the gate closed to it, which waits for no pass. The chains that the files of the targets name are read. Then
    /// the info file gets the flag <c>detaching</c>. <b>That is the point at which the detach has happened:</b> from here on it is finished, whatever
    /// interrupts it, and nothing is sealed, applied or reclaimed any more.</item>
    /// <item>Every change set that is still present is read, for the deletions whose group is in the retained directory. The journal is cut only after that, so that a
    /// detach which cannot read one leaves no segment behind at each try. What the cut closed is read into a new carry: the lines of every transaction that has not
    /// ended, as they are, whether a run still has to act on it or it is not finished. The deletions that runs have released or reported, its <c>P</c> and
    /// <c>Q</c> lines, are left out.</item>
    /// <item>These go to a waiting file of today, together with those of the change sets. They are deletions recorded at the detach from then on, which the removal
    /// rule governs like any other. The file is flushed and in place before anything that named them goes.</item>
    /// <item>The carry is moved into place, after an ownership check that began after everything was read, and the input is deleted.</item>
    /// <item><c>backup/</c> is removed except <c>backup/seq</c>, which is written first if it is behind: from then on nothing else says which run number was the
    /// last. The change sets go first, so that a detach that has to be made again files none of them twice, and the files of the targets last, since they
    /// name the chains.</item>
    /// <item>The info file is written without the policy and without the flag.</item>
    /// <item>With nothing held, the chains are closed where that can be done, for no longer than the usual access wait. One that cannot be is tried again by each
    /// later run.</item>
    /// </list>
    /// <para>
    /// <b>An interruption</b> after the first step leaves the flag, and the detach is made again from its first step. Repeating one changes nothing: a deletion that is
    /// filed twice finds no group the second time. The chains that were read are kept in memory; after a restart they are read again, as far as their files are
    /// still there. The others stay open, and nothing names them.</para>
    /// <para>
    /// <b>A change set names nothing but retained groups to a detach.</b> A deleted group that is still in the files directory is named by the journal: by a <c>P</c> or a
    /// <c>Q</c> line, or by its transaction if the run that reported it was stopped before its carry was in place. So a change set that the repository did not write
    /// takes no file away that is in use.</para>
    /// <para>
    /// <b>A change set that holds damage,</b> or is not one of the repository's own by its number or by what is before and after it, does not keep the policy from being
    /// detached. The deleted files that it alone names stay in the retained directory for good, which costs space, and the next result of a run names it. <b>One that
    /// cannot be read</b> for another reason fails the detach before the cut, since it can be a file that something holds for a moment.</para>
    /// <para>
    /// <b><see cref="PolicyLock"/> is not entered.</b> A commit that removes goes by whether the repository has a policy, and it does until the last step is done. One that
    /// sees it a moment longer leaves its deletions for a run.</para>
    /// <para>
    /// <b>Ownership</b> is confirmed before the first change, twice in each try of the two writes of the info file, before the files of the journal are moved, and
    /// before anything of <c>backup/</c> is deleted, with a check that began after the carry was in place.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The call is made from inside one of a run's own callbacks. Nothing was changed.</exception>
    /// <exception cref="NotSupportedException">As in <see cref="EnsureLockAsync"/>.</exception>
    /// <exception cref="TimeoutException">The repository lock could not be had within the usual access wait, or something stayed inside the gate for that long.
    /// Nothing was changed.</exception>
    /// <exception cref="IOException">Something could not be read, written or deleted, or the instance lost its session while the call was under way. If the detach
    /// had begun, the next run finishes it.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. Nothing was changed.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public async Task<BackupPolicyChangeResult> RemoveBackupPolicyAsync(CancellationToken cancellationToken)
    {
        // The call makes synchronous I/O, which is not made on the caller's thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        ThrowIfInsideRunCallback("The backup policy cannot be removed");

        while (true)
        {
            await EnsureLockAsync(cancellationToken).ConfigureAwait(false);
            var current = _backupPolicy;

            if (!HasBackupPolicy)
            {
                // A run can have finished the detach of a call that failed.
                var unknown = TakeUnknownChainsOfDetach();
                return unknown.Count is 0 ? BackupPolicyChangeResult.Unchanged : new(changed: false, attached: false, targetsAdded: [], targetsRemoved: [], unknown);
            }

            if (await TryDetachAsync(current, cancellationToken).ConfigureAwait(false))
            {
                IReadOnlyList<BackupChainLeftOpen> leftOpen = [.. await CloseChainsOfDetachAsync().ConfigureAwait(false), .. TakeUnknownChainsOfDetach()];
                return new(changed: true, attached: false, targetsAdded: [], targetsRemoved: [.. (current?.Policy.Targets ?? []).Select(t => t.Id)], leftOpen);
            }
        }
    }

    // Makes a detach for a call, or finishes the one that was interrupted. Returns false if the instance lost its session before that, or another call was there
    // first: the caller looks again.
    private async ValueTask<bool> TryDetachAsync(BackupPolicyFile? current, CancellationToken cancellationToken)
    {
        bool hasBegun = false;

        try
        {
            using var run = await EnterForPolicyAsync(cancellationToken).ConfigureAwait(false);

            if (run is null || _backupPolicy != current || !HasBackupPolicy)
                return false;

            var entryToken = run.CancellationToken;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entryToken);

            try
            {
                StepHook?.Invoke(RepoOwnerStep.PolicyChangeEntered);

                if (!_isDetaching)
                    await BeginDetachAsync(linked.Token, entryToken).ConfigureAwait(false);

                hasBegun = true;
                await FinishDetachAsync(entryToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (entryToken.IsCancellationRequested && (_isDetaching || !cancellationToken.IsCancellationRequested))
            {
                throw _isDisposed ? new ObjectDisposedException(DisposedObjectName) : CreatePolicySessionEndedException();
            }
        }
        finally
        {
            // Once the entry is left. A run acts on what the detach has filed, or finishes the detach.
            if (hasBegun || _isDetaching)
                NoteRunDue(RepoRunDue.LeftByOperation);
        }

        return true;
    }

    // Every chain that is still to be closed is one of the policy that is gone.
    private Task<IReadOnlyList<BackupChainLeftOpen>> CloseChainsOfDetachAsync()
    {
        return BackupTargets.CloseChainsAsync(BackupTargets.GetChainsToClose(), _lifetime.Token);
    }

    private IReadOnlyList<BackupChainLeftOpen> TakeUnknownChainsOfDetach() => Interlocked.Exchange(ref _unknownChainsOfDetach, []);

    // Keeps the chains that a detach gives up. It is done again by each try, and the files that named them can be gone by then.
    private void KeepChainsOfDetach(List<BackupChainLeftOpen> chains)
    {
        BackupTargets.CloseAtNextRun(chains);

        var unknown = _unknownChainsOfDetach.ToList();
        AddChains(unknown, chains.Where(c => c.ChainId is null));
        Volatile.Write(ref _unknownChainsOfDetach, unknown);
    }

    // MUST BE CALLED INSIDE THE ENTRY OF A RUN. The first step of a detach: gives every target up, and has the info file say that the detach is under way. Until the
    // write begins, the token of the caller ends it with nothing changed.
    private async ValueTask BeginDetachAsync(CancellationToken cancellationToken, CancellationToken entryToken)
    {
        var current = _backupPolicy!;
        ConfirmOwnershipForPolicy();

        using var closing = await BackupTargets.CloseForAsync([.. current.Policy.Targets.Select(t => t.Id)], cancellationToken).ConfigureAwait(false);
        var chains = await ReadChainsOfTargetFilesAsync(static _ => true, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var info = Layout.ReadInfoFile().WithDetaching(true);
            await WriteInfoFileForPolicyAsync(info, RetryTimer.Start(PolicyLockWait, PolicyWriteRetryDelay), entryToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            GiveUpUnlessPolicyOnDiskIs(current);

            // The write observes nothing but the end of the session. It may have arrived, so the caller is not told that it cancelled the call, whatever its token says.
            if (ex is OperationCanceledException)
                throw _isDisposed ? new ObjectDisposedException(DisposedObjectName) : CreatePolicySessionEndedException();

            throw;
        }

        // In this order, so that no commit finds a repository without a policy in between.
        _isDetaching = true;
        SetLoadedPolicy(null);
        Volatile.Write(ref _unknownChainsOfDetach, []);
        KeepChainsOfDetach(chains);
    }

    /// <summary>
    /// MUST BE CALLED INSIDE THE ENTRY OF A RUN, while <see cref="IsDetaching"/> is set. Makes the rest of a detach, from the cut of the journal on, whatever of it was
    /// made before (see <see cref="RemoveBackupPolicyAsync"/>). A run calls this before it does anything else.
    /// </summary>
    /// <param name="cancellationToken">A token that ends it between two of its steps, or within a long one. What is left is made by the next call.</param>
    /// <exception cref="IOException">Something could not be read, written or deleted, or the journal holds damage, which has ended the session; or the session ended.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public async ValueTask FinishDetachAsync(CancellationToken cancellationToken)
    {
        // After a restart, nothing but their files names the chains.
        KeepChainsOfDetach(await ReadChainsOfTargetFilesAsync(static _ => true, cancellationToken).ConfigureAwait(false));
        StepHook?.Invoke(RepoOwnerStep.DetachBegun);

        await ReleaseReportedDeletionsAsync(cancellationToken).ConfigureAwait(false);
        await RemoveBackupFilesAsync(cancellationToken).ConfigureAwait(false);

        var info = Layout.ReadInfoFile().WithBackupPolicyAttached(false).WithDetaching(false);
        await WriteInfoFileForPolicyAsync(info, RetryTimer.Start(PolicyLockWait, PolicyWriteRetryDelay), cancellationToken).ConfigureAwait(false);

        StepHook?.Invoke(RepoOwnerStep.DetachEnded);
        _isDetaching = false;
    }

    // The second to the fourth step: has every deletion that waits for the backup wait for the removal rule instead.
    //
    // ACTS BY PATH. The check at its start covers what a run's covers before its cut: the temporary files and the leftovers that the listing found are deleted, and
    // the next segment is created. The one before the waiting file is moved, and the one before the carry is, began after everything was read, so what was read is
    // what the owner of the repository has. A carry of an instance that has lost the lock is discarded by its number, with the lines that it left out.
    private async ValueTask ReleaseReportedDeletionsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ConfirmOwnershipForPolicy();

        var directory = Layout.Journal;
        var session = JournalSession ?? throw CreatePolicySessionEndedException();
        var listing = JournalListing.Read(directory.Directory);

        RepoHousekeeping.ThrowIfActiveSegmentIsMissing(listing, session);
        listing.DeleteTemporaryFiles();
        listing.DeleteLeftovers();

        // Before the cut: a change set that cannot be read fails the detach, and each try would leave one more segment.
        var deletions = new DetachedDeletions(directory);
        AddDeletionsOfChangeSets(deletions, cancellationToken);

        // The transactions that go on after the cut: what they append is in the new segment.
        var unfinished = new HashSet<JournalTransactionId>();
        var next = JournalSegment.Create(directory.Directory, listing.NextSegmentNumber);
        bool isCut = false;

        try
        {
            isCut = Journal.TryCut(next, unfinished, cancellationToken);
        }
        finally
        {
            if (!isCut)
                next.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!isCut || await session.FlushAsync().ConfigureAwait(false) is not JournalFlushResult.Confirmed)
            throw CreatePolicySessionEndedException();

        StepHook?.Invoke(RepoOwnerStep.DetachCut);

        using var reader = new JournalReader(listing);
        reader.ReadStates();

        if (reader.IsDamaged)
            throw EndSessionForDamage(session, reader);

        using var carry = JournalCarryWriter.Create(reader);

        while (reader.TryReadLine(out var line, out var status))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (line.Transaction.IsDefault)
                deletions.Add(line.FileGuid);
            else if (status.State is not JournalReadState.Ended)
                carry.Write(line);
        }

        carry.Complete();
        StepHook?.Invoke(RepoOwnerStep.DetachCarryWritten);

        ConfirmOwnershipForPolicy();
        deletions.MoveIntoPlace(_time.GetUtcNow().UtcDateTime, carry.Number);

        var days = new List<DateTime>();
        directory.ListWaitingDays(days);
        Journal.SetWaitingDays(days);

        StepHook?.Invoke(RepoOwnerStep.DetachWaitingFileMoved);
        ConfirmOwnershipForPolicy();

        carry.TryMoveIntoPlace().ThrowIfFailed();

        // What a transaction that goes on still has to say comes in the new segment. Every other one that was carried is for the next run to act on.
        bool holdsWork = reader.Transactions.Any(t => t.Value.State is not JournalReadState.Ended && !unfinished.Contains(t.Key));
        Journal.NoteCarryInPlace([], [], [], [], holdsWork, holdsWork);

        StepHook?.Invoke(RepoOwnerStep.DetachCarryMoved);
        listing.DeleteInput(carry);
        StepHook?.Invoke(RepoOwnerStep.DetachInputDeleted);
    }

    // As a run that finds damage does (see RepoHousekeeping.CutAndReadAsync): the next session start reads the same input with nothing in memory, and writes a carry
    // without damage, from which the detach goes on.
    private IOException EndSessionForDamage(JournalSession session, JournalReader reader)
    {
        foreach (var name in reader.GetDamagedFiles())
            ((IJournalHost)this).ReportDamagedJournalFile(name);

        var error = new IOException("The journal of the repository holds damage, so the instance's session was ended. The next housekeeping run goes on with the removal " +
            "of the backup policy.");

        session.End(JournalSessionEndReason.DamageFound, error);
        return error;
    }

    // Adds the deletions of every change set that is present and whose group is in the retained directory. The others are named by the journal (see
    // RemoveBackupPolicyAsync), and a filed deletion would be carried out on the files directory as well.
    //
    // One that holds damage gives none of its lines: a file ID in it need not be the one that was written. Neither does one that is not the repository's own, as a
    // reclaim has it (see RepoBackupTargets.FindForeignChangeSet), by its number, and by what it says of the one before it. Those are passed over and reported. They are
    // gone through from the last one down: a file says which one is before it, and backup/seq names the last one, or one before it.
    //
    // The cursors are not gone by, as a reclaim does: one that is not the repository's own would have its own change sets passed over, and what they alone name would
    // stay for good. To remove the policy is a way out for a target that stopped for that.
    private void AddDeletionsOfChangeSets(DetachedDeletions deletions, CancellationToken cancellationToken)
    {
        var files = ListChangeSetFiles();

        if (files.Count is 0)
            return;

        var last = TryReadLastSealed();
        var failures = new List<Exception>();
        ChangeSetHeader? after = null;

        foreach (var (run, file) in Enumerable.Reverse(files))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);
                ChangeSetHeader header;

                using (var reader = ChangeSetReader.Open(stream))
                {
                    header = reader.Header;
                    reader.Verify();
                }

                if (FindForeign(run, header, after, last) is { } foreign)
                    throw new InvalidDataException(foreign);

                after = header;
                stream.Position = 0;

                using (var reader = ChangeSetReader.Open(stream))
                {
                    while (reader.TryRead(out var line))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // What a volume that has gone away answers here is not gone by: the check that precedes the move of the waiting file began later.
                        if (line.Kind is ChangeSetLineKind.Deleted && Layout.GetRetainedGroupDirectory(line.FileGuid).Exists)
                            deletions.Add(line.FileGuid);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                failures.Add(new InvalidDataException(
                    $"The file '{file.PathDisplay}', in which a housekeeping run had reported its changes to the backup, could not be used when the backup policy was " +
                    $"removed. Deleted files that it names can stay in '{Layout.RetainedDirectory.PathDisplay}': {ex.Message}",
                    ex));
            }
            catch (IOException ex)
            {
                throw new IOException(
                    $"The removal of the backup policy cannot go on, because the file '{file.PathDisplay}', in which a housekeeping run had reported its changes to the " +
                    "backup, cannot be read. Make it readable, or move it out of that directory: the next housekeeping run, or the next call, then goes on. " +
                    $"Deleted files that only a file which was moved away names stay in '{Layout.RetainedDirectory.PathDisplay}': {ex.Message}",
                    ex);
            }
        }

        if (failures.Count > 0)
            BackupTargets.NoteDetachFailure(failures.Count is 1 ? failures[0] : new AggregateException("Several change sets could not be used.", failures));
    }

    // Says what is wrong with a change set that is not one of the repository's own, or returns null. The one after it is the last that was found to be one.
    private static string? FindForeign(long run, ChangeSetHeader header, ChangeSetHeader? after, ChangeSetReference? last)
    {
        if (header.Reference.Run != run)
            return $"The change set of run {run} has the number of another, '{header.Reference}'.";

        if (last is { } sealedLast)
        {
            if (sealedLast.Run == run && sealedLast != header.Reference)
                return $"The change set is '{header.Reference}', and the repository has '{sealedLast}' as that of the run.";

            if (sealedLast.Run < run && sealedLast.Run >= (header.Previous?.Run ?? 0) && sealedLast != header.Previous)
                return $"The change set '{header.Reference}' follows '{header.Previous?.ToString() ?? "none"}', and the repository has '{sealedLast}' before it.";
        }

        if (after is not null && run >= (after.Previous?.Run ?? 0) && after.Previous != header.Reference)
            return $"The change set is '{header.Reference}', and the one after it, '{after.Reference}', follows '{after.Previous?.ToString() ?? "none"}'.";

        return null;
    }

    // The change set that backup/seq names, or null if the file is not there or cannot be read, which keeps nothing from being gone by but itself.
    private ChangeSetReference? TryReadLastSealed()
    {
        try
        {
            return Layout.Backup.SequenceFile.Exists ? BackupSequenceFile.Parse(BackupKeyFile.Read(Layout.Backup.SequenceFile)).File?.Last : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    // The change sets that are present, in the order of their numbers. A directory that is not there holds none: a detach that was interrupted has removed it, or the
    // volume has gone, which the check that follows the reading finds.
    private List<(long Run, IAbsoluteFilePath File)> ListChangeSetFiles()
    {
        var files = new List<(long Run, IAbsoluteFilePath File)>();

        if (!Layout.Backup.ChangesDirectory.Exists)
            return files;

        foreach (var file in Layout.Backup.ChangesDirectory.GetChildFiles())
        {
            if (BackupRunFileName.TryParse(file.Name, out var name) && name.Kind is BackupRunFileKind.ChangeSet)
                files.Add((name.Run, file));
        }

        files.Sort(static (x, y) => x.Run.CompareTo(y.Run));
        return files;
    }

    // The fifth step. A file that something has open is tried again for the usual access wait, and then fails the detach, which stays under way: a cursor or a change
    // set that was left would be taken for one of the next policy.
    //
    // ACTS BY PATH: each try begins with a check of its own, which for the first began after the carry was moved into place, and a check is made again before a file
    // if the last one is too old.
    private async ValueTask RemoveBackupFilesAsync(CancellationToken cancellationToken)
    {
        var backup = Layout.Backup;
        var retry = RetryTimer.Start(PolicyLockWait, PolicyWriteRetryDelay);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConfirmOwnershipForPolicy();

            try
            {
                if (backup.Directory.Exists)
                {
                    CatchUpSequenceFile();
                    StepHook?.Invoke(RepoOwnerStep.DetachSequenceFileReady);

                    Remove(backup.ChangesDirectory);
                    StepHook?.Invoke(RepoOwnerStep.DetachChangeSetsRemoved);

                    foreach (var entry in backup.Directory.GetChildEntries().ToList())
                    {
                        if (entry is IAbsoluteFilePath file && file.Name != backup.SequenceFile.Name)
                            Delete(file);
                        else if (entry is IAbsoluteDirectoryPath directory && directory.Name != backup.TargetsDirectory.Name)
                            Remove(directory);
                    }

                    Remove(backup.TargetsDirectory);

                    // A repository that has never sealed has no number to keep.
                    if (!backup.SequenceFile.Exists)
                    {
                        ConfirmForDeletion();
                        backup.Directory.Delete();
                    }
                }

                break;
            }
            catch (IOException)
            {
                if (!await retry.TryWaitAsync(cancellationToken).ConfigureAwait(false))
                    throw;
            }
        }

        StepHook?.Invoke(RepoOwnerStep.DetachBackupRemoved);

        void Remove(IAbsoluteDirectoryPath directory)
        {
            if (!directory.Exists)
                return;

            // Nothing of the repository is in a directory inside it. One that something else has put there goes as well, and a link without what it leads to.
            if ((directory.Attributes & FileAttributes.ReparsePoint) is 0)
            {
                foreach (var entry in directory.GetChildEntries().ToList())
                {
                    if (entry is IAbsoluteFilePath file)
                        Delete(file);
                    else if (entry is IAbsoluteDirectoryPath child)
                        Remove(child);
                }
            }

            ConfirmForDeletion();
            directory.Delete();
        }

        void Delete(IAbsoluteFilePath file)
        {
            ConfirmForDeletion();
            file.Delete();
        }

        void ConfirmForDeletion()
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!ConfirmOwnership(DetachRecheckInterval))
                ConfirmOwnershipForPolicy();
        }
    }

    // Has backup/seq name the last change set, as the first seal of a session finds it (see RepoHousekeeping.GetLastSealed): the file can be behind, and the change
    // sets and the files of the targets, which name later ones, are about to go. A policy that is attached later would otherwise give their numbers out again.
    //
    // The highest number that there is can only be one that the repository did not write, and nothing could be sealed after it. A backup/seq of a newer version of the
    // library is left as it is.
    private void CatchUpSequenceFile()
    {
        var backup = Layout.Backup;
        BackupSequenceFile? sequence = null;

        if (backup.SequenceFile.Exists)
        {
            var result = BackupSequenceFile.Parse(BackupKeyFile.Read(backup.SequenceFile));

            if (result.Status is BackupFileReadStatus.NotSupported)
                return;

            sequence = result.File;
        }

        var last = sequence?.Last;

        if (backup.TargetsDirectory.Exists)
        {
            foreach (var file in backup.TargetsDirectory.GetChildFiles())
            {
                if (!BackupDirectory.TryParseTargetFileName(file.Name, out _, out bool isBase))
                    continue;

                byte[] content = BackupKeyFile.Read(file);
                NoteLater(isBase ? BackupBaseFile.Parse(content).File?.Run : BackupCursorFile.Parse(content).File?.AsOf);
            }
        }

        var changeSets = ListChangeSetFiles().FindAll(c => c.Run is not BackupText.MaxRun);

        if (changeSets.Count > 0 && changeSets[^1].Run > (last?.Run ?? 0))
            NoteLater(ReadReference(changeSets[^1].Run, changeSets[^1].File));

        if (last is not { } found || found == sequence?.Last)
            return;

        BackupKeyFile.WriteTemporary(backup.SequenceFile, (sequence is null ? new BackupSequenceFile(found) : sequence with { Last = found }).GetContent());
        ConfirmOwnershipForPolicy();
        BackupKeyFile.MoveIntoPlace(backup.SequenceFile);

        void NoteLater(ChangeSetReference? reference)
        {
            if (reference is { Run: not BackupText.MaxRun } other && other.Run > (last?.Run ?? 0))
                last = other;
        }
    }

    // What a change set is, by its header. Of one that cannot be read the number is what counts: no chain of a later policy can have it, so any ID will do.
    private static ChangeSetReference ReadReference(long run, IAbsoluteFilePath file)
    {
        try
        {
            using var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);
            using var reader = ChangeSetReader.Open(stream);

            if (reader.Header.Reference is var reference && reference.Run == run)
                return reference;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
        }

        return new ChangeSetReference(run, Guid.NewGuid());
    }

    // The deletions that a detach files, on their way to one waiting file. Nothing is written if there are none.
    private sealed class DetachedDeletions(JournalDirectory directory)
    {
        private readonly JournalRecordFileWriter _writer = new(directory.Directory);
        private readonly List<JournalLine> _lines = [];

        public void Add(Guid fileGuid)
        {
            _lines.Add(JournalLine.Delete(fileGuid));

            if (_lines.Count is DetachLineBufferSize)
                WriteOut();
        }

        // Named as a run names one, for the time of the detach and the number of the carry that goes with it. A name that is taken gets the next second.
        public void MoveIntoPlace(DateTime time, long carryNumber)
        {
            WriteOut();

            if (!_writer.IsCreated)
                return;

            _writer.Flush();
            var name = JournalWaitingFileName.ForRun(time, carryNumber);

            while (true)
            {
                var move = _writer.TryMoveTo(name.GetFile(directory.CreateWaitingDayFolder(name.Time.Date)));

                if (move.Status is not FileMoveStatus.DestinationExists)
                {
                    move.ThrowIfFailed();
                    return;
                }

                name = name.WithTime(name.Time.AddSeconds(1));
            }
        }

        private void WriteOut()
        {
            _writer.Append(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_lines));
            _lines.Clear();
        }
    }
}
