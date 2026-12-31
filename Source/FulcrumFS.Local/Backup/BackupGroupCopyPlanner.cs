namespace FulcrumFS.Backup;

/// <summary>
/// Makes the <see cref="BackupGroupCopyPlan"/> of one group, which says what is decided and why. An instance is used once.
/// </summary>
internal sealed class BackupGroupCopyPlanner
{
    private readonly BackupGroupListing _source;
    private readonly BackupGroupListing _chain;
    private readonly IReadOnlyCollection<string>? _changedVariantIds;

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
    public BackupGroupCopyPlanner(BackupGroupListing source, BackupGroupListing chain, IReadOnlyCollection<string>? changedVariantIds)
    {
        if (source.FileGuid != chain.FileGuid)
            throw new ArgumentException("The listings are of the groups of different files.", nameof(chain));

        _source = source;
        _chain = chain;
        _changedVariantIds = changedVariantIds;
    }

    /// <summary>
    /// Makes the plan.
    /// </summary>
    public BackupGroupCopyPlan Create()
    {
        if (_source.Place is RepoGroupPlace.None)
            return CreatePlan(BackupGroupCopyOutcome.NotFound);

        if (_source.Entries.GetMainSlot().Kind is RepoVariantSlotKind.Missing)
            return CreatePlan(BackupGroupCopyOutcome.NoMainFile);

        FindDamage();
        HoldWhatIsLive();
        HoldWhatStays();
        PutHeld();
        PlanMarkers();
        DeleteTheRest();

        // The stages in their order. The order within a stage means nothing to a target, and is by name so that a plan is the same each time.
        _operations.Sort(static (x, y) => x.Stage != y.Stage ? x.Stage.CompareTo(y.Stage) : string.CompareOrdinal(x.Name, y.Name));

        return CreatePlan(_operations.Count is 0 ? BackupGroupCopyOutcome.UpToDate : BackupGroupCopyOutcome.Copy);
    }

    // The damage of every slot of the source, as a read of the whole group finds it (see RepoGroupReader.ReadGroup).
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

                if (slot.Kind is not (RepoVariantSlotKind.DanglingAlias or RepoVariantSlotKind.MalformedAlias or RepoVariantSlotKind.Duplicate))
                    continue;

