namespace FulcrumFS;

/// <summary>
/// What an enumeration reads of the journal at its start for the flags of its entries (the plan's section 13), and the watch of the files that are added
/// while it lists the groups. The caller disposes it when the enumeration ends, which stops the watch.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it says of a group</b> (<see cref="Get"/>) is what the journal said when it was read, and <see cref="JournalFileFlags.Indeterminate"/> as well
/// for a file that a transaction added since. Each flag it gives was true at some moment between the start of the enumeration and the look: a file that
/// the journal named then was as it said, and an added one is indeterminate when it is added. What happens to a file after its state was read, a
/// commit, a deletion, a rollback, a loss or a resolution, does not change what it says.</para>
/// <para>
/// <b>It holds only while the session under which the journal was read goes on</b> (<see cref="ThrowIfSessionEnded"/>). The watch sees the adds of
/// this instance alone. Once that session has ended, another instance may own the repository, and a file that it adds would be listed with no flag,
/// which an application takes for a file that nothing is adding: the enumeration looks before it gives each entry, and stops.</para>
/// <para>
/// The whole-file delete marker is not here: it is in the group, and the enumeration looks for it there.</para>
/// </remarks>
internal sealed class RepoFileFlags : IDisposable
{
    private readonly JournalEngine _journal;
    private readonly JournalSession _session;
    private readonly Dictionary<Guid, JournalFileFlags> _flags;
    private readonly JournalAddWatch _addWatch;

    internal RepoFileFlags(JournalEngine journal, JournalSession session, Dictionary<Guid, JournalFileFlags> flags, JournalAddWatch addWatch)
    {
        _journal = journal;
        _session = session;
        _flags = flags;
        _addWatch = addWatch;
    }

    /// <summary>
    /// Gets the number of files that the journal named with a flag when it was read.
    /// </summary>
    public int Count => _flags.Count;

    /// <summary>
    /// Gets the flags of a file: those the journal gave it when it was read, and <see cref="JournalFileFlags.Indeterminate"/> if a transaction has added
    /// it since.
    /// </summary>
    /// <exception cref="OutOfMemoryException">A file added since could not be noted for want of memory (see <see cref="JournalAddWatch"/>).</exception>
    public JournalFileFlags Get(Guid fileGuid)
    {
        _flags.TryGetValue(fileGuid, out var flags);

        if ((flags & JournalFileFlags.Indeterminate) is 0 && _addWatch.Contains(fileGuid))
            flags |= JournalFileFlags.Indeterminate;

        return flags;
    }

    /// <summary>
    /// Throws if the session under which the journal was read has ended: a volatile read. The enumeration calls it for the groups of each listing,
    /// after it has listed them and before it gives one, so that a group it gives was listed while the session went on.
    /// </summary>
    /// <exception cref="IOException">The session has ended.</exception>
    public void ThrowIfSessionEnded()
    {
        if (_session.IsEnded)
        {
            throw new IOException(
                "The repository's session ended while its files were being enumerated, so what the enumeration read of their state may no longer " +
                "hold: another instance may own the repository by now. Enumerate again.");
        }
    }

    /// <summary>
    /// Stops the watch of added files.
    /// </summary>
    public void Dispose() => _journal.StopWatchingAdds(_addWatch);
}
