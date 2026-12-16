namespace FulcrumFS;

/// <summary>
/// What the tidy of a group found where the group would be (see <see cref="RepoGroupTidy.TidyLocked"/>).
/// </summary>
internal enum RepoGroupTidyOutcome : byte
{
    /// <summary>
    /// The group is there and was tidied: <see cref="RepoGroupTidyResult.Removed"/> leftovers were removed and <see cref="RepoGroupTidyResult.Left"/>
    /// could not be.
    /// </summary>
    Tidied,

    /// <summary>
    /// There is no group in the files directory: the file is deleted, or its group is in the retained directory. Nothing was done.
    /// </summary>
    NotFound,

    /// <summary>
    /// The group has the whole-file delete marker: it is stuck, and only its removal is pending. Nothing was done.
    /// </summary>
    PendingDeletion,

    /// <summary>
    /// The group could not be listed. Nothing was done, and nothing is known.
    /// </summary>
    Unreadable,
}

/// <summary>
/// What the tidy of a group did (see <see cref="RepoGroupTidy.TidyLocked"/>).
/// </summary>
/// <param name="Outcome">What the tidy found.</param>
/// <param name="Removed">The number of leftovers it removed.</param>
/// <param name="Left">The number of leftovers that are still there after it: something holds them open, their deletion is pending, or they were not
/// there when it first listed the group. A data file that an alias names is not a leftover that the tidy removes, and is not counted, and nor is a
/// delete marker that is kept because something that it hides stays.</param>
internal readonly record struct RepoGroupTidyResult(RepoGroupTidyOutcome Outcome, int Removed = 0, int Left = 0);

