namespace FulcrumFS.Backup;

/// <content>
/// The copying of the groups, and what is said of the entries that are left out, cannot be read or cannot be checked.
/// </content>
internal sealed partial class RestoreWriter
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(20);

    private readonly List<FileId> _missingFiles = [];
    private readonly List<FileId> _possiblyMissingFiles = [];
    private readonly List<RestoreFileProblem> _fileProblems = [];
    private readonly RepoGroupListing _listing = new();

    // Why the first object that was left out cannot be used.
    private BackupTargetException? _firstFailure;

    private static RestoreFileProblemKind GetProblemKind(RepoGroupDamageKind kind) => kind switch
    {
        RepoGroupDamageKind.DanglingAlias => RestoreFileProblemKind.DanglingAlias,
        RepoGroupDamageKind.MalformedAlias => RestoreFileProblemKind.MalformedAlias,
        RepoGroupDamageKind.DuplicateEntry => RestoreFileProblemKind.DuplicateEntry,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The value is not a kind of damage that a slot can hold."),
    };

    // Returns whether the chain holds groups, and their size, but for those that a trim has taken off its bytes already.
    private async Task<(bool HasGroups, long HeldBytes)> CopyGroupsAsync(
        RestoreSource source, RestoreEvaluator evaluator, RestoreResult result, CancellationToken cancellationToken)
    {
        var lostFiles = new RestoreLostFileWriter(_layout.Journal, AccessWait);

        if (StepHook is { } hook)
            lostFiles.PlacedHook = name => hook(RestoreStep.LostFilePlaced, name);

        IAbsoluteDirectoryPath? openShard = null;
        var unreadableGroups = new List<(FileId FileId, bool IsIndeterminate, List<BackupObjectInfo> Objects)>();
        bool hasGroups = false;
        long heldBytes = 0;
        long filesToRestore = 0;

        await foreach (var file in evaluator.EvaluateAsync(source.WalkGroupsAsync(cancellationToken)).ConfigureAwait(false))
        {
            var fileGuid = file.FileGuid;

            // An entry that no backup puts is not among the bytes that the chain records, and would stand for one that is lost.
            if (file.IsInChain && !_trimmedFiles.Contains(fileGuid))
            {
                var knownObjects = source.GroupObjects.FindAll(BackupChainBytes.Counts);
                hasGroups |= knownObjects.Count > 0;
                heldBytes += knownObjects.Sum(o => o.Length);
            }

            if (file.Outcome is RestoreOutcome.LeftOut)
            {
                if (file.IsInChain)
                    result.LeftOutFiles++;
                else if (file.IsLossPossible)
                    _possiblyMissingFiles.Add(new FileId(fileGuid));

                continue;
            }

            // A base puts the marker before it copies the group, so there need not have been one.
            if (file.IsMarkerOnly)
                continue;

            // Most likely it was trimmed, and nothing but the sizes would tell a loss, which are not always compared.
            if (!file.IsInChain && _filesOfTrimmedRuns.Contains(fileGuid))
            {
                _possiblyMissingFiles.Add(new FileId(fileGuid));
                continue;
            }

            filesToRestore++;

            // The chain has lost the group. Nothing can be made of it, a line in a lost file included.
            if (!file.IsInChain)
            {
                _missingFiles.Add(new FileId(fileGuid));
                continue;
            }

            var fileId = new FileId(fileGuid);
            bool isIndeterminate = file.Outcome is RestoreOutcome.Indeterminate;

            if (!await TryAddGroupAsync(fileId, isIndeterminate, source.GroupObjects, isRetry: false).ConfigureAwait(false))
                unreadableGroups.Add((fileId, isIndeterminate, [.. source.GroupObjects]));
        }

        // Whatever kept them from being read can be over by now.
        foreach (var (fileId, isIndeterminate, objects) in unreadableGroups)
            await TryAddGroupAsync(fileId, isIndeterminate, objects, isRetry: true).ConfigureAwait(false);

        if (unreadableGroups.Count > 0)
            SortByFile();

        lostFiles.Complete();

        if (filesToRestore > 0 && result.RestoredFiles is 0)
        {
            string message = $"Not one of the {filesToRestore} files that were to be restored from the backup chain '{_address}' could be: the main file of each is " +
                "gone from the chain, is damaged or cannot be read.";

            if (_firstFailure is not null)
                message += $" The first failure: {_firstFailure.Message}";

            throw new BackupTargetException(_firstFailure?.Kind ?? BackupTargetErrorKind.NotFound, message, _firstFailure);
        }

        FlushShard(openShard, next: null);
        DurableIO.FlushDirectory(_layout.FilesDirectory);

        return (hasGroups, heldBytes);

        // Returns false, and leaves nothing of the group, if a file of it cannot be read and this is not the retry.
        async Task<bool> TryAddGroupAsync(FileId fileId, bool isIndeterminate, List<BackupObjectInfo> objects, bool isRetry)
        {
            var groupDirectory = _layout.GetGroupDirectory(fileId.Guid);
            StepHook?.Invoke(RestoreStep.GroupCopying, groupDirectory.PathExport);

            FlushShard(openShard, next: groupDirectory.ParentDirectory);
            openShard = groupDirectory.ParentDirectory;

            var copiedGroup = await TryCopyGroupAsync(source, fileId, objects, groupDirectory, isIndeterminate, isRetry, cancellationToken).ConfigureAwait(false);

            if (copiedGroup is not { } group)
                return false;

            if (isIndeterminate && group.IsRestored)
                lostFiles.Add(fileId.Guid);

            result.RestoredBytes += group.Bytes;
            result.FilesWithoutChecksum += group.FilesWithoutChecksum;

            if (group.HasMainFile)
            {
                result.RestoredFiles++;
                result.IndeterminateFiles += isIndeterminate ? 1 : 0;
            }
            else
            {
                _missingFiles.Add(fileId);
            }

            return true;
        }
    }

    // Puts what was said of the groups that were copied last where the order of the files has it.
    private void SortByFile()
    {
        _missingFiles.Sort((x, y) => BackupFileOrder.Compare(x.Guid, y.Guid));

        // The order of the problems of one file stays as it is.
        RestoreFileProblem[] problems = [.. _fileProblems.OrderBy(p => p.FileId.Guid, Comparer<Guid>.Create(BackupFileOrder.Compare))];
        _fileProblems.Clear();
        _fileProblems.AddRange(problems);
    }

    // Flushes the two directories that groups are filed in once the walk, which has the order of their names, has left them for good.
    private static void FlushShard(IAbsoluteDirectoryPath? shard, IAbsoluteDirectoryPath? next)
    {
        if (shard is null || shard.Equals(next))
            return;

        DurableIO.FlushDirectory(shard);

        if (!shard.ParentDirectory!.Equals(next?.ParentDirectory))
            DurableIO.FlushDirectory(shard.ParentDirectory);
    }

    // Copies a group. Returns null, and leaves nothing of the group and of what was said of it, if a file of it cannot be read and this is not the retry. What
    // each entry comes to:
    //
    // - A main file, a data file, an alias and a delete marker of a variant are copied. A second main file, an alias that cannot be read and one whose source is
    //   not there are what the chain has, so they are copied as well, and said.
    // - A rebase marker of format version 2 means nothing any more and is left out.
    // - A name that is not known is left out and said. The whole-file delete marker is one of these: with it the repository would take the file for deleted, and
    //   its first run would remove the group without a question.
    // - An entry whose content is damaged or cannot be read is left out and said, and nothing else is read in its place: no other main file, and no older
    //   generation of its variant.
    //
    // Checksum markers are not written: nothing in a repository reads or removes them, so one would outlive its variant.
    private async Task<CopiedGroup?> TryCopyGroupAsync(
        RestoreSource source, FileId fileId, List<BackupObjectInfo> objects, IAbsoluteDirectoryPath groupDirectory, bool isIndeterminate, bool isRetry,
        CancellationToken cancellationToken)
    {
        int problemsBefore = _fileProblems.Count;
        var held = new List<RepoGroupEntry>();
        var copied = new List<(RepoGroupEntry Entry, BackupObjectInfo Info)>();

        groupDirectory.Create();

        foreach (var groupObject in objects)
        {
            string name = RestoreSource.GetEntryName(groupObject);
            var entry = RepoGroupEntry.Parse(name);

            if (entry.Kind is RepoGroupEntryKind.RebaseMarker)
                continue;

            if (entry.Kind is RepoGroupEntryKind.Other)
            {
                AddUnknownEntry(fileId, name);
                continue;
            }

            held.Add(entry);

            var copy = await CopyFileAsync(source, groupObject.Key, groupDirectory.CombineFile(name, PathOptions.None), isRetry, cancellationToken)
                .ConfigureAwait(false);

            if (copy.Info is { } info)
            {
                copied.Add((entry, info));

                if (info.HasUnclearChecksum)
                {
                    _fileProblems.Add(new(
                        RestoreFileProblemKind.UnclearChecksum, fileId, entry.VariantId, name,
                        $"The object '{groupObject.Key}' of the backup chain '{_address}' has more than one checksum, so its content was not checked."));
                }
            }
            else if (!isRetry && copy.Failure!.Kind is not BackupTargetErrorKind.Mismatch)
            {
                _fileProblems.RemoveRange(problemsBefore, _fileProblems.Count - problemsBefore);
                Retry(() => groupDirectory.Delete(recursive: true));
                return null;
            }
            else
            {
                AddFailure(fileId, entry, groupObject.Key, copy.Failure!);
            }
        }

        AddDuplicatesAndMalformedAliases(fileId, held);

        var leftOut = held.Where(e => !copied.Exists(c => c.Entry.Name == e.Name)).ToList();
        bool isMainFileLeftOut = leftOut.Exists(e => e.Kind is RepoGroupEntryKind.Main);

        if (isMainFileLeftOut)
        {
            foreach (var (entry, _) in copied.Where(c => c.Entry.Kind is RepoGroupEntryKind.Main))
                Retry(() => groupDirectory.CombineFile(entry.Name, PathOptions.None).Delete());

            copied.RemoveAll(c => c.Entry.Kind is RepoGroupEntryKind.Main);
        }

        // A run deletes the rest of an indeterminate group that has no main file without a question, and here the damaged one can still be got out of the chain.
        if (copied.Count is 0 || (isIndeterminate && isMainFileLeftOut))
        {
            Retry(() => groupDirectory.Delete(recursive: true));
            return default(CopiedGroup);
        }

        RetireVariants(groupDirectory, held, leftOut, copied.ConvertAll(c => c.Entry));
        AddDanglingAliases(fileId, copied.ConvertAll(c => c.Entry));
        DurableIO.FlushDirectory(groupDirectory);

        return new CopiedGroup(
            IsRestored: true,
            HasMainFile: copied.Exists(c => c.Entry.Kind is RepoGroupEntryKind.Main),
            Bytes: copied.Sum(c => c.Info.Length),
            FilesWithoutChecksum: copied.Count(c => c.Info.Crc32C is null && c.Entry.Kind is RepoGroupEntryKind.Main or RepoGroupEntryKind.Data));
    }

    // Writes the delete marker of a variant whose newest generation was left out, if there is another entry of the variant, such as an older generation that an
    // alias names. That entry would be read as the variant otherwise.
    private static void RetireVariants(
        IAbsoluteDirectoryPath groupDirectory, List<RepoGroupEntry> held, List<RepoGroupEntry> leftOut, List<RepoGroupEntry> copied)
    {
        foreach (var variant in leftOut.Where(e => e.VariantId is not null).GroupBy(e => e.VariantId!))
        {
            int newest = held.Where(e => e.VariantId == variant.Key).Max(e => e.Generation);
            var others = copied.FindAll(e => e.VariantId == variant.Key);

            if (others.Count is 0 || !variant.Any(e => e.Generation == newest) ||
                others.Exists(e => e.Generation == newest && e.Kind is RepoGroupEntryKind.DeleteMarker))
            {
                continue;
            }

            var marker = groupDirectory.CombineFile(RepoGroupEntryName.DeleteMarker(variant.Key, newest), PathOptions.None);
            using var stream = marker.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 0);
            DurableIO.FlushFile(stream);
        }
    }

    // Copies and flushes a file of a group. Nothing of the file is left if it cannot be read or its content is not what the target says it is.
    private async Task<RestoreCopy> CopyFileAsync(RestoreSource source, string key, IAbsoluteFilePath file, bool isRetry, CancellationToken cancellationToken)
    {
        RestoreCopy copy;
        var stream = file.OpenAsyncStream(FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 0);

        await using (stream.ConfigureAwait(false))
        {
            copy = await source.CopyAsync(key, stream, isRetry, cancellationToken).ConfigureAwait(false);

            if (copy.Info is not null)
            {
                StepHook?.Invoke(RestoreStep.FileWritten, key);
                DurableIO.FlushFile(stream);
            }
        }

        if (copy.Info is null)
            Retry(() => file.Delete());

        return copy;
    }

    private void AddFailure(FileId fileId, RepoGroupEntry entry, string key, BackupTargetException failure)
    {
        _firstFailure ??= failure;

        _fileProblems.Add(failure.Kind is BackupTargetErrorKind.Mismatch
            ? new(RestoreFileProblemKind.DamagedContent, fileId, entry.VariantId, entry.Name, failure.Message)
            : new(
                RestoreFileProblemKind.UnreadableContent, fileId, entry.VariantId, entry.Name,
                $"The object '{key}' of the backup chain '{_address}' could not be read, although the rest of the chain can be. {failure.Message}"));
    }

    private void AddUnknownEntry(FileId fileId, string name)
    {
        var problem = name.Equals(RepoLayout.DeletedMarkerName, StringComparison.OrdinalIgnoreCase)
            ? new RestoreFileProblem(
                RestoreFileProblemKind.DeletionMarker, fileId, null, name,
                $"The group of file ID '{fileId}' in the backup chain has the marker '{name}' of a deleted file, which was not restored.")
            : new RestoreFileProblem(
                RestoreFileProblemKind.UnknownEntry, fileId, null, name,
                $"The group of file ID '{fileId}' in the backup chain has the entry '{name}', which has no known meaning and was not restored.");

        _fileProblems.Add(problem);
    }

    // What the repository would find wrong with the group is looked for in two steps. An apply that did not finish can leave a variant with two entries or an
    // alias without its source, which the next apply would have repaired.
    //
    // Two entries for one thing are looked for in what the chain holds: with one of them left out, what was copied does not show them.
    private void AddDuplicatesAndMalformedAliases(FileId fileId, List<RepoGroupEntry> held)
    {
        LoadListing(fileId, held);
        AddDamage(fileId, RepoGroupDamage.FromSlot(fileId, null, _listing.GetMainSlot()));

        for (int i = 0; i < _listing.Count; i++)
        {
            var entry = _listing[i];

            // Said for each, whether or not it is the entry that its variant is read by.
            if (entry.Kind is RepoGroupEntryKind.MalformedAlias)
                AddDamage(fileId, new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, fileId, entry.VariantId, entry.Name));

            if (_listing.IsFirstOfItsVariant(i) && _listing.GetSlot(entry.VariantId!) is { Kind: RepoVariantSlotKind.Duplicate } slot)
                AddDamage(fileId, RepoGroupDamage.FromSlot(fileId, entry.VariantId, slot));
        }
    }

    // An alias without its source is looked for in what was copied: the source can have been left out.
    private void AddDanglingAliases(FileId fileId, List<RepoGroupEntry> copied)
    {
        LoadListing(fileId, copied);

        for (int i = 0; i < _listing.Count; i++)
        {
            if (_listing.IsFirstOfItsVariant(i) && _listing.GetSlot(_listing[i].VariantId!) is { Kind: RepoVariantSlotKind.DanglingAlias } slot)
                AddDamage(fileId, RepoGroupDamage.FromSlot(fileId, _listing[i].VariantId, slot));
        }
    }

    // The names alone decide what the slots hold.
    private void LoadListing(FileId fileId, List<RepoGroupEntry> entries) => _listing.Load(fileId.Guid, entries.ConvertAll(e => new RepoGroupFile(e.Name, 0)));

    private void AddDamage(FileId fileId, RepoGroupDamage? found)
    {
        if (found is { } damage)
            _fileProblems.Add(new(GetProblemKind(damage.Kind), fileId, damage.VariantId, damage.EntryName, damage.Message, damage.OtherEntryName));
    }

    // Deletes something of the destination that somebody can have open for a moment, such as a virus scanner.
    private void Retry(Action delete)
    {
        var retry = RetryTimer.Start(AccessWait, RetryDelay);

        while (true)
        {
            try
            {
                delete();
                return;
            }
            catch (IOException)
            {
                if (!retry.TryWait(CancellationToken.None))
                    throw;
            }
        }
    }

    // What became of a group. Not restored are one of which nothing could be copied, and an indeterminate one whose main file was left out.
    private record struct CopiedGroup(bool IsRestored, bool HasMainFile, long Bytes, int FilesWithoutChecksum);
}
