namespace FulcrumFS.Backup;

/// <content>
/// The base of a new chain: a full copy of the repository, made while the repository goes on working (the plan's 10.3). That of a chain of deleted files only
/// copies nothing (the plan's 10.12).
/// </content>
/// <remarks>
/// <para>
/// <b>The steps,</b> after the base file was written and the writer of the chain opened:</para>
/// <list type="number">
/// <item>The attempt begins with a write of <c>chain.info</c>: of a new one, as of no run, so nothing takes the chain for one that can be restored from; or of the
/// one that is there, unchanged but for its write ID, which is the ID of the attempt.</item>
/// <item>The journal is read between two runs (see <see cref="BackupBaseJournal"/>), and then every group in the files directory is copied, batch by batch, in
/// step with one listing of the chain. The markers of the indeterminate files of a batch are put and flushed before its groups are copied.</item>
/// <item>The journal is read once more, for the deletions that no run has reported and whose group a run has moved out of the walk's way already. Their groups are
/// copied in the same way, in step with a second listing.</item>
/// <item>The manifest of the run is committed, without a record.</item>
/// <item><c>chain.info</c> is committed as of the run, with the first run that the chain can be restored to and the bytes that a listing gives.</item>
/// <item>The cursor is written, which is what says that the base is complete. The pass then goes on as over any chain (see <see cref="RunAsync"/>): it removes
/// the base file and applies the change sets that were sealed meanwhile.</item>
/// </list>
/// <para>
/// <b>An interruption</b> anywhere before the cursor makes the next pass do all of it again. Where the walk stood is written nowhere: the chain itself says
/// what it has, and a group that is there is only listed.</para>
/// <para>
/// <b>If the last write of <c>chain.info</c> arrived and the cursor was not written,</b> the chain can be restored from while the next attempt writes into it. That is
/// why the markers come first: an attempt that ends in between shows no file as settled that is not.</para>
/// <para>
/// <b>A chain that another history has written is not gone on with.</b> A repository that was set back to an earlier state has lost the touches of the variants that
/// changed since, and a variant in the chain that has the name and the length of the repository's is not looked into. So each write of <c>chain.info</c> has an ID
/// that the base file names before it is made, and an attempt that finds another there stops the target (see <see cref="BackupBaseFile"/>, which also says what
/// this cannot tell).</para>
/// <para>
/// <b>Beside running runs.</b> The base is at the run k, which has completed its steps before the first group is looked at. Whatever happens to a file is
/// either seen by the walk or reported by a run after k, whose change set is applied to the chain after the base:</para>
/// <list type="bullet">
/// <item>A file that a transaction is adding which no run has reported is left out. Its transaction finishes later, and only a cut after that can report it. One
/// that was reported as indeterminate is copied and marked, and a later change set ends the marker.</item>
/// <item>A group that a run after k moves into the retained directory before the walk gets there is not walked. Its deletion is in a later change set, whose apply
/// copies the group from there: the gate holds it for as long as the target has no cursor. If that change set is not sealed yet when the walk ends, nothing would
/// say that the chain lacks a file that a database still references, so the third step copies it.</item>
/// <item>A variant that changes before or after its group was copied leaves a touch, which a run after k reports.</item>
/// </list>
/// <para>
/// <b>In a chain of deleted files only</b> the steps are the same and no group is copied. The second step goes over the files that the journal gives as indeterminate
/// in place of the groups of the repository, and puts their markers. So does the third with those of them that a run has moved since. What is deleted already
/// lies before the first run that the chain can be restored to, and what is deleted from then on is reported by a later run, whose apply copies it. That first
/// run is found as in a chain of all files: the markers are those of the moment at which the journal is read, which can be many runs after k, so they are wrong
/// for a restore to a run in between.</para>
/// </remarks>
internal sealed partial class BackupChainApply
{
    /// <summary>
    /// Makes the base of the chain, or goes on with it, and leaves the cursor of the target at its run.
    /// </summary>
    /// <exception cref="BackupTargetStoppedException">The chain is closed, belongs to something else, is further than the base or was written by another history of the
    /// repository, or the change set of the base is gone.</exception>
    /// <exception cref="BackupTargetException">A call to the target failed. What was copied is not copied again by the next pass.</exception>
    /// <exception cref="IOException">The repository could not be read, or a local file could not be written.</exception>
    /// <exception cref="OperationCanceledException">The pass was cancelled.</exception>
    public async Task MakeBaseAsync()
    {
        var header = ReadBaseHeader();
        var address = new BackupChainAddress(_pass.RepositoryId, _cursor.ChainId);
        var found = await BackupChainInfoObject.TryOpenAsync(_writer, address, _cancellationToken).ConfigureAwait(false);

        if (found is not null)
            CheckInfoOfBase(found.File);

        using var files = new BackupWorkFiles(_owner.Temp, _cursor.ChainId);
        bool isCommitted = await HasManifestOfBaseAsync(files).ConfigureAwait(false);

        if (isCommitted)
        {
            string key = BackupChainLayout.GetManifestKey(header.Reference.Run);
            CheckManifest(header, (await files.TryDownloadAsync(_writer, key, _cancellationToken).ConfigureAwait(false))?.File);
        }

        if (found is not null)
            CheckHistory(found.File);

        // Nothing is written to the chain before this.
        if (found is not null)
        {
            _info = found;
            await WriteInfoOfBaseAsync(found.File).ConfigureAwait(false);
        }
        else
        {
            var file = new BackupChainInfoFile(address.ChainId, address.RepositoryId, _pass.Target.Content, _pass.Policy);
            var writeId = await NoteWriteOfInfoAsync(null).ConfigureAwait(false);
            _info = await BackupChainInfoObject.CreateAsync(_writer, address, file, writeId, _cancellationToken).ConfigureAwait(false);
            Report();
        }

        await CopyRepositoryAsync().ConfigureAwait(false);

        // One that was sealed after the walk has ended counts as well, which only moves the first run up.
        long firstRestorableRun = _pass.NewestSealedRun + 1;

        if (!isCommitted)
        {
            var stream = files.Create(out var manifest);

            // No record, and no bytes either: chain.info has the total, from a listing.
            await using (stream.ConfigureAwait(false))
            {
                using var writer = new ManifestWriter(stream, GetManifestHeader(header));
                writer.Complete(0);
            }

            if (await CommitAsync(files, BackupChainLayout.GetManifestKey(header.Reference.Run), manifest, BackupCondition.MustNotExist)
                .ConfigureAwait(false) is { } there)
            {
                CheckManifest(header, there);
            }
        }

        long bytes = 0;

        await foreach (var info in _writer.ListAsync(BackupChainLayout.FilesDirectoryKey + "/", _cancellationToken).ConfigureAwait(false))
            bytes += BackupChainBytes.Counts(info) ? info.Length : 0;

        // On a volume that has gone away for a moment, groups that are there look missing. The base file is written first, inside the gate, whose ownership check
        // comes after everything that was read here and ends the session then.
        await WriteInfoOfBaseAsync(_info.File.WithPolicyValues(_pass.Policy) with
        {
            AsOf = header.Reference,
            FirstRestorableRun = firstRestorableRun,
            Bytes = bytes,
        }).ConfigureAwait(false);

        await WriteCursorAsync(header.Reference).ConfigureAwait(false);
    }

