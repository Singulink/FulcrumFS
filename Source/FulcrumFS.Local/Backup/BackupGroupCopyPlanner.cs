namespace FulcrumFS.Backup;

/// <summary>
/// Makes the <see cref="BackupGroupCopyPlan"/> of one group, which says what is decided and why. An instance is used once.
/// </summary>
internal sealed class BackupGroupCopyPlanner
{
    private readonly BackupGroupListing _source;
    private readonly BackupGroupListing _chain;
    private readonly IReadOnlyCollection<string>? _changedVariantIds;
    private readonly IReadOnlyCollection<string>? _sameFiles;

    // The data files of the source that a live variant is read from and is not read from in the chain.
    private readonly HashSet<string> _newlyRead = new(StringComparer.Ordinal);

    // The variants whose slot in the source holds damage.
    private readonly HashSet<string> _damagedVariants = new(StringComparer.Ordinal);
    private List<RepoGroupDamage>? _damage;

    // The data files and aliases that the chain holds in the end, and its entries that stay for a damaged variant, delete markers included.
    private readonly List<RepoGroupEntry> _held = [];
    private readonly HashSet<string> _heldNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _staying = new(StringComparer.Ordinal);

    // The delete markers that the chain holds in the end.
    private readonly HashSet<string> _markers = new(StringComparer.Ordinal);

    private readonly List<BackupGroupOperation> _operations = [];
    private long _bytesAdded;
    private long _bytesRemoved;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupGroupCopyPlanner"/> class with what <see cref="BackupGroupCopyPlan.Create"/> is given.
    /// </summary>
    public BackupGroupCopyPlanner(
        BackupGroupListing source, BackupGroupListing chain, IReadOnlyCollection<string>? changedVariantIds, IReadOnlyCollection<string>? sameFiles)
    {
        if (source.FileGuid != chain.FileGuid)
            throw new ArgumentException("The listings are of the groups of different files.", nameof(chain));

        _source = source;
        _chain = chain;
        _changedVariantIds = changedVariantIds;
        _sameFiles = sameFiles;
    }

    /// <summary>
    /// Makes the plan.
    /// </summary>
    public BackupGroupCopyPlan Create()
    {
        if (_source.Place is RepoGroupPlace.None)
            return CreatePlan(BackupGroupCopyOutcome.NotFound);

        if (_source.Entries.GetMainSlot().Kind is RepoVariantSlotKind.Missing || !HasKeyForMainFile())
            return CreatePlan(BackupGroupCopyOutcome.NoMainFile);

        FindDamage();
        FindMainFileMismatches();
        FindWhatIsNewlyRead();
        HoldWhatIsLive();
        HoldWhatStays();
        PutHeld();
        PlanMarkers();
        DeleteTheRest();

        // The stages in their order. The order within a stage means nothing to a target, and is by name so that a plan is the same each time.
        _operations.Sort(static (x, y) => x.Stage != y.Stage ? x.Stage.CompareTo(y.Stage) : string.CompareOrdinal(x.Name, y.Name));

        return CreatePlan(_operations.Count is 0 ? BackupGroupCopyOutcome.UpToDate : BackupGroupCopyOutcome.Copy);
    }

    // Whether a chain can hold the main file. Without it the group is not copied, and that is reported.
    private bool HasKeyForMainFile()
    {
        for (int i = 0; i < _source.Entries.Count; i++)
        {
            var entry = _source.Entries[i];

            if (entry.Kind is RepoGroupEntryKind.Main && !HasKey(entry.Name))
            {
                AddDamage(new(RepoGroupDamageKind.NoBackupKey, new FileId(_source.FileGuid), null, entry.Name));
                return false;
            }
        }

        return true;
    }

    // Every name that a repository gives has a key but one with an extension that is not well-formed text, which format version 2 accepted.
    private bool HasKey(string name) => BackupChainLayout.IsKey($"{BackupChainLayout.GetGroupKey(_source.FileGuid)}/{name}");

    private void AddDamage(RepoGroupDamage damage) => (_damage ??= []).Add(damage);

