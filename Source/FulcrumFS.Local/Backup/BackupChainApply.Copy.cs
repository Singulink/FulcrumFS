namespace FulcrumFS.Backup;

/// <content>
/// The plan of the apply of a change set, the copying of its groups in batches, and the manifest that is written on the way.
/// </content>
internal sealed partial class BackupChainApply
{
    // How often a group is listed and decided again because a file of it went while it was copied. Each time takes an operation on the file in that moment.
    private const int MaxRounds = 16;

    private static readonly TimeSpan SourceRetryDelay = TimeSpan.FromMilliseconds(20);

    private static readonly BackupContent NoContent = BackupContent.FromBytes([]);

    private readonly BackupGroupListing _source = new();
    private readonly BackupGroupListing _chain = new();

    // Returns the plan to go by: the one that is there if an interrupted apply of the same change set left it complete, or a new one, which is committed.
    private async ValueTask<(IAbsoluteFilePath Plan, bool IsResumed)> GetPlanAsync(BackupWorkFiles files, ChangeSetHeader header)
    {
        string key = BackupChainLayout.GetPlanKey(header.Reference.Run);
        var condition = BackupCondition.MustNotExist;

        if (await files.TryDownloadAsync(_writer, key, _cancellationToken).ConfigureAwait(false) is { } found)
        {
            condition = BackupCondition.MustMatch(found.Tag);

            if (CheckPlan(found.File, header.Reference.Run, header))
            {
                if (await TryAddTrimmedGroupsAsync(files, header, found.File).ConfigureAwait(false) is not { } completed)
                    return (found.File, true);

                return (await CommitPlanAsync(completed).ConfigureAwait(false), true);
            }
        }

        return (await CommitPlanAsync(await MakePlanAsync(files, header).ConfigureAwait(false)).ConfigureAwait(false), false);

        async ValueTask<IAbsoluteFilePath> CommitPlanAsync(IAbsoluteFilePath plan)
        {
            if (await CommitAsync(files, key, plan, condition).ConfigureAwait(false) is not { } there)
                return plan;

            return CheckPlan(there, header.Reference.Run, header)
                ? there
                : throw new BackupTargetException(BackupTargetErrorKind.Conflict, $"Another writer has put '{key}' to the chain while this one held it.");
        }
    }

    // A trim that came between two attempts of an apply can have deleted groups that the chain had when the plan was made: those of files whose deletion an earlier run has
    // reported as well. If such a group is still in the repository it is copied again, and from then on only an add says that it was not there in the runs before this one.
    // So the plan gets one before anything is copied, as a plan has it that is made after a trim. What the plan says of the bytes stays: a trim has left the group among
    // those of the chain. Returns null if there is no such group.
    //
    // A group that the chain has lost in the meantime gets no add. It was there in the runs before this one, and a restore to one of them would leave it out without a word.
    private async ValueTask<IAbsoluteFilePath?> TryAddTrimmedGroupsAsync(BackupWorkFiles files, ChangeSetHeader header, IAbsoluteFilePath plan)
    {
        if (_info.File.TrimmedThrough is null || !_rules.IsRecordedAsAdded(ChangeSetLineKind.Deleted, isHeldByChain: false, isMarked: false))
            return null;

        var trimmed = new Dictionary<Guid, long>();
        Guid? added = null;

        foreach (var line in ReadPlan(plan))
        {
            if (line.Kind is ManifestLineKind.Added)
                added = line.FileGuid;

            if (line.Kind is not ManifestLineKind.Deleted || line.FileGuid == added || _filesOfTrim.Contains(line.FileGuid))
                continue;

            var held = await ListChainGroupAsync(line.FileGuid).ConfigureAwait(false);

            if (held.Exists(f => RepoGroupEntry.Parse(f.Name).Kind is RepoGroupEntryKind.Main))
                continue;

            var decision = await DecideAsync(new BackupChangedFile(line.FileGuid, ChangeSetLineKind.Deleted, null)).ConfigureAwait(false);

            if (IsInRepository(decision) && !decision.IsHeldByChain)
                trimmed.Add(line.FileGuid, decision.ChainBytes);
        }

        if (trimmed.Count > 0)
        {
            var deleted = FindDeletionsOfTrimmedRuns(trimmed);

            foreach (var fileGuid in trimmed.Keys.Where(f => !deleted.Contains(f)).ToList())
                trimmed.Remove(fileGuid);
        }

        if (trimmed.Count is 0)
            return null;

        var stream = files.Create(out var completed);

        await using (stream.ConfigureAwait(false))
        {
            using var planStream = BackupWorkFiles.OpenRead(plan);
            using var reader = ManifestReader.Open(planStream, isPlan: true);
            using var writer = new ManifestWriter(stream, GetManifestHeader(header), isPlan: true);

            while (reader.TryRead(out var line))
            {
                if (line.Kind is ManifestLineKind.Deleted && trimmed.TryGetValue(line.FileGuid, out long bytes))
                    writer.Write(ManifestLine.Added(header.Reference.Run, line.FileGuid, bytes));

                writer.Write(line);
            }

            writer.Complete(reader.BytesBefore);
        }

        return completed;
    }

