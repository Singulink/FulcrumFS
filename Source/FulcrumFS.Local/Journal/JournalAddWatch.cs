namespace FulcrumFS.Journal;

/// <summary>
/// The files that transactions add while an enumeration lists the groups of the repository (see <see cref="JournalEngine.CopyFilesAndWatchAdds"/>).
/// A group that is created after the enumeration has read its flags is in nothing it read, and the file of such a group is indeterminate when it is
/// added, since its transaction is not staged. A run under a backup policy watches the files that are added after its cut in the same way (see
/// <see cref="JournalStagedNote.AddsSinceCut"/>), and leaves them out of its report.
/// </summary>
/// <remarks>
/// <para>
/// The journal notes each file in the hold of its lock in which the file enters the set of unfinished transactions, before the line of the add is
/// confirmed and so before the group can be created. A group that the enumeration lists after its file was noted is therefore found here.</para>
/// <para>
/// The set is guarded by the journal lock, which is a leaf lock: nothing else is taken inside it. A look made before any file has been noted takes no
/// lock. The set grows by one entry for each file added while the watch is on, and the watch is stopped when the enumeration ends.</para>
/// </remarks>
internal sealed class JournalAddWatch
{
    private readonly LeafLock _journalLock;
    private readonly HashSet<Guid> _files = [];

    // Set once a file has been noted or the noting has failed, so that a look before then takes no lock.
    private volatile bool _isNoted;
    private bool _isFailed;

    internal JournalAddWatch(LeafLock journalLock)
    {
        _journalLock = journalLock;
    }

    /// <summary>
    /// Returns <see langword="true"/> if a transaction has added the file since the watch began.
    /// </summary>
    /// <exception cref="OutOfMemoryException">A file could not be noted for want of memory, so the watch can no longer say.</exception>
    public bool Contains(Guid fileGuid)
    {
        if (!_isNoted)
            return false;

        using (_journalLock.EnterGuard())
        {
            if (_isFailed)
                throw new OutOfMemoryException("A file that was added while the repository was being enumerated could not be noted.");

            return _files.Contains(fileGuid);
        }
    }

    /// <summary>
    /// Notes a file that a transaction has added. Called in the hold of the journal lock in which the file enters the set, and never throws: a file
    /// that cannot be noted for want of memory fails the watch instead of the add.
    /// </summary>
    internal void AddLocked(Guid fileGuid)
    {
        _journalLock.EnsureHeld();

        if (_isFailed)
            return;

        try
        {
            _files.Add(fileGuid);
        }
        catch (OutOfMemoryException)
        {
            _isFailed = true;
        }

        _isNoted = true;
    }
}