    // The damage of every slot of the source, as a read of the whole group finds it (see RepoGroupReader.ReadGroup). A slot that a chain has no key for is taken
    // for damaged as well.
    private void FindDamage()
    {
        var entries = _source.Entries;
        var main = entries.GetMainSlot();

        if (main.Kind is RepoVariantSlotKind.Duplicate)
            AddDamage(RepoGroupDamage.FromSlot(new FileId(_source.FileGuid), null, main)!.Value);

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (entry is { Kind: RepoGroupEntryKind.MalformedAlias, VariantId: null })
            {
                AddDamage(new(RepoGroupDamageKind.MalformedAlias, new FileId(_source.FileGuid), null, entry.Name));
            }
            else if (entries.IsFirstOfItsVariant(i))
            {
                var slot = entries.GetSlot(entry.VariantId!);

                var damage = slot.Exists && !HasKey(slot.Name!)
                    ? new(RepoGroupDamageKind.NoBackupKey, new FileId(_source.FileGuid), entry.VariantId, slot.Name!)
                    : RepoGroupDamage.FromSlot(new FileId(_source.FileGuid), entry.VariantId, slot);

                if (damage is null)
                    continue;

                AddDamage(damage.Value);
                _damagedVariants.Add(entry.VariantId!);
            }
        }
    }

    // A main file never changes, so one that is not the same on both sides is damage on one of them, and nothing here tells on which.
    private void FindMainFileMismatches()
    {
        for (int i = 0; i < _chain.Files.Count; i++)
        {
            if (_chain.Entries[i].Kind is not RepoGroupEntryKind.Main)
                continue;

            var (name, length, _) = _chain.Files[i];
            long? sourceLength = _source.IndexOf(name) is >= 0 and int index ? _source.Files[index].Length : null;

            if (sourceLength != length)
                AddDamage(RepoGroupDamage.ForBackupMismatch(new FileId(_source.FileGuid), name, sourceLength, length));
        }
    }

    // What the chain has under the name of a data file can be from before the numbering of its variant began again. A V line says so, but it can be in a later
    // change set than the one that is applied, while the source is listed as it is now. A variant that is read from the file in the chain already is late then,
    // and no worse. One that is not would be read as what the file was, which may never have been its content, or no longer.
    private void FindWhatIsNewlyRead()
    {
        for (int i = 0; i < _source.Entries.Count; i++)
        {
            if (!_source.Entries.IsFirstOfItsVariant(i))
                continue;

            string variantId = _source.Entries[i].VariantId!;

            if (_source.Entries.GetSlot(variantId).DataName is { } name && _chain.Entries.GetSlot(variantId).DataName != name)
                _newlyRead.Add(name);
        }
    }

    // The main files, the live data files and aliases of the variants that are not damaged, and the data files that those aliases name.
    private void HoldWhatIsLive()
    {
        var entries = _source.Entries;
        var liveness = new RepoGroupLiveness(entries.Entries, _damagedVariants);

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            bool isHeld = entry.Kind switch
            {
                RepoGroupEntryKind.Main => true,
                RepoGroupEntryKind.Data => IsLive(entry) || liveness.IsBackingFile(entry),
                RepoGroupEntryKind.Alias => IsLive(entry),
                _ => false,
            };

            if (isHeld)
                Hold(entry);
        }

        bool IsLive(RepoGroupEntry entry) => !liveness.IsLeftover(entry) && !_damagedVariants.Contains(entry.VariantId!);
    }

    // What the chain holds already of the variants that are damaged in the source, with the data files that its aliases name.
    private void HoldWhatStays()
    {
        if (_damagedVariants.Count is 0)
            return;

        var entries = _chain.Entries;

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (entry.VariantId is not { } variantId || !_damagedVariants.Contains(variantId))
                continue;

            if (entry.Kind is RepoGroupEntryKind.DeleteMarker)
            {
                _staying.Add(entry.Name);
            }
            else if (entry.Kind is RepoGroupEntryKind.Data)
            {
                Stay(entry);
            }
            else if (entry.Kind is RepoGroupEntryKind.Alias && _chain.IndexOf(entry.AliasTarget!) is >= 0 and int target && CanRestOn(target))
            {
                Stay(entry);
                Stay(entries[target]);
            }
        }

        void Stay(RepoGroupEntry entry)
        {
            // An entry that is in the source as well is held for what it is there.
            if (_heldNames.Contains(entry.Name))
                return;

            _staying.Add(entry.Name);
            Hold(entry);
        }
    }

    // Whether an alias of a damaged variant can go on naming a data file of the chain. What is live comes first: the data file must not get other content under
    // the alias, and one that the source does not have must not be read in place of what the source has in that slot.
    private bool CanRestOn(int chainIndex)
    {
        var target = _chain.Entries[chainIndex];

        // A main file is never replaced and never removed.
        if (target.VariantId is not { } variantId)
            return true;

        if (IsHeldAsInSource(target.Name))
            return !IsPut(_source.IndexOf(target.Name));

        if (_damagedVariants.Contains(variantId))
            return true;

        var slot = _source.Entries.GetSlot(variantId);
        return !slot.Exists || target.Generation < slot.Generation;
    }

    private void Hold(RepoGroupEntry entry)
    {
        if (_heldNames.Add(entry.Name))
            _held.Add(entry);
    }

    // Whether the chain is to hold the entry for what it is in the source, and not as what stays for a damaged variant.
    private bool IsHeldAsInSource(string name) => _heldNames.Contains(name) && !_staying.Contains(name);

    // Whether the data file of the source has to be put: the chain lacks it, has it at another length, or it can have changed and is not known to have the same
    // content. A main file is put only if the chain lacks it.
    private bool IsPut(int sourceIndex)
    {
        string name = _source.Files[sourceIndex].Name;

        if (_chain.IndexOf(name) < 0)
            return true;

        return _source.Entries[sourceIndex].Kind is not RepoGroupEntryKind.Main &&
            (!HasSameLength(sourceIndex) || (CanHaveChanged(sourceIndex) && _sameFiles?.Contains(name) is not true));
    }

    private bool HasSameLength(int sourceIndex)
    {
        var file = _source.Files[sourceIndex];
        return _chain.IndexOf(file.Name) is >= 0 and int chainIndex && _chain.Files[chainIndex].Length == file.Length;
    }

    // Whether a V line names the variant of the data file, or a variant is read from it that the chain does not read from it.
    private bool CanHaveChanged(int sourceIndex)
    {
        var entry = _source.Entries[sourceIndex];
        return _changedVariantIds?.Contains(entry.VariantId!) is true || _newlyRead.Contains(entry.Name);
    }

    // Whether the data file of the chain gets the content of the source's in its place.
    private bool IsReplaced(string name) => IsHeldAsInSource(name) && _chain.IndexOf(name) >= 0 && IsPut(_source.IndexOf(name));

    // Whether an alias of the chain has to go before the data files are put: its data file is replaced, and the content that comes was never that of the
    // alias's variant. An alias that the source has as well is that of the source from then on.
    private bool IsLeadingDeletion(RepoGroupEntry entry)
    {
        return entry.Kind is RepoGroupEntryKind.Alias && !_heldNames.Contains(entry.Name) && IsReplaced(entry.AliasTarget!);
    }

    // The data files that are put only because they can have changed, and for which it is worth finding out: those that a variant is newly read from, which
    // most often have not, and those that a damaged variant is read from in the chain. If the content is the same after all, that one can stay as it is.
    private List<string> GetFilesToCompare()
    {
        var names = new List<string>();

        foreach (string name in _newlyRead)
            AddIfInDoubt(name);

        for (int i = 0; _damagedVariants.Count > 0 && i < _chain.Entries.Count; i++)
        {
            var entry = _chain.Entries[i];

            if (entry.VariantId is { } variantId && _damagedVariants.Contains(variantId))
                AddIfInDoubt(entry.Kind is RepoGroupEntryKind.Data ? entry.Name : entry.AliasTarget);
        }

        names.Sort(StringComparer.Ordinal);
        return names;

        void AddIfInDoubt(string? name)
        {
            if (name is not null && !names.Contains(name) && IsReplaced(name) && HasSameLength(_source.IndexOf(name)))
                names.Add(name);
        }
    }

    private void PutHeld()
    {
        foreach (var entry in _held)
        {
            if (_staying.Contains(entry.Name))
                continue;

            int chainIndex = _chain.IndexOf(entry.Name);

            if (entry.Kind is RepoGroupEntryKind.Alias)
            {
                if (chainIndex < 0)
                    _operations.Add(new(BackupGroupCopyStage.PutAliasesAndMarkers, entry.Name, 0));

                continue;
            }

            int sourceIndex = _source.IndexOf(entry.Name);

            if (!IsPut(sourceIndex))
                continue;

            var (_, length, writeTime) = _source.Files[sourceIndex];

            _operations.Add(new(BackupGroupCopyStage.PutDataFiles, entry.Name, length, writeTime));
            _bytesAdded += length;

            if (chainIndex >= 0)
                _bytesRemoved += _chain.Files[chainIndex].Length;
        }
    }

    // The delete markers of each variant of which the chain has something or gets something.
    private void PlanMarkers()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < _chain.Entries.Count; i++)
        {
            if (_chain.Entries[i].VariantId is { } variantId && seen.Add(variantId))
                PlanMarkers(variantId);
        }

        foreach (var entry in _held)
        {
            if (entry.VariantId is { } variantId && seen.Add(variantId))
                PlanMarkers(variantId);
        }
    }

    private void PlanMarkers(string variantId)
    {
        var chainSlot = _chain.Entries.GetSlot(variantId);
        bool isDamaged = _damagedVariants.Contains(variantId);
        bool isShown = chainSlot.Kind is not (RepoVariantSlotKind.Missing or RepoVariantSlotKind.Retired);

        // What the chain holds of the variant in the end, and then the markers of the source.
        var entries = new List<RepoGroupEntry>();
        int highestHeld = -1;

        foreach (var entry in _held)
        {
            if (entry.VariantId != variantId)
                continue;

            entries.Add(entry);
            highestHeld = Math.Max(highestHeld, entry.Generation);
        }

        int heldCount = entries.Count;

        for (int i = 0; heldCount > 0 && i < _source.Entries.Count; i++)
        {
            if (_source.Entries[i] is { Kind: RepoGroupEntryKind.DeleteMarker } marker && marker.VariantId == variantId)
                entries.Add(marker);
        }

        var markers = entries.Skip(heldCount).Where(m => RepoGroupLiveness.IsHidingAny(m, entries)).ToList();
        int highestMarker = markers.Count is 0 ? -1 : markers.Max(m => m.Generation);

        // A variant that the source does not have is not to be there in the chain. A damaged one is to be read as it was at the start or not at all: once the
        // entry that the chain shows of it goes, gets other content or has another above it, whatever else is there of it is not what the variant is.
        bool isToBeHidden = isDamaged
            ? !IsKept(chainSlot, highestHeld)
            : !_source.Entries.GetSlot(variantId).Exists;

        // The markers that the chain has of a damaged variant stay with the rest of it. One is made if those that are there in the end do not reach.
        int highestChainMarker = GetHighestChainMarker(variantId);
        int madeMarker = isToBeHidden && highestHeld > Math.Max(highestMarker, isDamaged ? highestChainMarker : -1) ? highestHeld : -1;

        // What goes while something else of the variant would come up in its place is covered by a marker until it is gone. For a damaged variant that marker
        // stays, since a copy that is gone on with cannot tell it from those that were there.
        bool hasLeadingDeletion = HasLeadingDeletion(variantId);
        int covered = Math.Max(madeMarker, Math.Max(highestMarker, highestChainMarker));

        if (FindGenerationToCover(variantId, covered, isToBeHidden) is >= 0 and int cover)
        {
            if (isDamaged)
            {
                madeMarker = cover;
            }
            else
            {
                string name = RepoGroupEntryName.DeleteMarker(variantId, cover);
                PutMarker(name, cover);
                _operations.Add(new(BackupGroupCopyStage.DeleteMarkers, name, 0));
            }
        }

        foreach (var marker in markers)
            HoldMarker(marker.Name, marker.Generation);

        if (madeMarker >= 0)
            HoldMarker(RepoGroupEntryName.DeleteMarker(variantId, madeMarker), madeMarker);

        void HoldMarker(string name, int generation)
        {
            if (_markers.Add(name) && _chain.IndexOf(name) < 0)
                PutMarker(name, generation);
        }

        void PutMarker(string name, int generation)
        {
            bool isLeading = hasLeadingDeletion || ((isToBeHidden || !isShown) && IsPutUnder(variantId, generation, highestChainMarker));
            _operations.Add(new(isLeading ? BackupGroupCopyStage.PutLeadingMarkers : BackupGroupCopyStage.PutAliasesAndMarkers, name, 0));
        }
    }

    // Whether the chain goes on showing of a damaged variant what it shows now: the entry that it is read from, or the two entries for which it cannot be read.
    // One of two can get other content, since the other is there all the while.
    private bool IsKept(RepoVariantSlot chainSlot, int highestHeld)
    {
        if (chainSlot.Generation < highestHeld)
            return false;

        return chainSlot.Kind is RepoVariantSlotKind.Duplicate
            ? _heldNames.Contains(chainSlot.Name!) && _heldNames.Contains(chainSlot.OtherName!)
            : chainSlot.Exists && _heldNames.Contains(chainSlot.Name!) && !IsReplaced(chainSlot.DataName!);
    }

    private bool HasLeadingDeletion(string variantId)
    {
        for (int i = 0; i < _chain.Entries.Count; i++)
        {
            if (_chain.Entries[i].VariantId == variantId && IsLeadingDeletion(_chain.Entries[i]))
                return true;
        }

        return false;
    }

    // Returns the generation that a marker has to have which covers the removal of entries of a variant from the chain, or -1 if none is needed.
    //
    // Of a variant that is to be hidden, two entries or more that go and that no marker covers cannot be deleted as they are: whichever goes first can leave the
    // other to be read. Of one that the source has, what the chain shows is covered if it goes ahead of the data files, so before the entry of the source is
    // there, and leaves another entry behind.
    private int FindGenerationToCover(string variantId, int covered, bool isToBeHidden)
    {
        int count = 0;
        int highest = -1;
        bool isHighestLeading = false;

        for (int i = 0; i < _chain.Entries.Count; i++)
        {
            var entry = _chain.Entries[i];

            if (entry.VariantId != variantId || entry.Kind is RepoGroupEntryKind.DeleteMarker || entry.Generation <= covered)
                continue;

            if (isToBeHidden && _heldNames.Contains(entry.Name))
                continue;

            count++;

            if (entry.Generation >= highest)
            {
                isHighestLeading = IsLeadingDeletion(entry) || (isHighestLeading && entry.Generation == highest);
                highest = entry.Generation;
            }
        }

        return count >= 2 && (isToBeHidden || isHighestLeading) ? highest : -1;
    }

    private int GetHighestChainMarker(string variantId)
    {
        int highest = -1;

        for (int i = 0; i < _chain.Entries.Count; i++)
        {
            var entry = _chain.Entries[i];

            if (entry.Kind is RepoGroupEntryKind.DeleteMarker && entry.VariantId == variantId)
                highest = Math.Max(highest, entry.Generation);
        }

        return highest;
    }

    // Whether a marker of the generation hides a data file that is put, new or in place of another, under no marker that the chain has already.
    private bool IsPutUnder(string variantId, int generation, int highestChainMarker)
    {
        foreach (var entry in _held)
        {
            if (entry.Kind is RepoGroupEntryKind.Data && entry.VariantId == variantId && entry.Generation <= generation &&
                entry.Generation > highestChainMarker && !_staying.Contains(entry.Name) && IsPut(_source.IndexOf(entry.Name)))
            {
                return true;
            }
        }

        return false;
    }

    // Main files stay whatever the source has, and so do names that the repository does not know, the checksum markers of the target among them.
    private void DeleteTheRest()
    {
        for (int i = 0; i < _chain.Files.Count; i++)
        {
            var (name, length, _) = _chain.Files[i];
            var entry = _chain.Entries[i];

            if (_heldNames.Contains(name) || _staying.Contains(name) || _markers.Contains(name))
                continue;

            BackupGroupCopyStage? stage = entry.Kind switch
            {
                RepoGroupEntryKind.Alias when IsLeadingDeletion(entry) => BackupGroupCopyStage.DeleteLeadingAliases,
                RepoGroupEntryKind.Alias or RepoGroupEntryKind.MalformedAlias => BackupGroupCopyStage.DeleteAliases,
                RepoGroupEntryKind.Data => BackupGroupCopyStage.DeleteDataFiles,
                RepoGroupEntryKind.DeleteMarker => BackupGroupCopyStage.DeleteMarkers,
                _ => null,
            };

            if (stage is null)
                continue;

            _operations.Add(new(stage.Value, name, length));
            _bytesRemoved += length;
        }
    }

    private BackupGroupCopyPlan CreatePlan(BackupGroupCopyOutcome outcome)
    {
        long chainBytes = _bytesAdded - _bytesRemoved;

        foreach (var file in _chain.Files)
        {
            if (!IsChecksumMarker(file.Name) && BackupChainBytes.Counts(file.Name))
                chainBytes += file.Length;
        }

        return new BackupGroupCopyPlan(
            _source.FileGuid,
            _source.Place,
            outcome,
            _chain.Entries.GetMainSlot().Kind is not RepoVariantSlotKind.Missing,
            _operations,
            _bytesAdded,
            _bytesRemoved,
            chainBytes,
            _damage ?? (IReadOnlyList<RepoGroupDamage>)[],
            GetFilesToCompare())
        {
            IsSourceEmpty = _source.Files.Count is 0,
        };
    }

    private static bool IsChecksumMarker(string name) => BackupChecksumMarker.TryParseName(name, out _, out _, out _);
}