    // Which of some files, whose groups are in the retained directory, were reported as deleted by a run that the chain is trimmed through. The repository says so itself: it
    // keeps the change set of a run for as long as one of the groups that were deleted in it is in that directory. Only for a group that could not be moved there at first
    // it can be gone, and the file then counts as not reported.
    private HashSet<Guid> FindDeletionsOfTrimmedRuns(Dictionary<Guid, long> candidates)
    {
        var deleted = new HashSet<Guid>();

        foreach (var file in _owner.Layout.Backup.ChangesDirectory.GetChildFiles())
        {
            if (!BackupRunFileName.TryParse(file.Name, out var name) || name.Kind is not BackupRunFileKind.ChangeSet || name.Run > _info.File.TrimmedThrough!.Value.Run)
                continue;

            try
            {
                // Nothing counts of one that is damaged, which shows only at its end.
                deleted.UnionWith(BackupChangedFile.ReadAll(file)
                    .Where(f => f.Kind is ChangeSetLineKind.Deleted && candidates.ContainsKey(f.FileGuid)).Select(f => f.FileGuid).ToList());
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
            {
                // The last is one that cannot be read, or that a reclaim has deleted since the listing, with its groups. Nothing else of the apply needs it, so it does
                // not stop the target.
            }

            if (deleted.Count == candidates.Count)
                break;
        }

        return deleted;
    }

    private static IEnumerable<ManifestLine> ReadPlan(IAbsoluteFilePath plan)
    {
        using var stream = BackupWorkFiles.OpenRead(plan);
        using var reader = ManifestReader.Open(stream, isPlan: true);

        while (reader.TryRead(out var line))
            yield return line;
    }

    // Says what each group of the change set is to get, without copying anything. Its byte line has the size that all of them have in the chain now, which nothing
    // can tell any more once an apply that was interrupted has copied a part of them.
    private async ValueTask<IAbsoluteFilePath> MakePlanAsync(BackupWorkFiles files, ChangeSetHeader header)
    {
        var marked = await ListMarkersAsync().ConfigureAwait(false);
        long run = header.Reference.Run;
        long bytesBefore = 0;

        var stream = files.Create(out var plan);

        await using (stream.ConfigureAwait(false))
        {
            using var writer = new ManifestWriter(stream, GetManifestHeader(header), isPlan: true);

            foreach (var file in BackupChangedFile.ReadAll(GetChangeSetFile(run)))
            {
                if (IsLeftToTrim(file))
                    continue;

                var decision = await DecideAsync(file).ConfigureAwait(false);
                bytesBefore += decision.ChainBytes - decision.BytesAdded + decision.BytesRemoved;

                bool isMarked = marked.Contains(file.FileGuid);

                // The group of a deleted file can be gone from the repository after an earlier attempt. That the chain holds it is then all that matters. If it
                // does not, a marker still says that the file was there, and without one its add is taken to have been rolled back. A file of which only a variant
                // changed is old, and has no record.
                if (file.Kind is not { } kind || !(IsInRepository(decision) || (kind is ChangeSetLineKind.Deleted && (decision.IsHeldByChain || isMarked))))
                    continue;

                if (IsInRepository(decision) && _rules.IsRecordedAsAdded(kind, decision.IsHeldByChain, isMarked))
                    writer.Write(ManifestLine.Added(run, file.FileGuid, decision.ChainBytes));

                if (kind is ChangeSetLineKind.Deleted)
                    writer.Write(ManifestLine.Deleted(run, file.FileGuid, decision.ChainBytes));

                // A report that the file is there or is deleted ends that it was indeterminate, as its resolution does.
                if (kind is ChangeSetLineKind.Resolved || (kind is not ChangeSetLineKind.Indeterminate && isMarked))
                    writer.Write(ManifestLine.Resolved(run, file.FileGuid));
            }

            writer.Complete(bytesBefore);
        }

        return plan;
    }

    private async ValueTask<HashSet<Guid>> ListMarkersAsync()
    {
        const string Prefix = BackupChainLayout.IndeterminateDirectoryKey + "/";
        var marked = new HashSet<Guid>();

        await foreach (var info in _writer.ListAsync(Prefix, _cancellationToken).ConfigureAwait(false))
        {
            if (BackupText.TryParseFileId(info.Key.AsSpan(Prefix.Length), out var fileGuid))
                marked.Add(fileGuid);
        }

        return marked;
    }

    // Copies the groups of the change set, puts the markers of its indeterminate files, which the commit of the manifest flushes, and returns the manifest. Its
    // records are those of the plan, with the sizes that the groups came to have.
    private async ValueTask<IAbsoluteFilePath> CopyAsync(BackupWorkFiles files, ChangeSetHeader header, IAbsoluteFilePath plan, bool isResumed)
    {
        var indeterminate = new List<Guid>();
        var batch = new List<GroupCopy>();
        var damage = new List<RepoGroupDamage>();
        long batchBytes = 0;
        long bytesAfter = 0;
        long filesLeftOut = 0;

        // Whether the size that a group had at the plan may have been subtracted by a trim since, which then did not know that the plan has counted it.
        bool mustCountAnew = false;

        var stream = files.Create(out var manifest);

        await using (stream.ConfigureAwait(false))
        {
            using var writer = new ManifestWriter(stream, GetManifestHeader(header));

            var planStream = BackupWorkFiles.OpenRead(plan);
            await using var disposePlanStream = planStream.ConfigureAwait(false);
            using var planReader = ManifestReader.Open(planStream, isPlan: true);
            bool hasRecord = planReader.TryRead(out var record);

            foreach (var file in BackupChangedFile.ReadAll(GetChangeSetFile(header.Reference.Run)))
            {
                List<ManifestLine>? records = null;

                while (hasRecord && record.FileGuid == file.FileGuid)
                {
                    (records ??= []).Add(record);
                    hasRecord = planReader.TryRead(out record);
                }

                // Also where the plan has records of it, whose trim came later: it has left the size in the bytes of the chain, and that the group counts for nothing
                // here takes it off.
                if (IsLeftToTrim(file))
                {
                    mustCountAnew |= isResumed && file.Kind is null;
                    continue;
                }

                var decision = await DecideAsync(file).ConfigureAwait(false);

                // At the plan the group was left to a trim, which has come to its end since. Without a record it would stay in the chain for good.
                if (file.Kind is ChangeSetLineKind.Deleted && records is null && IsInRepository(decision))
                    continue;

                // The plan has no record of a file of which only variants changed.
                mustCountAnew |= isResumed && file.Kind is null && !decision.IsHeldByChain && !IsLive(file.FileGuid);

                batch.Add(new GroupCopy(file, records ?? [], decision));
                batchBytes += decision.BytesAdded;

                if (batch.Count >= _work.MaxBatchGroups || batchBytes >= _work.MaxBatchBytes)
                {
                    await CopyBatchAsync().ConfigureAwait(false);
                    batchBytes = 0;
                }
            }

            await CopyBatchAsync().ConfigureAwait(false);

            if (hasRecord)
                throw new InvalidDataException($"The plan of run {header.Reference.Run} names the file '{record.FileGuid}', which its change set does not.");

            // Both are the sizes of every group of the change set, so it makes no difference which attempt has copied what.
            writer.Complete(mustCountAnew ? await CountBytesAsync().ConfigureAwait(false) - _info.File.Bytes : bytesAfter - planReader.BytesBefore);

            async ValueTask CopyBatchAsync()
            {
                await this.CopyBatchAsync(batch).ConfigureAwait(false);

                foreach (var group in batch)
                {
                    bytesAfter += group.Decision.ChainBytes;

                    if (FindDamage(group, damage))
                        filesLeftOut++;

                    bool isThere = IsInRepository(group.Decision) || group.Decision.IsHeldByChain;

                    if (!isThere && !group.IsMarkedDeletion)
                        continue;

                    // The chain did not get a group that has gone since the plan was made, so nothing says that it did. By an A a restore to an earlier run would leave
                    // the file out, where the deletion alone says that it is missing.
                    foreach (var line in group.Records.Where(r => isThere || r.Kind is not ManifestLineKind.Added))
                        writer.Write(line.WithBytes(group.Decision.ChainBytes));

                    if (group.File.Kind is ChangeSetLineKind.Indeterminate)
                        indeterminate.Add(group.File.FileGuid);
                }

                batch.Clear();
            }
        }

        foreach (var fileGuid in indeterminate)
            await _writer.PutOrRepeatAsync(BackupChainLayout.GetIndeterminateKey(fileGuid), NoContent, _cancellationToken).ConfigureAwait(false);

        // Before the commit, whose answer can be lost. A further attempt takes the place of this one. An attempt that ends earlier says nothing of what it found:
        // the next one finds it again, and a target that fails for long would have it reported by each run.
        _work.SetFilesLeftOut(_cursor.ChainId, header.Reference.Run, filesLeftOut);

        foreach (var found in damage)
            _owner.EnqueueGroupDamage(found);

        return manifest;
    }

    // Whether the group of a file is left to the trim that has still to delete it. Nothing but another report of its deletion, or of a change before that, can name it.
    private bool IsLeftToTrim(BackupChangedFile file) => file.Kind is null or ChangeSetLineKind.Deleted && _filesOfTrim.Contains(file.FileGuid);

    private bool IsLive(Guid fileGuid) => RepoGroups.GetState(_owner.Layout, fileGuid) is RepoGroupState.Live;

    // The bytes of the chain from a listing of all its groups, as a base counts them, without those that a trim has still to delete.
    private async ValueTask<long> CountBytesAsync()
    {
        long bytes = 0;
        var source = new RestoreSource(_writer, _info.Address);

        await foreach (var fileGuid in source.WalkGroupsAsync(_cancellationToken).ConfigureAwait(false))
        {
            if (!_filesOfTrim.Contains(fileGuid))
                bytes += source.GroupObjects.Where(BackupChainBytes.Counts).Sum(o => o.Length);
        }

        return bytes;
    }

    // Makes the copies of some groups, stage by stage over all of them, with a flush after each stage that did something. A group of which a source file has
    // gone since it was listed takes no part in a later stage: it is listed and decided again once the others are through.
    private async ValueTask CopyBatchAsync(IReadOnlyList<GroupCopy> batch)
    {
        var groups = batch;

        for (int round = 1; ; round++)
        {
            foreach (var stage in Enum.GetValues<BackupGroupCopyStage>())
            {
                if (await MakeStageAsync(groups, stage).ConfigureAwait(false))
                    await _writer.FlushAsync(_cancellationToken).ConfigureAwait(false);
            }

            groups = [.. groups.Where(g => g.HasSourceChanged)];

            if (groups.Count is 0)
                return;

            if (round is MaxRounds)
                throw CreateNeverSteadyException(groups[0].File);

            foreach (var group in groups)
            {
                group.Decision = await DecideAsync(group.File).ConfigureAwait(false);
                group.HasSourceChanged = false;
            }
        }
    }

    // Returns whether anything was put or deleted, or may have been.
    private async ValueTask<bool> MakeStageAsync(IReadOnlyList<GroupCopy> groups, BackupGroupCopyStage stage)
    {
        bool isUsed = false;
        var deleted = new List<string>();

        foreach (var group in groups)
        {
            foreach (var operation in group.Decision.Operations)
            {
                if (group.HasSourceChanged)
                    break;

                if (operation.Stage != stage)
                    continue;

                isUsed = true;
                string key = $"{BackupChainLayout.GetGroupKey(group.File.FileGuid)}/{operation.Name}";

                if (operation.IsPut)
                    group.HasSourceChanged = !await TryPutAsync(group.Decision, operation, key).ConfigureAwait(false);
                else
                    deleted.Add(key);
            }
        }

        await _writer.DeleteAllAsync(deleted, _cancellationToken).ConfigureAwait(false);
        return isUsed;
    }

    // Returns false if the source file has gone since the group was listed.
    private async ValueTask<bool> TryPutAsync(BackupGroupCopyPlan decision, BackupGroupOperation operation, string key)
    {
        var content = operation.IsFromSource
            ? new BackupContent(operation.Length, null, token => OpenSourceAsync(decision, operation, token))
            : NoContent;

        try
        {
            await _writer.PutOrRepeatAsync(key, content, _cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SourceChangedException)
        {
            return false;
        }
    }

    // Something else can have the file open without sharing it, which is waited for no longer than for the access to the repository.
    private async ValueTask<Stream> OpenSourceAsync(BackupGroupCopyPlan decision, BackupGroupOperation operation, CancellationToken cancellationToken)
    {
        var retry = RetryTimer.Start(_owner.AccessWait, SourceRetryDelay);

        while (true)
        {
            try
            {
                return decision.TryOpenSource(_owner.Layout, operation) ?? throw new SourceChangedException();
            }
            catch (IOException)
            {
                if (!await retry.TryWaitAsync(cancellationToken).ConfigureAwait(false))
                    throw;
            }
        }
    }

    // Lists the group in the repository, under the file's lock, and in the chain, and decides what the chain is to get.
    private async ValueTask<BackupGroupCopyPlan> DecideAsync(BackupChangedFile file)
    {
        var place = await _source.ReadSourceAsync(_owner, file.FileGuid, _owner.AccessWait, _cancellationToken).ConfigureAwait(false);
        var held = _rules.CanBeHeld(file, place) ? await ListChainGroupAsync(file.FileGuid).ConfigureAwait(false) : [];
        var decision = await DecideAsync(file, held).ConfigureAwait(false);

        // A changed variant brings no group to the chain whose file is deleted. Either its deletion was reported before, and a trim has removed the group: it would be there
        // without a record, and stay for good. Or a later run reports it, and brings the group with an add. A group that has been stuck in the files directory for a whole
        // retention, and could not be given its delete marker either, still looks live here, and can come back in that way.
        bool isOfDeletedFile = file is { Kind: null, VariantIds: not null } && decision.Outcome is BackupGroupCopyOutcome.Copy && !decision.IsHeldByChain &&
            !IsLive(file.FileGuid);

        return isOfDeletedFile ? decision.WithoutCopy() : decision;
    }

    // Decides by the last listing of the group in the repository and what the chain holds of it. A group of which a file has gone while it was compared is listed
    // again, on both sides.
    private async ValueTask<BackupGroupCopyPlan> DecideAsync(BackupChangedFile file, List<RepoGroupFile> held)
    {
        string prefix = BackupChainLayout.GetGroupKey(file.FileGuid) + "/";

        for (int round = 1; ; round++)
        {
            _chain.Load(file.FileGuid, held);
            var plan = BackupGroupCopyPlan.Create(_source, _chain, file.VariantIds);

            if (!_rules.IsCopied(file, plan.IsHeldByChain))
                return plan.WithoutCopy();

            if (plan.FilesToCompare.Count is 0)
                return plan;

            if (await FindSameFilesAsync(plan, prefix).ConfigureAwait(false) is { } sameFiles)
                return BackupGroupCopyPlan.Create(_source, _chain, file.VariantIds, sameFiles);

            if (round is MaxRounds)
                throw CreateNeverSteadyException(file);

            await _source.ReadSourceAsync(_owner, file.FileGuid, _owner.AccessWait, _cancellationToken).ConfigureAwait(false);
            held = await ListChainGroupAsync(file.FileGuid).ConfigureAwait(false);
        }
    }

    private async ValueTask<List<RepoGroupFile>> ListChainGroupAsync(Guid fileGuid)
    {
        string prefix = BackupChainLayout.GetGroupKey(fileGuid) + "/";
        var held = new List<RepoGroupFile>();

        await foreach (var info in _writer.ListAsync(prefix, _cancellationToken).ConfigureAwait(false))
            held.Add(new RepoGroupFile(info.Key[prefix.Length..], info.Length));

        return held;
    }

    private static IOException CreateNeverSteadyException(BackupChangedFile file)
    {
        return new IOException($"The files of the file ID '{file.FileGuid}' did not stay as they were for long enough to be copied.");
    }

    // Adds what is wrong with the group in the repository by its last decision, which is reported and does not stop the target. Returns whether the file was left
    // out for it, which a file is not that the chain was not to get.
    private bool FindDamage(GroupCopy group, List<RepoGroupDamage> found)
    {
        found.AddRange(group.Decision.Damage.Select(d => d.Kind is RepoGroupDamageKind.BackupMismatch ? d with { TargetId = _pass.TargetId } : d));
        var fileId = new FileId(group.File.FileGuid);

        switch (group.Decision.Outcome)
        {
            // A group is removed as a whole, so one without a main file is damaged whatever the change set says of the file. One whose main file is there and
            // has no key in a chain has that as its damage already.
            case BackupGroupCopyOutcome.NoMainFile when !IsOfFailedAdd(group):
                if (group.Decision.Damage.Count is 0)
                    found.Add(RepoGroupDamage.ForMissingMainFile(fileId));

                return _rules.IsCopied(group.File, group.Decision.IsHeldByChain);
            case BackupGroupCopyOutcome.NotFound when IsLost(group):
                found.Add(RepoGroupDamage.ForMissingGroup(fileId));
                return _rules.IsCopied(group.File, group.Decision.IsHeldByChain);
            default:
                return false;
        }
    }

    // Whether a group is what an add left that could neither move its main file into the group nor remove the group again. Its transaction then has a deletion of
    // the file, which nobody ever had. The main file is the first that an add brings, so a group with anything else in it is not from there.
    private bool IsOfFailedAdd(GroupCopy group)
    {
        return group.File.Kind is ChangeSetLineKind.Deleted && group.Decision is { IsSourceEmpty: true, IsHeldByChain: false } && !IsPlannedCopyMissing(group);
    }

    // Whether a group that is not in the repository should be there. Only a deletion that every target has got removes one, so that of a file of which a variant
    // changed can have gone by a later deletion, and that of a deleted file after an earlier attempt, or because its add was rolled back. But where the plan was
    // to bring a deleted file to the chain, the repository had it when this apply began, and has to keep it until the manifest is there. What the chain holds of
    // it by then can be a part.
    private bool IsLost(GroupCopy group) => group.File.Kind switch
    {
        null => false,
        ChangeSetLineKind.Deleted => IsPlannedCopyMissing(group),
        _ => true,
    };

    // Whether the plan says of a deleted file that the chain was to have more than it has, now that the repository has nothing to copy any more. The record that
    // brings a group, which is the add, or the deletion where that alone does, has the size that the group was to have. A deletion without an add in a chain of all
    // files says that the chain had the group at the plan. A trim can have removed it since, by an earlier report of the deletion, and once every target had that
    // one the repository can have destroyed it as well: nothing is missing then.
    private bool IsPlannedCopyMissing(GroupCopy group)
    {
        foreach (var record in group.Records)
        {
            // Whole if an attempt has copied it that was interrupted, before the repository has destroyed the group by an earlier report of the deletion. If that came
            // before the copy, nothing tells it from a loss. The sizes do not tell one that lacks only empty entries, such as an alias: that counts as whole.
            if (record.Kind is ManifestLineKind.Added)
                return !group.Decision.IsHeldByChain || record.Bytes != group.Decision.ChainBytes;

            if (record.Kind is ManifestLineKind.Deleted)
            {
                bool isCopyPlanned = _rules.IsCopyPlanned(record.Kind);

                return group.Decision.IsHeldByChain
                    ? isCopyPlanned && record.Bytes != group.Decision.ChainBytes
                    : isCopyPlanned || _info.File.TrimmedThrough is null;
            }
        }

        return false;
    }

    private static bool IsInRepository(BackupGroupCopyPlan decision) => decision.Outcome is BackupGroupCopyOutcome.UpToDate or BackupGroupCopyOutcome.Copy;

    // The copy of one group of a batch.
    private sealed class GroupCopy(BackupChangedFile file, IReadOnlyList<ManifestLine> records, BackupGroupCopyPlan decision)
    {
        public BackupChangedFile File { get; } = file;

        // What the plan of the apply says of the file.
        public IReadOnlyList<ManifestLine> Records { get; } = records;

        // Whether the plan of the apply has found a marker of the deleted file, which says that the file was there, whatever has become of its group.
        public bool IsMarkedDeletion => File.Kind is ChangeSetLineKind.Deleted && Records.Any(r => r.Kind is ManifestLineKind.Resolved);

        // The newest decision.
        public BackupGroupCopyPlan Decision { get; set; } = decision;

        public bool HasSourceChanged { get; set; }
    }

#pragma warning disable RCS1194 // Implement exception constructors

    // Goes from the opening of a source file through the target to the put that asked for it. A target hands on what the content throws.
    private sealed class SourceChangedException : Exception;
}