                AddDamage(RepoGroupDamage.FromSlot(new FileId(_source.FileGuid), entry.VariantId, slot)!.Value);
                _damagedVariants.Add(entry.VariantId!);
            }
        }

        void AddDamage(RepoGroupDamage damage) => (_damage ??= []).Add(damage);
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
        int sourceIndex = _source.IndexOf(target.Name);

        if (sourceIndex >= 0 && _heldNames.Contains(target.Name) && !_staying.Contains(target.Name))
            return !IsPut(sourceIndex);

        // Another main file than those of the source.
        if (target.VariantId is not { } variantId)
            return false;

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

    // Whether the data file of the source has to be put: the chain lacks it, has it at another length, or a V line names its variant.
    private bool IsPut(int sourceIndex)
    {
        var file = _source.Files[sourceIndex];
        int chainIndex = _chain.IndexOf(file.Name);

        return chainIndex < 0 || _chain.Files[chainIndex].Length != file.Length ||
            (_source.Entries[sourceIndex].VariantId is { } variantId && _changedVariantIds?.Contains(variantId) is true);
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

            long length = _source.Files[sourceIndex].Length;

            _operations.Add(new(BackupGroupCopyStage.PutDataFiles, entry.Name, length));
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
        var sourceSlot = _source.Entries.GetSlot(variantId);
        bool isDamaged = _damagedVariants.Contains(variantId);
        bool isShown = _chain.Entries.GetSlot(variantId).Kind is not (RepoVariantSlotKind.Missing or RepoVariantSlotKind.Retired);

        // A variant that the source does not have is not to be there in the chain. Nor is a damaged one that is not there now: a data file of it that goes
        // only because an alias names it is not what the variant is.
        bool isToBeHidden = isDamaged ? !isShown : !sourceSlot.Exists;

        // What the chain holds of the variant in the end, and the markers that can be above it: those of the source, and one that is made if they do not
        // reach. The markers that the chain has of a damaged variant stay with the rest of it.
        var entries = new List<RepoGroupEntry>();
        int highestChainMarker = GetHighestChainMarker(variantId);
        int highestMarker = isDamaged ? highestChainMarker : -1;
        int highestHeld = -1;

        foreach (var entry in _held)
        {
            if (entry.VariantId != variantId)
                continue;

            entries.Add(entry);
            highestHeld = Math.Max(highestHeld, entry.Generation);
        }

        int heldCount = entries.Count;

        if (heldCount > 0)
        {
            for (int i = 0; i < _source.Entries.Count; i++)
            {
                var entry = _source.Entries[i];

                if (entry.Kind is not RepoGroupEntryKind.DeleteMarker || entry.VariantId != variantId)
                    continue;

                entries.Add(entry);
                highestMarker = Math.Max(highestMarker, entry.Generation);
            }

            if (isToBeHidden && highestMarker < highestHeld)
                entries.Add(RepoGroupEntry.Parse(RepoGroupEntryName.DeleteMarker(variantId, highestHeld)));
        }

        int covered = highestChainMarker;

        for (int i = heldCount; i < entries.Count; i++)
        {
            var marker = entries[i];

            if (!RepoGroupLiveness.IsHidingAny(marker, entries))
                continue;

            _markers.Add(marker.Name);
            covered = Math.Max(covered, marker.Generation);

            if (_chain.IndexOf(marker.Name) >= 0)
                continue;

            bool isLeading = (isToBeHidden || !isShown) && IsPutUnder(marker, highestChainMarker);
            PutMarker(isLeading ? BackupGroupCopyStage.PutLeadingMarkers : BackupGroupCopyStage.PutAliasesAndMarkers, marker.Name);
        }

        if (isToBeHidden && isShown)
            HideWhileDeleting(variantId, covered);
    }

    // Of a variant that the chain is to lose and still shows, two entries or more that no marker covers cannot be deleted as they are: whichever goes first can
    // leave the other to be read. A marker above them is there while they are deleted, and goes last.
    private void HideWhileDeleting(string variantId, int covered)
    {
        int count = 0;
        int highest = 0;

        for (int i = 0; i < _chain.Entries.Count; i++)
        {
            var entry = _chain.Entries[i];

            if (entry.VariantId != variantId || entry.Kind is RepoGroupEntryKind.DeleteMarker || entry.Generation <= covered || _heldNames.Contains(entry.Name))
                continue;

            count++;
            highest = Math.Max(highest, entry.Generation);
        }

        if (count < 2)
            return;

        string name = RepoGroupEntryName.DeleteMarker(variantId, highest);

        PutMarker(BackupGroupCopyStage.PutAliasesAndMarkers, name);
        _operations.Add(new(BackupGroupCopyStage.DeleteMarkers, name, 0));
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

    // Whether a marker hides a data file that is put and that the chain does not have, under no marker that the chain has already.
    private bool IsPutUnder(RepoGroupEntry marker, int highestChainMarker)
    {
        foreach (var entry in _held)
        {
            if (entry.Kind is RepoGroupEntryKind.Data && entry.VariantId == marker.VariantId && entry.Generation <= marker.Generation &&
                entry.Generation > highestChainMarker && _chain.IndexOf(entry.Name) < 0)
            {
                return true;
            }
        }

        return false;
    }

    private void PutMarker(BackupGroupCopyStage stage, string name) => _operations.Add(new(stage, name, 0));

    private void DeleteTheRest()
    {
        for (int i = 0; i < _chain.Files.Count; i++)
        {
            var (name, length) = _chain.Files[i];

            if (_heldNames.Contains(name) || _staying.Contains(name) || _markers.Contains(name) || IsChecksumMarker(name))
                continue;

            var stage = _chain.Entries[i].Kind switch
            {
                RepoGroupEntryKind.Alias or RepoGroupEntryKind.MalformedAlias => BackupGroupCopyStage.DeleteAliases,
                RepoGroupEntryKind.DeleteMarker => BackupGroupCopyStage.DeleteMarkers,
                _ => BackupGroupCopyStage.DeleteDataFiles,
            };

            _operations.Add(new(stage, name, length));
            _bytesRemoved += length;
        }
    }

    private BackupGroupCopyPlan CreatePlan(BackupGroupCopyOutcome outcome)
    {
        long chainBytes = _bytesAdded - _bytesRemoved;

        foreach (var file in _chain.Files)
        {
            if (!IsChecksumMarker(file.Name))
                chainBytes += file.Length;
        }

        return new BackupGroupCopyPlan(
            _source.FileGuid,
            _source.Place,
            outcome,
            IsHeldByChain(),
            _operations,
            _bytesAdded,
            _bytesRemoved,
            chainBytes,
            _damage ?? (IReadOnlyList<RepoGroupDamage>)[])
        {
            IsSourceEmpty = _source.Files.Count is 0,
        };
    }

    private bool IsHeldByChain()
    {
        bool hasSource = _source.Entries.GetMainSlot().Kind is not RepoVariantSlotKind.Missing;

        for (int i = 0; i < _chain.Files.Count; i++)
        {
            if (_chain.Entries[i].Kind is not RepoGroupEntryKind.Main)
                continue;

            if (!hasSource || (_source.IndexOf(_chain.Files[i].Name) is >= 0 and int index && _source.Files[index].Length == _chain.Files[i].Length))
                return true;
        }

        return false;
    }

    private static bool IsChecksumMarker(string name) => BackupChecksumMarker.TryParseName(name, out _, out _, out _);
}