/// <summary>
/// The tidy of a group, step 2 of the plan's 7.5: it removes what the rule of the plan's 8.3 makes leftover, the superseded generations and the
/// retired ones, and the rebase markers that format version 2 left.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two callers, one routine</b> (decision 66). A variant operation calls it straight after its commit point, under the file's lock, and removes no
/// touch: the touch it wrote stays for the next run. A run calls it in step 7 for each file with touches in its listing, under the file's lock alone,
/// and removes the touches itself (see <see cref="RepoHousekeeping"/>).</para>
/// <para>
/// <b>What is leftover</b> (see <see cref="RepoGroupListing"/>): of each variant, every data file and alias of a generation below its highest, and
/// every one of its highest generation if a delete marker has that generation, malformed aliases included. A leftover alias names a data file but
/// keeps none. A leftover data file that an alias names which is not itself leftover stays, as that alias's backing file (decision 30).</para>
/// <para>
/// <b>What it removes, in this order:</b></para>
/// <list type="number">
/// <item>The leftover aliases.</item>
/// <item>The leftover data files that no alias that is not leftover names.</item>
/// <item>Each delete marker that hides nothing that is left, by a listing made after the removals above. A marker hides the data files and aliases of
/// its variant up to its generation and above that of the next lower marker, which hides those below it: so one marker is kept above a file that an
/// alias names, however often the variant is added and retired again after it. Removing a marker while something that it hides is left would bring
/// a retired file back to a reader, and an entry of a higher generation does not change that (decision 176): a listing that reads the place of the
/// new generation before an add moves it in, and the place of the marker after the tidy that follows removed it, would read the retired file as the
/// variant.</item>
/// <item>Every format version 2 rebase marker, which nothing in format version 3 reads.</item>
/// </list>
/// <para>
/// No removal changes what a reader reads: an entry below the highest generation of its variant is not read, and nor is an entry of a retired
/// generation while its marker is there, which is kept while anything that it hides is left. So a crash between any two removals leaves a group that
/// reads as before, and the next tidy finds the rest. A reader without the lock sees no other state either, but in the one window that the plan's 8.3
/// accepts (decision 143), a single listing that spans the removals of a tidy. A listing that reads an entry before the tidy removes it, and the place
/// of the delete marker that hides it after the tidy removed that, reads the entry as the variant. After a replacement, a listing that reads the
/// place of the new entry before the move and the place of the entry it superseded after the tidy removed that misses both: it reads the variant as
/// not there, or as an older generation that an alias keeps (see <see cref="RepoGroupReader"/>).</para>
/// <para>
/// <b>A leftover that cannot be removed is left,</b> and counted: something holds it open, or on Windows its deletion is pending because something
/// had it open, so its name is still there. The delete marker that hides it stays. The counts come from a listing made after the removals, so a
/// leftover whose name stayed although its removal succeeded is counted as left. The caller decides what comes of it: a variant operation leaves it
/// to the run that its touch brings, and a run writes the touch of the group (<c>touched/{file-id}</c>) so that the next run tidies it again.</para>
/// <para>
/// Nothing is flushed. A removal that a power loss undoes is found again by the next tidy, because the touch that brings it is removed after it, and
/// the file systems that the format requires keep metadata operations in order.</para>
/// <para>
/// <b>ACTS BY PATH, WITH NO OWNERSHIP CHECK OF ITS OWN:</b> leftovers are removed from the group. The caller's check covers it, which is made before
/// the file's lock is taken: no check is made while a file's lock is held.</para>
/// </remarks>
internal static class RepoGroupTidy
{
    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD. Lists the group of a file once and removes its leftovers.
    /// </summary>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="listing">The listing to read the group into, which the caller can reuse.</param>
    /// <remarks>
    /// It never throws for the file system. A group without leftovers costs one listing, and allocates what the listing does.
    /// </remarks>
    public static RepoGroupTidyResult TidyLocked(RepoOwner owner, Guid fileGuid, RepoGroupListing listing)
    {
        RepoGroupState state;

        try
        {
            state = listing.Read(owner.Layout, fileGuid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(RepoGroupTidyOutcome.Unreadable);
        }

        if (state is RepoGroupState.NotFound)
            return new(RepoGroupTidyOutcome.NotFound);

        if (state is RepoGroupState.PendingDeletion)
            return new(RepoGroupTidyOutcome.PendingDeletion);

        // Most groups have no leftover, and then nothing is allocated for them. A group without a delete marker, a rebase marker or an entry of a
        // generation above 0 has none: two entries of one variant at generation 0 are damage, which is not leftover.
        bool mayHaveLeftovers = false;
        bool hasRebaseMarker = false;

        for (int i = 0; i < listing.Count; i++)
        {
            var entry = listing[i];

            if (entry.Kind is RepoGroupEntryKind.DeleteMarker || entry.Generation > 0)
                mayHaveLeftovers = true;
            else if (entry.Kind is RepoGroupEntryKind.RebaseMarker)
                hasRebaseMarker = true;
        }

        if (!mayHaveLeftovers && !hasRebaseMarker)
            return new(RepoGroupTidyOutcome.Tidied);

        var group = owner.Layout.GetGroupDirectory(fileGuid);
        int removed = 0;
        int left = 0;

        if (mayHaveLeftovers)
        {
            var highest = GetHighestGenerations(listing);
            var named = GetNamedDataFiles(listing, highest);
            HashSet<string>? removedNames = null;
            int tried = 0;

            // 1. The leftover aliases, malformed ones included.
            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.Kind is RepoGroupEntryKind.Alias or RepoGroupEntryKind.MalformedAlias && IsUnnamedLeftover(entry, highest, named))
                    RemoveLeftover(entry.Name);
            }

            // 2. The leftover data files that no alias names.
            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.Kind is RepoGroupEntryKind.Data && IsUnnamedLeftover(entry, highest, named))
                    RemoveLeftover(entry.Name);
            }

            // A file system can keep the name of a file that was deleted while something has it open, which a reader of a data file has: the
            // removal succeeds and the entry is still listed. The delete marker that hides it has to outlast it, or the retired generation would be
            // read again by a file that cannot be opened. So the group is listed once more when a removal was tried, and the counts come from that
            // listing: a removal whose name has gone removed a leftover, and every leftover that is still listed and that no alias names is left,
            // whether its removal failed, its name stayed, or it was not there before. A listing that fails counts every removal tried as left, and
            // leaves every marker.
            if (tried > 0)
            {
                bool isListed;

                try
                {
                    isListed = listing.Read(owner.Layout, fileGuid) is RepoGroupState.Live;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    isListed = false;
                }

                if (!isListed)
                    return new(RepoGroupTidyOutcome.Tidied, 0, tried);

                highest = GetHighestGenerations(listing);
                named = GetNamedDataFiles(listing, highest);
                removed = removedNames?.Count ?? 0;

                for (int i = 0; i < listing.Count; i++)
                {
                    var entry = listing[i];

                    if (removedNames?.Contains(entry.Name) is true)
                        removed--;

                    if (IsUnnamedLeftover(entry, highest, named))
                        left++;
                }
            }

            // 3. The delete markers that hide nothing that is left, in the listing as it is now.
            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.Kind is not RepoGroupEntryKind.DeleteMarker || IsHidingAny(entry, listing))
                    continue;

                if (TryRemove(owner, fileGuid, group, entry.Name))
                    removed++;
                else
                    left++;
            }

            void RemoveLeftover(string name)
            {
                tried++;

                if (TryRemove(owner, fileGuid, group, name))
                    (removedNames ??= new(StringComparer.Ordinal)).Add(name);
            }
        }

        // 4. The rebase markers of format version 2.
        if (hasRebaseMarker)
        {
            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.Kind is not RepoGroupEntryKind.RebaseMarker)
                    continue;

                if (TryRemove(owner, fileGuid, group, entry.Name))
                    removed++;
                else
                    left++;
            }
        }

        return new(RepoGroupTidyOutcome.Tidied, removed, left);
    }

    // The highest generation of each variant that has an entry in the listing, and whether a delete marker has it: the generation that the rule of the
    // plan's 8.3 reads.
    private static Dictionary<string, (int Generation, bool IsRetired)> GetHighestGenerations(RepoGroupListing listing)
    {
        var highest = new Dictionary<string, (int Generation, bool IsRetired)>(StringComparer.Ordinal);

        for (int i = 0; i < listing.Count; i++)
        {
            var entry = listing[i];

            if (entry.VariantId is not { } variantId)
                continue;

            bool isMarker = entry.Kind is RepoGroupEntryKind.DeleteMarker;

            if (!highest.TryGetValue(variantId, out var known) || entry.Generation > known.Generation)
                highest[variantId] = (entry.Generation, isMarker);
            else if (entry.Generation == known.Generation && isMarker)
                highest[variantId] = (known.Generation, true);
        }

        return highest;
    }

    // The data files that the aliases name which are not leftover themselves: the backing files that the tidy keeps (decision 30).
    private static HashSet<string>? GetNamedDataFiles(RepoGroupListing listing, Dictionary<string, (int Generation, bool IsRetired)> highest)
    {
        HashSet<string>? named = null;

        for (int i = 0; i < listing.Count; i++)
        {
            var entry = listing[i];

            if (entry.Kind is RepoGroupEntryKind.Alias && !IsLeftover(entry, highest))
                (named ??= new(StringComparer.Ordinal)).Add(entry.AliasTarget!);
        }

        return named;
    }

    // Whether an entry is a leftover that the tidy removes: one by the rule of the plan's 8.3 that is not a data file that an alias names.
    private static bool IsUnnamedLeftover(RepoGroupEntry entry, Dictionary<string, (int Generation, bool IsRetired)> highest, HashSet<string>? named)
    {
        return IsLeftover(entry, highest) && (entry.Kind is not RepoGroupEntryKind.Data || named?.Contains(entry.Name) is not true);
    }

    // Whether an entry is leftover by the rule of the plan's 8.3: a data file or an alias, malformed or not, of a generation below the highest of its
    // variant, or of the highest if a delete marker has it. A delete marker is never leftover by this: the tidy removes it by a rule of its own.
    private static bool IsLeftover(RepoGroupEntry entry, Dictionary<string, (int Generation, bool IsRetired)> highest)
    {
        if (entry.Kind is RepoGroupEntryKind.DeleteMarker || entry.VariantId is not { } variantId)
            return false;

        var (generation, isRetired) = highest[variantId];
        return entry.Generation < generation || isRetired;
    }

    // Whether a delete marker hides something in the listing: a data file or an alias of its variant, malformed or not, at or below its generation and
    // above that of the next lower marker, which hides what is below it.
    private static bool IsHidingAny(RepoGroupEntry marker, RepoGroupListing listing)
    {
        int nextLower = -1;
        int highestHidden = -1;

        for (int i = 0; i < listing.Count; i++)
        {
            var entry = listing[i];

            if (entry.VariantId != marker.VariantId || entry.Generation > marker.Generation)
                continue;

            if (entry.Kind is not RepoGroupEntryKind.DeleteMarker)
                highestHidden = Math.Max(highestHidden, entry.Generation);
            else if (entry.Generation < marker.Generation)
                nextLower = Math.Max(nextLower, entry.Generation);
        }

        return highestHidden > nextLower;
    }

    // Removes one leftover, and returns false if it may still be there: something holds it open, or its deletion is pending, so that its name is still
    // in the group, or the removal failed in some other way. A group that has gone under the caller's lock is what a volume that has stopped answering
    // looks like, so only a leftover that is not found in a group that is there counts as removed.
    private static bool TryRemove(RepoOwner owner, Guid fileGuid, IAbsoluteDirectoryPath group, string name)
    {
        try
        {
            owner.LeftoverRemovingHook?.Invoke(fileGuid, name);

            return group.CombineFile(name, PathOptions.None).TryDelete().Status is FileDeleteStatus.Deleted or FileDeleteStatus.NotFound;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
