namespace FulcrumFS.Journal;

/// <content>
/// The watches of the files that are added while an enumeration lists the groups (the plan's section 13): an enumeration reads its flags from the
/// journal once, at its start, and a group created after that is in nothing it read (see <see cref="JournalAddWatch"/>). And those of the files that are
/// added after the cut of a run under a backup policy, which are in nothing that the run read (see <see cref="JournalStagedNote.AddsSinceCut"/>).
/// </content>
internal sealed partial class JournalEngine
{
    // The watches that are on, held weakly: an enumerator that is dropped without being disposed never stops its watch, which then goes once the
    // enumerator has been collected, at the next add or the next stop. Changed in holds of the journal lock.
    private readonly List<WeakReference<JournalAddWatch>> _addWatches = [];

    /// <summary>
    /// Copies the files that unfinished transactions added into the flags of an enumeration, each as <see cref="JournalFileFlags.Indeterminate"/>, and
    /// starts a watch of the files that are added from then on, in one hold of the journal lock, so that a file being added is in the one or the other.
    /// </summary>
    /// <param name="flags">The flags to add to.</param>
    /// <returns>The watch, which the caller stops with <see cref="StopWatchingAdds"/>.</returns>
    public JournalAddWatch CopyFilesAndWatchAdds(JournalFileFlagsTable flags)
    {
        var watch = new JournalAddWatch(_lock);
        var reference = new WeakReference<JournalAddWatch>(watch);

        using (_lock.EnterGuard())
        {
            _registry.AddFlagsTo(flags);
            _addWatches.Add(reference);
        }

        return watch;
    }

    /// <summary>
    /// Stops a watch. A watch that is stopped already is passed over.
    /// </summary>
    public void StopWatchingAdds(JournalAddWatch watch)
    {
        using (_lock.EnterGuard())
        {
            for (int i = _addWatches.Count - 1; i >= 0; i--)
            {
                if (!_addWatches[i].TryGetTarget(out var target) || ReferenceEquals(target, watch))
                    _addWatches.RemoveAt(i);
            }
        }
    }

    // Notes a file that has entered the set in every watch that is on. Called in the hold of the journal lock of the add, and never throws.
    private void NoteAddLocked(Guid fileGuid)
    {
        for (int i = _addWatches.Count - 1; i >= 0; i--)
        {
            if (_addWatches[i].TryGetTarget(out var watch))
                watch.AddLocked(fileGuid);
            else
                _addWatches.RemoveAt(i);
        }
    }
}
