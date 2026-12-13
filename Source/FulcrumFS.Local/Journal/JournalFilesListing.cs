namespace FulcrumFS.Journal;

/// <summary>
/// One listing of every file that the flags of an enumeration are read from (see <see cref="JournalFileFlagsReader"/>): the input of the journal
/// directory, the lost files, and the waiting files of every day folder. A reader that holds no lock lists them, reads what it listed, and lists them
/// again, and two listings that are equal show that no such file was created, moved or deleted in between (see <see cref="IsSameAs"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why two equal listings are enough.</b> A line goes from one file of the journal to another in one way only: it is written into a file that is
/// created or moved into place, and the file it was in is deleted afterwards, or is left over by its number. A run writes its carry, its lost files and
/// its waiting files so, carries a waiting file out into the next carry so, and moves a lost file or a waiting file to a new name; a resolution moves a
/// waiting file into place before it deletes the lost file. Nothing rewrites a file in place, and no name is used twice. So a reading of the files of
/// one listing, made while nothing of the next listing differs from it, reads every line where it was during the whole reading, except what was
/// appended to a segment after its length was fixed. A single listing cannot tell a file that was moved from one that was deleted, and a reading that
/// read the input before a run carried a waiting file out, and the waiting file after, would find the lines of that file in neither place.</para>
/// <para>
/// A file of the journal directory that is left over by its number, and a temporary file, hold no line that is read, and are not compared. The type
/// is not thread-safe.</para>
/// </remarks>
internal sealed class JournalFilesListing
{
    private readonly List<JournalLostFileName> _lostFiles = [];
    private readonly List<JournalWaitingFileName> _waitingFiles = [];
    private readonly HashSet<JournalLostFileName> _lostFileSet = [];
    private readonly HashSet<JournalWaitingFileName> _waitingFileSet = [];
    private readonly List<DateTime> _days = [];

    private JournalListing? _journal;

    /// <summary>
    /// Gets the listing of the journal directory, whose input is read.
    /// </summary>
    /// <exception cref="InvalidOperationException">Nothing has been listed yet.</exception>
    public JournalListing Journal => _journal ?? throw new InvalidOperationException("Nothing has been listed yet.");

    /// <summary>
    /// Gets the lost files, under either extension, in the order of the listing.
    /// </summary>
    public IReadOnlyList<JournalLostFileName> LostFiles => _lostFiles;

    /// <summary>
    /// Gets the waiting files of every day folder, by the dates of the folders and then in the order of the listing of each.
    /// </summary>
    public IReadOnlyList<JournalWaitingFileName> WaitingFiles => _waitingFiles;

    /// <summary>
    /// Lists the files of a journal, in the place of what was listed before: the journal directory, the directory of the lost files, and each day
    /// folder of the waiting files. A day folder that is gone by the time it is listed holds nothing.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The journal directory, or the directory of the lost files or of the waiting files, is not there.
    /// </exception>
    /// <exception cref="IOException">A directory could not be listed.</exception>
    /// <exception cref="UnauthorizedAccessException">A directory could not be listed for want of access.</exception>
    public void Read(JournalDirectory directory)
    {
        _journal = JournalListing.Read(directory.Directory);

        _lostFiles.Clear();
        directory.ListLostFiles(_lostFiles);

        _days.Clear();
        _waitingFiles.Clear();
        directory.ListWaitingDays(_days);
        _days.Sort();

        foreach (var day in _days)
            directory.ListWaitingFiles(day, _waitingFiles);

        _lostFileSet.Clear();
        _lostFileSet.UnionWith(_lostFiles);
        _waitingFileSet.Clear();
        _waitingFileSet.UnionWith(_waitingFiles);
    }

    /// <summary>
    /// Returns whether this listing found the same files as another: the same input of the journal directory, the same lost files and the same waiting
    /// files.
    /// </summary>
    /// <exception cref="InvalidOperationException">One of the two has listed nothing yet.</exception>
    public bool IsSameAs(JournalFilesListing other)
    {
        return Journal.Input.SequenceEqual(other.Journal.Input) && _lostFileSet.SetEquals(other._lostFileSet) &&
            _waitingFileSet.SetEquals(other._waitingFileSet);
    }
}