    // The header of the change set at which the base began, for its manifest, which follows no other in its chain.
    private ChangeSetHeader ReadBaseHeader()
    {
        ChangeSetHeader header;

        try
        {
            header = ReadChangeSetHeader(_cursor.AsOf.Run);
        }
        catch (FileNotFoundException ex)
        {
            throw new BackupTargetStoppedException($"The change set '{_cursor.AsOf}', at which the base began, is gone from the repository.", ex);
        }

        return header.Reference == _cursor.AsOf
            ? new ChangeSetHeader(header.Reference, previous: null, header.Times)
            : throw Stop($"The change set of run {_cursor.AsOf.Run} is '{header.Reference}', and the base began at '{_cursor.AsOf}'.");
    }

    private void CheckInfoOfBase(BackupChainInfoFile file)
    {
        CheckIsOpen(file);

        // An attempt that ended before it wrote the cursor leaves the chain as of the run of the base.
        if (file.AsOf is { } asOf && asOf != _cursor.AsOf)
            throw Stop($"The chain is as of the change set '{asOf}', and the repository is still making its base at '{_cursor.AsOf}'.");
    }

    // Whether the last write of chain.info is one that this repository has begun.
    private void CheckHistory(BackupChainInfoFile file)
    {
        if (_pass.Position.Base?.IsOwnWrite(file.WriteId) is not true)
        {
            throw Stop(
                $"The chain '{file.ChainId}' was last written by another history of the repository, as when the repository was set back to an earlier state while the " +
                "first full backup was being made. What the chain holds cannot be relied on, and the backup needs a new chain.");
        }
    }

