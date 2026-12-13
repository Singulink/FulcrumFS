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
/// <param name="Left">The number of leftovers it could not remove: something holds them open, or their deletion is pending. A delete marker that is
/// kept because something else of its variant could not be removed is not counted.</param>
internal readonly record struct RepoGroupTidyResult(RepoGroupTidyOutcome Outcome, int Removed = 0, int Left = 0);

/// <summary>
/// The tidy of a group, step 2 of the plan's 7.5, as it stands in phase 1: it removes the leftovers of retired variants and the rebase markers that
/// format version 2 left.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two callers, one routine</b> (decision 66). A variant operation calls it straight after its commit point, under the file's lock, and removes no
/// touch: the touch it wrote stays for the next run. A run calls it in step 7 for each file with touches in its listing, under the file's lock alone,
/// and removes the touches itself (see <see cref="RepoHousekeeping"/>).</para>
/// <para>
/// <b>What it removes, in this order.</b> A variant is retired when it has a delete marker. Of each retired variant: first its alias, which names a
/// data file but keeps none; then its data file, unless an alias of a variant that is not retired names it, in which case it is that alias's backing
/// file and stays (decision 30); and last its delete marker, once nothing else of the variant is left, since removing it before would bring a retired
/// file back. Then every format version 2 rebase marker, which nothing in format version 3 reads. Superseded generations do not exist in phase 1.
/// </para>
/// <para>
/// <b>A leftover that cannot be removed is left,</b> and counted: something holds it open, or on Windows its deletion is pending because something
/// had it open, so its name is still there. Its variant keeps its delete marker. The caller decides what comes of it: a variant operation leaves it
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

        // The variants that are retired, and the data files that an alias of a variant that is not retired names. Most groups have no leftover, and
        // then nothing is allocated for them.
        HashSet<string>? retired = null;
        bool hasRebaseMarker = false;

        for (int i = 0; i < listing.Count; i++)
        {
            var entry = listing[i];

            if (entry.Kind is RepoGroupEntryKind.DeleteMarker)
                (retired ??= new(StringComparer.Ordinal)).Add(entry.VariantId!);
            else if (entry.Kind is RepoGroupEntryKind.RebaseMarker)
                hasRebaseMarker = true;
        }

        if (retired is null && !hasRebaseMarker)
            return new(RepoGroupTidyOutcome.Tidied);

        var group = owner.Layout.GetGroupDirectory(fileGuid);
        int removed = 0;
        int left = 0;

        if (retired is not null)
        {
            HashSet<string>? named = null;
            var kept = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.Kind is RepoGroupEntryKind.Alias && !retired.Contains(entry.VariantId!))
                    (named ??= new(StringComparer.Ordinal)).Add(entry.AliasTarget!);
            }

            // 1. The aliases of retired variants.
            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                bool isAlias = entry.Kind is RepoGroupEntryKind.Alias or RepoGroupEntryKind.MalformedAlias;

                if (isAlias && entry.VariantId is { } variantId && retired.Contains(variantId))
                    Remove(entry, variantId);
            }

            // 2. The data files of retired variants that no alias names.
            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.Kind is not RepoGroupEntryKind.Data || !retired.Contains(entry.VariantId!))
                    continue;

                if (named is not null && named.Contains(entry.Name))
                    kept.Add(entry.VariantId!);
                else
                    Remove(entry, entry.VariantId!);
            }

            // A file system can keep the name of a file that was deleted while something has it open, which a reader of a data file has: the
            // removal succeeds and the entry is still listed. Its delete marker has to outlast it, or the variant would be live again by a file that
            // cannot be opened. So the group is listed once more when something was removed, and what is still listed of a retired variant counts
            // as left. A listing that fails leaves every marker.
            if (removed > 0)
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
                    return new(RepoGroupTidyOutcome.Tidied, 0, left + removed);

                for (int i = 0; i < listing.Count; i++)
                {
                    var entry = listing[i];

                    if (entry.Kind is not RepoGroupEntryKind.DeleteMarker && entry.VariantId is { } variantId && retired.Contains(variantId) &&
                        kept.Add(variantId))
                    {
                        removed--;
                        left++;
                    }
                }
            }

            // 3. The delete markers of retired variants that have nothing else left.
            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.Kind is RepoGroupEntryKind.DeleteMarker && !kept.Contains(entry.VariantId!))
                    Remove(entry, null);
            }

            void Remove(RepoGroupEntry entry, string? variantId)
            {
                if (TryRemove(owner, fileGuid, group, entry.Name))
                {
                    removed++;
                }
                else
                {
                    left++;

                    if (variantId is not null)
                        kept.Add(variantId);
                }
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
