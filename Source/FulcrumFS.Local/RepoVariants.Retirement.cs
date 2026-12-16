namespace FulcrumFS;

/// <content>
/// The retirement of variants.
/// </content>
internal sealed partial class RepoVariants
{
    /// <summary>
    /// Retires variants of a file: each becomes unreadable at once, and what is left of it is removed straight after, as far as it can be.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="variantIds">The IDs of the variants to retire, which are normalized. Duplicates are ignored and the order is irrelevant. They are
    /// not held to the length of a new ID (<see cref="MaxVariantIdLength"/>): a variant that format version 2 added with a longer one is retired by
    /// it.</param>
    /// <param name="cancellationToken">A token that cancels the waits for the locks.</param>
    /// <returns>The normalized IDs of the variants that this call retired, in ordinal order. Variants that were retired already, that do not exist,
    /// and every variant of a file that does not exist, are left out: the call is idempotent.</returns>
    /// <remarks>
    /// <para>
    /// The public retirement (<see cref="FileRepo.DeleteVariantsAsync(FileId, ReadOnlySpan{string}, CancellationToken)"/>) is this.</para>
    /// <para>
    /// In order: the instance must not be disposed, the IDs are checked, the lock is made sure of unless no ID is listed, the locks of the variants
    /// are taken in ordinal order, ownership is confirmed and the file's lock taken. Under it the group is read; then a touch is written for each
    /// variant that it retires, and a delete marker at the highest generation of the variant in the group, <c>{variant}[@{g}].del</c>, which retires
    /// every generation up to it and is flushed with the group's directory: that is the commit point. The group is tidied, and the file's lock given
    /// back. The ID can be added again at once: the add takes the next generation, whatever the retirement left (the plan's 8.3).</para>
    /// <para>
    /// <b>Nothing is promoted</b> (decision 30). A variant that is not listed and is an alias of a listed one goes on resolving to the retired variant's
    /// data file, which stays for as long as an alias names it.</para>
    /// <para>
    /// A malformed or dangling alias in a listed slot, or two entries of a listed variant, are retired like any other content of the slot. That damage is
    /// raised as the call's own corruption event, after what the owner has queued (see <see cref="RepoEvents.RaiseOwnCorruption"/>): what a handler
    /// throws comes out of a retirement that succeeded, which stands all the same.</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    /// <exception cref="ArgumentException">A variant ID is not valid, or is longer than a touch can carry (<see cref="TouchMarker.MaxVariantIdLength"/>).
    /// Nothing was done.</exception>
    /// <exception cref="TimeoutException">The repository lock could not be had within the usual access wait.</exception>
    /// <exception cref="IOException">The retirement failed, which includes an ownership check that failed before it changed the group. A delete marker
    /// that was written retires its variant.</exception>
    public async ValueTask<IReadOnlyList<string>> RetireAsync(FileId fileId, IEnumerable<string> variantIds, CancellationToken cancellationToken = default)
    {
        // First, and in the asynchronous part of the work, as for every operation of the public class (see FileRepo.ThrowIfDisposed).
        if (_owner.IsDisposed)
            throw new ObjectDisposedException(RepoOwner.DisposedObjectName);

        // The damage that the retirement finds in the listed slots, which it raises at its end as its own corruption event.
        var found = new List<RepoGroupDamage>();
        IReadOnlyList<string> result;

        try
        {
            result = await RetireCoreAsync(fileId, variantIds, found, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _owner.Events.RaiseQueued();
            _owner.Events.RaiseOwnCorruption(found, isCallFailing: true);
            throw;
        }

        _owner.Events.RaiseQueued();
        _owner.Events.RaiseOwnCorruption(found, isCallFailing: false);

        return result;
    }

    private async ValueTask<IReadOnlyList<string>> RetireCoreAsync(
        FileId fileId, IEnumerable<string> variantIds, List<RepoGroupDamage> found, CancellationToken cancellationToken)
    {
        var fileGuid = fileId.Guid;
        var listed = new SortedSet<string>(StringComparer.Ordinal);

        foreach (string variantId in variantIds)
            listed.Add(Utilities.VariantId.Normalize(variantId));

        // Before anything is done: a touch must be able to carry each of them.
        foreach (string variantId in listed)
            TouchMarker.ForVariant(fileGuid, variantId);

        if (listed.Count is 0)
            return [];

        await _owner.EnsureLockAsync(cancellationToken).ConfigureAwait(false);

        var locks = await LockVariantsAsync(fileGuid, listed, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);

        try
        {
            using (await LockFileAsync(fileGuid, cancellationToken).ConfigureAwait(false))
                return RetireLocked(fileId, listed, found);
        }
        finally
        {
            ReleaseVariants(locks);
        }
    }

    // MUST BE CALLED WITH THE VARIANT LOCKS AND THE FILE'S LOCK HELD. One listing is steady here: under the file's lock nothing of this instance moves a
    // file in or tidies, and no other instance owns the repository.
    //
    // ACTS BY PATH: the touches, the delete markers and the removal of leftovers. The check made before the file's lock was taken covers it (see
    // LockFileAsync).
    private List<string> RetireLocked(FileId fileId, SortedSet<string> listed, List<RepoGroupDamage> found)
    {
        var fileGuid = fileId.Guid;
        var listing = new RepoGroupListing();

        if (listing.Read(_owner.Layout, fileGuid) is not RepoGroupState.Live)
        {
            // A volume that has stopped answering lists every group as missing, which is not a file with nothing to retire.
            if (!_owner.Layout.FilesDirectory.Exists)
                throw new IOException("The files directory of the repository cannot be reached, so nothing was retired.");

            return [];
        }

        // A variant is retired if its highest generation in the group is not retired already: a data file, an alias, a malformed or dangling one, or
        // two entries. Its delete marker takes that generation.
        var retiring = new List<(string VariantId, int Generation)>();

        foreach (string variantId in listed)
        {
            var slot = listing.GetSlot(variantId);

            if (slot.Kind is RepoVariantSlotKind.Missing or RepoVariantSlotKind.Retired)
                continue;

            RepoGroupDamage.AddFromSlot(found, fileId, variantId, slot);
            retiring.Add((variantId, slot.Generation));
        }

        if (retiring.Count is 0)
            return [];

        StepHook?.Invoke(RepoVariantStep.RetirementFileLocked, fileGuid);

        var touches = new List<TouchMarker>(retiring.Count);

        foreach (var (variantId, _) in retiring)
            touches.Add(TouchMarker.ForVariant(fileGuid, variantId));

        WriteTouches(touches);

        StepHook?.Invoke(RepoVariantStep.RetirementTouched, fileGuid);

        // The commit point: each delete marker is written and flushed, and then the group's directory. A marker that is there already is taken for
        // one: the listing read under the lock would have shown the variant as retired, so only something outside the repository can have put it there.
        var group = _owner.Layout.GetGroupDirectory(fileGuid);

        foreach (var (variantId, generation) in retiring)
        {
            var marker = group.CombineFile(RepoGroupEntryName.DeleteMarker(variantId, generation), PathOptions.None);
            var result = marker.TryCreateNew();

            if (result.Status is not FileCreateStatus.AlreadyExists)
                result.ThrowIfFailed();

            DurableIO.FlushFile(marker);
        }

        DurableIO.FlushDirectory(group);

        StepHook?.Invoke(RepoVariantStep.RetirementMarked, fileGuid);

        // Straight after the commit point, under the file's lock (decision 66). What it cannot remove waits for the run that the touches bring.
        RepoGroupTidy.TidyLocked(_owner, fileGuid, listing);

        return retiring.ConvertAll(static r => r.VariantId);
    }
}
