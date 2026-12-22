using System.Runtime.InteropServices;

namespace FulcrumFS;

/// <summary>
/// The map of unresolved files (the plan's 5.6): from each file that a lost file lists to the lost files that list it, which a housekeeping run
/// builds by reading every lost file, under either extension.
/// </summary>
/// <remarks>
/// <para>
/// <b>Its three jobs.</b> It tells a resolution which lost files have to wait: one that lists a file which another lost file lists and which is not
/// old enough yet. It keeps a file indeterminate while any lost file still lists it, which a run under a backup policy reports (phase 3). And it
/// tidies lost files whose files have gone: a deletion that a run carries out flags the lost files that list the file (see
/// <see cref="GetListers"/>; the run keeps the flags, for its session), and the consume step deletes a flagged lost file once none of its files
/// is still in the files directory.</para>
/// <para>
/// <b>Memory.</b> It holds one entry for each file that a lost file lists, which in normal use is a handful. It is the one place where a run's
/// memory is not bounded: about 40 MB for a million unresolved files, which only a large backlog with no resolver produces.</para>
/// <para>
/// The type is not thread-safe: a run builds and reads it inside its steps.</para>
/// </remarks>
internal sealed class RepoUnresolvedFiles
{
    private readonly List<LostFile> _lostFiles = [];

    // The first entry of each file, and the entries, each with the next entry of the same file, or -1 after the last.
    private readonly Dictionary<Guid, int> _first = [];
    private readonly List<(int LostFile, int Next)> _entries = [];

    /// <summary>
    /// Gets the number of lost files in the map, under the indexes from zero up to it.
    /// </summary>
    public int LostFileCount => _lostFiles.Count;

    /// <summary>
    /// Gets the number of distinct files that the lost files in the map list.
    /// </summary>
    public int FileCount => _first.Count;

    /// <summary>
    /// Gets the lost files in the map, by their indexes, to read and to mark.
    /// </summary>
    public Span<LostFile> LostFiles => CollectionsMarshal.AsSpan(_lostFiles);

    /// <summary>
    /// Adds a lost file, whose lines are then added with <see cref="Add"/>, and returns its index.
    /// </summary>
    public int AddLostFile(JournalLostFileName name)
    {
        _lostFiles.Add(new LostFile(name));
        return _lostFiles.Count - 1;
    }

    /// <summary>
    /// Notes that a lost file lists a file. A lost file that lists the same file twice in a row, as an add and a deletion of it do, is noted once.
    /// </summary>
    public void Add(Guid fileGuid, int lostFile)
    {
        ref int first = ref CollectionsMarshal.GetValueRefOrAddDefault(_first, fileGuid, out bool exists);

        if (exists && _entries[first].LostFile == lostFile)
            return;

        _entries.Add((lostFile, exists ? first : -1));
        first = _entries.Count - 1;
    }

    /// <summary>
    /// Gets the indexes of the lost files that list a file, the one added last first. A lost file that lists the file twice, apart, comes twice.
    /// </summary>
    public Listers GetListers(Guid fileGuid) => new(this, _first.TryGetValue(fileGuid, out int first) ? first : -1);

    /// <summary>
    /// Gets the files that the lost files in the map list (see <see cref="GetListers"/> for the lost files that list each).
    /// </summary>
    public Dictionary<Guid, int>.KeyCollection Files => _first.Keys;

    /// <summary>
    /// Empties the map.
    /// </summary>
    public void Clear()
    {
        _lostFiles.Clear();
        _first.Clear();
        _entries.Clear();
    }

    /// <summary>
    /// Empties the map once the run is done with it, and gives back the memory that a large one took.
    /// </summary>
    public void ClearAndTrim()
    {
        _lostFiles.ClearAndTrim();
        _first.ClearAndTrim();
        _entries.ClearAndTrim();
    }

    /// <summary>
    /// A lost file in the map, with what the run found out about it.
    /// </summary>
    public struct LostFile(JournalLostFileName name)
    {
        /// <summary>
        /// Gets the name of the lost file.
        /// </summary>
        public readonly JournalLostFileName Name => name;

        /// <summary>
        /// Gets or sets a value indicating whether the lost file has been lost for at least the longest database commit: no database commit of its
        /// transaction can still land.
        /// </summary>
        public bool IsOldEnough { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the lost file is to be resolved: it is old enough, and no late commit is noted for its transaction.
        /// </summary>
        public bool IsDue { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the lost file has to wait for a later run: a file that it lists can still come to be referenced.
        /// </summary>
        public bool IsWaiting { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the lost file is gone: it was resolved.
        /// </summary>
        public bool IsGone { get; set; }
    }

    /// <summary>
    /// The indexes of the lost files that list a file (see <see cref="GetListers"/>), as an enumerable that allocates nothing.
    /// </summary>
    public struct Listers
    {
        private readonly RepoUnresolvedFiles _map;
        private int _next;

        internal Listers(RepoUnresolvedFiles map, int first)
        {
            _map = map;
            _next = first;
        }

        /// <summary>
        /// Gets the index of the current lost file.
        /// </summary>
        public int Current { get; private set; }

        /// <summary>
        /// Returns the enumerator, which is this value.
        /// </summary>
        public readonly Listers GetEnumerator() => this;

        /// <summary>
        /// Moves to the next lost file that lists the file.
        /// </summary>
        public bool MoveNext()
        {
            if (_next < 0)
                return false;

            (Current, _next) = _map._entries[_next];
            return true;
        }
    }
}