    // Writes chain.info under an ID that the base file has first.
    private async ValueTask WriteInfoOfBaseAsync(BackupChainInfoFile file)
    {
        var writeId = await NoteWriteOfInfoAsync(_info.File.WriteId).ConfigureAwait(false);
        await _info.CommitAsync(file, writeId, _cancellationToken).ConfigureAwait(false);
        Report();
    }

    // Has the base file name a new write of chain.info, which was found with the ID that is given, or was not there.
    private async ValueTask<Guid> NoteWriteOfInfoAsync(Guid? found)
    {
        var begun = _pass.Position.Base ?? throw new OperationCanceledException("The target has no base any more.");
        var writeId = Guid.NewGuid();
        await _pass.WriteBaseAsync(begun.WithWrite(writeId, found)).ConfigureAwait(false);

        return writeId;
    }

    // Whether an earlier attempt has committed the manifest of the base. One of any other run comes from another history of the repository, and so does the plan of
    // an apply: none begins before the target has its cursor. A plan that cannot be read says nothing, as to an apply (see CheckPlan).
    private async ValueTask<bool> HasManifestOfBaseAsync(BackupWorkFiles files)
    {
        bool isFound = false;
        var plans = new List<long>();

        await foreach (var name in BackupTargetWork.ListBackupsAsync(_writer, _cancellationToken).ConfigureAwait(false))
        {
            if (name.Kind is BackupRunFileKind.ManifestPlan)
                plans.Add(name.Run);
            else if (name.Run == _cursor.AsOf.Run)
                isFound = true;
            else
                throw Stop($"The chain has a manifest of run {name.Run}, and the repository is still making its base at '{_cursor.AsOf}'.");
        }

        foreach (long run in plans)
        {
            if (await files.TryDownloadAsync(_writer, BackupChainLayout.GetPlanKey(run), _cancellationToken).ConfigureAwait(false) is { } plan &&
                TryReadHeader(plan.File, isPlan: true) is { } header)
            {
                throw Stop(
                    $"The chain has the plan of an apply of the change set '{header.Newest}', and the repository is still making its base at '{_cursor.AsOf}'. " +
                    "What that apply has changed in the chain is not known, so the target needs a new chain.");
            }
        }

        return isFound;
    }

