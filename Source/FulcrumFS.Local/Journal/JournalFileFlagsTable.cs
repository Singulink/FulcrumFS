namespace FulcrumFS.Journal;

/// <summary>
/// The flags that the journal gives files, for an enumeration: filled once by the reading at its start (see <see cref="JournalFileFlagsReader"/>), and then
/// only looked up.
/// </summary>
/// <remarks>
/// <para>
/// An enumeration holds the table for as long as it goes on, which can be hours, and a repository can have millions of deletions that wait, so an entry
/// is as small as it can be: the GUID of the file and one byte. The entries are added in the order they come, a file that is named more than once having
/// an entry for each time, and <see cref="Complete"/> sorts them, puts those of one file together, and gives back what the table has too much. A look is
/// then a binary search.</para>
/// <para>
/// The type is not thread-safe while it is filled. Once it is complete nothing changes it, and any number of threads can look.</para>
/// </remarks>
internal sealed class JournalFileFlagsTable
{
    private const int MinCapacity = 256;

    // The files and the flags of each, under the same index. Sorted by file, with one entry for each, once the table is complete.
    private Guid[] _files = [];
    private JournalFileFlags[] _flags = [];
    private int _count;
    private bool _isComplete;

    /// <summary>
    /// Gets the files that have a flag, in the order of their GUIDs.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table is not complete.</exception>
    public ReadOnlySpan<Guid> Files
    {
        get {
            EnsureComplete();
            return _files.AsSpan(0, _count);
        }
    }

    /// <summary>
    /// Makes room for a number of further entries.
    /// </summary>
    public void EnsureRoom(int count)
    {
        int needed = checked(_count + count);

        if (needed > _files.Length)
            Resize(needed);
    }

    /// <summary>
    /// Adds a flag to those of a file.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table is complete.</exception>
    public void Add(Guid fileGuid, JournalFileFlags flag)
    {
        if (_isComplete)
            throw new InvalidOperationException("The table of the flags is complete.");

        // By half, and not twofold: the arrays are copied while they grow, and the old and the new are in memory together.
        if (_count == _files.Length)
            Resize(Math.Max(MinCapacity, checked(_count + (_count / 2))));

        _files[_count] = fileGuid;
        _flags[_count] = flag;
        _count++;
    }

    /// <summary>
    /// Ends the filling of the table, which can be looked up from then on.
    /// </summary>
    public void Complete()
    {
        if (_isComplete)
            return;

        var files = _files.AsSpan(0, _count);
        var flags = _flags.AsSpan(0, _count);

        files.Sort(flags);
        int count = 0;

        for (int i = 0; i < files.Length; i++)
        {
            if (count > 0 && files[count - 1] == files[i])
            {
                flags[count - 1] |= flags[i];
                continue;
            }

            files[count] = files[i];
            flags[count] = flags[i];
            count++;
        }

        _count = count;
        Resize(count);

        _isComplete = true;
    }

    /// <summary>
    /// Gets the flags of a file: all that were added for it, and <see cref="JournalFileFlags.None"/> for a file that none was added for.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table is not complete.</exception>
    public JournalFileFlags Get(Guid fileGuid)
    {
        EnsureComplete();

        int index = Array.BinarySearch(_files, 0, _count, fileGuid);
        return index < 0 ? JournalFileFlags.None : _flags[index];
    }

    private void Resize(int capacity)
    {
        Array.Resize(ref _files, capacity);
        Array.Resize(ref _flags, capacity);
    }

    private void EnsureComplete()
    {
        if (!_isComplete)
            throw new InvalidOperationException("The table of the flags is still being filled.");
    }
}