    // Copies every group that was in the repository at the run of the base and is not deleted, and marks those whose file is indeterminate. Where the chain does
    // not hold what is live, it only does the second.
    private async ValueTask CopyRepositoryAsync()
    {
        var session = _owner.JournalSession;
        var unresolved = (await BackupBaseJournal.ReadAsync(_owner, _cancellationToken).ConfigureAwait(false)).Unresolved;

        var batch = new List<GroupCopy>();
        var damage = new List<RepoGroupDamage>();
        var filesWithDamage = new HashSet<Guid>();
        var empty = new List<GroupCopy>();
        long batchBytes = 0;
        long filesLeftOut = 0;
        var toMark = new List<Guid>();
        HashSet<Guid>? marked = null;

        await CopyGroupsAsync(_rules.HoldsLiveFiles ? RepoGroupWalk.ListForBackup(_owner.Layout) : [Sort(unresolved)], isWalk: true).ConfigureAwait(false);

        // Read once the walk is over, so a group that it did not meet had been moved before. Those that a change set has reported since are not here, and its
        // number is then below the first run that the chain can be restored to.
        var journal = await BackupBaseJournal.ReadAsync(_owner, _cancellationToken).ConfigureAwait(false);
        var moved = journal.UnreportedDeletions.Where(f =>
            (_rules.HoldsLiveFiles || unresolved.Contains(f)) && RepoGroups.GetState(_owner.Layout, f) is not RepoGroupState.Live);

        await CopyGroupsAsync([Sort(moved)], isWalk: false).ConfigureAwait(false);
        ReportDamage();

        static List<Guid> Sort(IEnumerable<Guid> files)
        {
            List<Guid> sorted = [.. files];
            sorted.Sort(BackupFileOrder.Compare);

            return sorted;
        }

        // Copies groups that are given in their order, in step with one listing of the chain: the target is asked about none by itself.
        async ValueTask CopyGroupsAsync(IEnumerable<IReadOnlyList<Guid>> lists, bool isWalk)
        {
            var chain = new ChainGroups(_writer, _cancellationToken);

            await using (chain.ConfigureAwait(false))
            {
                foreach (var files in lists)
                {
                    _cancellationToken.ThrowIfCancellationRequested();

                    foreach (var fileGuid in files)
                    {
                        if (!IsLeftOut(fileGuid, out bool isReported))
                            await CopyGroupAsync(fileGuid, await chain.ReadAsync(fileGuid).ConfigureAwait(false), isReported, isWalk).ConfigureAwait(false);
                    }
                }
            }

            await EndBatchAsync().ConfigureAwait(false);
        }

        // Asked for each group that is there, whose file was in the set before the group was created: one that is not there is finished.
        bool IsLeftOut(Guid fileGuid, out bool isReported)
        {
            isReported = false;

            if (_owner.Journal.TryGetFileStatus(fileGuid, out var status))
            {
                isReported = status is { IsReported: true, Phase: JournalFilePhase.Staged or JournalFilePhase.Lost };
                return !isReported;
            }

            // The set of a session that has ended says nothing.
            if (session is not { IsEnded: false })
                throw new OperationCanceledException("The session in which the base was being made has ended.");

            return false;
        }

        async ValueTask CopyGroupAsync(Guid fileGuid, List<RepoGroupFile> held, bool isReported, bool isWalk)
        {
            var place = await _source.ReadSourceAsync(_owner, fileGuid, _owner.AccessWait, _cancellationToken).ConfigureAwait(false);

            // To the walk a group that is deleted is none, wherever it is.
            if (place is RepoGroupPlace.None || (isWalk && place is not RepoGroupPlace.Files))
                return;

            var file = new BackupChangedFile(fileGuid, Kind: null, VariantIds: null);
            var decision = await DecideAsync(file, held).ConfigureAwait(false);

            if (IsInRepository(decision) && (isReported || unresolved.Contains(fileGuid)))
                toMark.Add(fileGuid);

            var group = new GroupCopy(file, [], decision);

            if (decision.Outcome is BackupGroupCopyOutcome.Copy)
            {
                batch.Add(group);
                batchBytes += decision.BytesAdded;
            }
            else
            {
                NoteDamage(group);
            }

            if (batch.Count >= _work.MaxBatchGroups || toMark.Count >= _work.MaxBatchGroups || batchBytes >= _work.MaxBatchBytes)
                await EndBatchAsync().ConfigureAwait(false);
        }

        async ValueTask EndBatchAsync()
        {
            if (toMark.Count > 0)
            {
                marked ??= await ListMarkersAsync().ConfigureAwait(false);

                if (await PutMarkersAsync(toMark, marked).ConfigureAwait(false))
                    await _writer.FlushAsync(_cancellationToken).ConfigureAwait(false);

                toMark.Clear();
            }

            await CopyBatchAsync(batch).ConfigureAwait(false);

            foreach (var group in batch)
                NoteDamage(group);

            batch.Clear();
            batchBytes = 0;
        }

        void NoteDamage(GroupCopy group)
        {
            if (group.Decision is { Outcome: BackupGroupCopyOutcome.NoMainFile, IsSourceEmpty: true, IsHeldByChain: false })
            {
                empty.Add(group);
                return;
            }

            // The second list has a group again that the walk met, if a run has moved it since.
            var fileGuid = group.File.FileGuid;

            if (filesWithDamage.Contains(fileGuid))
                return;

            int count = damage.Count;
            bool isLeftOut = FindDamage(group, damage);

            // The base has listed the group before, and nothing of the library destroys one while a target has no cursor.
            if (group.Decision.Outcome is BackupGroupCopyOutcome.NotFound)
            {
                damage.Add(RepoGroupDamage.ForMissingGroup(new FileId(fileGuid)));
                isLeftOut = true;
            }

            if (damage.Count > count)
                filesWithDamage.Add(fileGuid);

            if (isLeftOut)
                filesLeftOut++;
        }

        // As an apply does it: an attempt that ends earlier says nothing of what it found, since the next one finds it again.
        void ReportDamage()
        {
            foreach (var group in empty)
            {
                // What an add left that could neither move its main file into the group nor remove the group again (see IsOfFailedAdd) is no damage. To an apply
                // the change set says so. Here it is the journal, which has the deletion for as long as no run has reported it and moved the group.
                var fileGuid = group.File.FileGuid;

                if (!journal.UnreportedDeletions.Contains(fileGuid) && !journal.Unresolved.Contains(fileGuid) &&
                    RepoGroups.GetState(_owner.Layout, fileGuid) is RepoGroupState.Live && FindDamage(group, damage))
                {
                    filesLeftOut++;
                }
            }

            _work.SetFilesLeftOut(_cursor.ChainId, _cursor.AsOf.Run, filesLeftOut);

            foreach (var found in damage)
                _owner.EnqueueGroupDamage(found);
        }
    }

    // Puts the markers that the chain does not have, and returns whether there were any. One that an earlier attempt left stays, whatever has become of its file: a
    // change set after the base says so, and ends it.
    private async ValueTask<bool> PutMarkersAsync(List<Guid> toMark, HashSet<Guid> marked)
    {
        bool isUsed = false;

        foreach (var fileGuid in toMark)
        {
            if (!marked.Add(fileGuid))
                continue;

            isUsed = true;
            await _writer.PutOrRepeatAsync(BackupChainLayout.GetIndeterminateKey(fileGuid), NoContent, _cancellationToken).ConfigureAwait(false);
        }

        return isUsed;
    }

    // The groups that the chain has, from one listing that is read in step with the walk of the repository. What the walk copies on the way comes before the
    // place where the listing stands.
    private sealed class ChainGroups : IAsyncDisposable
    {
        private readonly IAsyncEnumerator<BackupObjectInfo> _objects;
        private bool _isStarted;
        private bool _isEnded;

        public ChainGroups(BackupChainWriter writer, CancellationToken cancellationToken)
        {
            _objects = writer.ListAsync(BackupChainLayout.FilesDirectoryKey + "/", cancellationToken).GetAsyncEnumerator(cancellationToken);
        }

        // Returns the files that the chain has of a group. The groups are asked for in their order.
        public async ValueTask<List<RepoGroupFile>> ReadAsync(Guid fileGuid)
        {
            string prefix = BackupChainLayout.GetGroupKey(fileGuid) + "/";
            var held = new List<RepoGroupFile>();

            if (!_isStarted)
            {
                _isStarted = true;
                await MoveNextAsync().ConfigureAwait(false);
            }

            while (!_isEnded && _objects.Current is var info)
            {
                if (info.Key.StartsWith(prefix, StringComparison.Ordinal))
                    held.Add(new RepoGroupFile(info.Key[prefix.Length..], info.Length));
                else if (BackupKeyOrder.Compare(info.Key, prefix) > 0)
                    break;

                await MoveNextAsync().ConfigureAwait(false);
            }

            return held;
        }

        public ValueTask DisposeAsync() => _objects.DisposeAsync();

        private async ValueTask MoveNextAsync() => _isEnded = !await _objects.MoveNextAsync().ConfigureAwait(false);
    }
}
