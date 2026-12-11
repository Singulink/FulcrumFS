using System.IO.Enumeration;

namespace FulcrumFS.Journal;

/// <summary>
/// One listing of the journal directory, and what the numbers of its files say: which carry counts, which files are the input of a reader, which
/// are left over, and which numbers the next segment and the next carry take.
/// </summary>
/// <remarks>
/// <para>
/// <b>The numbering.</b> The carry that counts is the one with the highest number. The input of a reader is that carry and every segment numbered
/// above it. A segment or a carry numbered at or below that carry is left over, and is deleted when it can be. A new segment takes the number above
/// the highest of the segments and carries of the listing, and a carry takes the highest number of the files it was written from, which is the
/// highest number of the listing. So the highest number in the directory never falls, and no number is used twice.</para>
/// <para>
/// <b>Nothing is decided from the number of a file but which files are input and which are left over.</b> A listing is taken once and does not
/// change: what is created in the directory afterwards is not in it. A session start lists before it reads, and a run lists before its cut, so the
/// segment that the cut closes is in the run's input and the one that the cut creates is not.</para>
/// <para>
/// <b>What this type does not do.</b> It confirms nothing about ownership. The three deletions here change the repository by path, and the
/// ownership check that covers each is the caller's. What it does make sure of is the order: the input is deleted only against the writer of a
/// carry that was written from it and moved into place (<see cref="DeleteInput"/>). Only the files of the journal directory itself are listed:
/// the lost files and the waiting files are in directories of their own.</para>
/// <para>
/// Names are parsed strictly: a name the repository did not write is in no part of the listing and is never deleted.</para>
/// </remarks>
internal sealed class JournalListing
{
    private static readonly EnumerationOptions _listOptions = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    private readonly List<JournalFileName> _input = [];
    private readonly List<JournalFileName> _leftovers = [];
    private readonly List<string> _temporaryFiles = [];

    private JournalListing(IAbsoluteDirectoryPath directory, List<Entry> entries)
    {
        Directory = directory;

        foreach (var entry in entries)
        {
            if (entry.TemporaryFile is not null)
            {
                _temporaryFiles.Add(entry.TemporaryFile);
                continue;
            }

            HighestNumber = Math.Max(HighestNumber, entry.Name.Number);

            if (entry.Name.Kind is JournalFileKind.Carry)
                CarryNumber = Math.Max(CarryNumber, entry.Name.Number);
        }

        foreach (var entry in entries)
        {
            if (entry.TemporaryFile is not null)
                continue;

            var name = entry.Name;

            if (name.Kind is JournalFileKind.Segment ? name.Number > CarryNumber : name.Number == CarryNumber)
                _input.Add(name);
            else
                _leftovers.Add(name);
        }

        // The order of the input is the order its lines were written in: the carry, which holds what was pending in everything up to its number,
        // and then the segments by their numbers.
        _input.Sort(static (x, y) => x.Kind != y.Kind ? (x.Kind is JournalFileKind.Carry ? -1 : 1) : x.Number.CompareTo(y.Number));
        _leftovers.Sort(static (x, y) => x.Number != y.Number ? x.Number.CompareTo(y.Number) : x.Kind.CompareTo(y.Kind));
    }

    /// <summary>
    /// Gets the journal directory that was listed.
    /// </summary>
    public IAbsoluteDirectoryPath Directory { get; }

    /// <summary>
    /// Gets a value indicating whether the listing holds a carry.
    /// </summary>
    public bool HasCarry => CarryNumber > 0;

    /// <summary>
    /// Gets the number of the carry that counts, which is the highest number a carry of the listing has; zero if the listing holds no carry.
    /// </summary>
    public long CarryNumber { get; }

    /// <summary>
    /// Gets the highest number that a segment or a carry of the listing has; zero if it holds neither.
    /// </summary>
    public long HighestNumber { get; }

    /// <summary>
    /// Gets the input of a reader, in the order it is read: the carry that counts, if there is one, and then every segment numbered above it, by
    /// number.
    /// </summary>
    public IReadOnlyList<JournalFileName> Input => _input;

    /// <summary>
    /// Gets what is left over, by number: every segment numbered at or below the carry that counts, and every carry numbered below it.
    /// </summary>
    public IReadOnlyList<JournalFileName> Leftovers => _leftovers;

    /// <summary>
    /// Gets the names of the temporary files of the listing: what an interrupted write of a carry, a lost file or a waiting file left.
    /// </summary>
    public IReadOnlyList<string> TemporaryFiles => _temporaryFiles;

    /// <summary>
    /// Gets a value indicating whether the listing holds no segment and no carry, as in a repository that was just created: there is nothing to
    /// read and no carry to write, and the first segment takes the number 1.
    /// </summary>
    public bool IsEmpty => HighestNumber is 0;

    /// <summary>
    /// Gets a value indicating whether the input is one carry with nothing above it. A session start wrote that carry and stopped before it created
    /// its segment: the carry holds that start's decisions already and is used as it is, and no carry is written from it, whose number it would
    /// take.
    /// </summary>
    public bool IsCarryOnly => HasCarry && _input.Count is 1;

    /// <summary>
    /// Gets the number that the next segment takes: the number above the highest of the segments and carries of the listing, and 1 for a listing
    /// that holds neither.
    /// </summary>
    public long NextSegmentNumber => HighestNumber + 1;

    /// <summary>
    /// Gets the number that a carry written from the input takes: the highest number of the files it is written from.
    /// </summary>
    /// <exception cref="InvalidOperationException">The listing is empty, or its input is one carry with nothing above it: no carry is written from
    /// either.</exception>
    public long NextCarryNumber
    {
        get {
            EnsureCarryCanBeWritten();
            return HighestNumber;
        }
    }

    /// <summary>
    /// Lists a journal directory.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The journal directory is not there.</exception>
    /// <exception cref="IOException">The directory could not be listed.</exception>
    public static JournalListing Read(IAbsoluteDirectoryPath journalDirectory)
    {
        var listed = new FileSystemEnumerable<Entry>(journalDirectory.PathExport, static (ref entry) => GetEntry(ref entry), _listOptions)
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory && IsListed(entry.FileName),
        };

        var entries = new List<Entry>();

        foreach (var entry in listed)
            entries.Add(entry);

        return new JournalListing(journalDirectory, entries);
    }

    /// <summary>
    /// Creates the listing that a journal directory with files of the specified names gives. Nothing is read from the directory.
    /// </summary>
    public static JournalListing FromFileNames(IAbsoluteDirectoryPath journalDirectory, IEnumerable<string> fileNames)
    {
        var entries = new List<Entry>();

        foreach (string fileName in fileNames)
        {
            if (IsListed(fileName))
                entries.Add(GetEntry(fileName));
        }

        return new JournalListing(journalDirectory, entries);
    }

    /// <summary>
    /// Deletes the input, which a caller does once the carry that was written from it is in place under <see cref="NextCarryNumber"/>: the carry
    /// that counted and the segments that were read are then numbered at or below the new carry, and left over.
    /// </summary>
    /// <param name="carry">The writer of the carry that was written from this listing's input and has been moved into place
    /// (<see cref="JournalCarryWriter.TryMoveIntoPlace"/> returned <see cref="FileMoveStatus.Moved"/>). It is what shows that the input is no
    /// longer what counts: without a carry in place above it, deleting the input would delete everything that is pending.</param>
    /// <returns>The number of files that could not be deleted. Each is left over by its number: it is never read again, and whoever lists the
    /// directory next finds it among the <see cref="Leftovers"/> and deletes it when it can be. Nothing has to be done about it.</returns>
    /// <remarks>
    /// <para>
    /// <b>This changes the repository by path, and the ownership check that covers it is the caller's.</b> A session start makes it before it moves
    /// its carry into place, and a run once more after that move.</para>
    /// <para>
    /// A file that is gone already counts as deleted, and so does one whose deletion is pending on Windows, which completes by itself. Whatever
    /// else a deletion comes to, a file in use and an error included, leaves the file over. Nothing is flushed: a deletion that a power loss
    /// undoes comes back as a file that is left over.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The carry was not written from this listing, or it has not been moved into place: it is not
    /// complete, it was never moved, or its move found the name taken or its temporary file gone. The input is still what counts, and nothing
    /// was deleted.</exception>
    public int DeleteInput(JournalCarryWriter carry)
    {
        if (!ReferenceEquals(carry.Listing, this))
            throw new InvalidOperationException("The carry was not written from the input of this listing, so the input is not deleted.");

        if (carry.File is null)
            throw new InvalidOperationException("The carry has not been moved into place, so the input is still what counts and is not deleted.");

        return Delete(_input);
    }

    /// <summary>
    /// Deletes what the listing found left over: every segment numbered at or below the carry that counts, and every carry numbered below it.
    /// </summary>
    /// <returns>The number of files that could not be deleted, which stay left over (see <see cref="DeleteInput"/>).</returns>
    /// <remarks>
    /// This changes the repository by path, and the ownership check that covers it is the caller's.
    /// </remarks>
    public int DeleteLeftovers() => Delete(_leftovers);

    /// <summary>
    /// Deletes the temporary files that the listing found, which a session start and a run do. What the caller writes after the listing was taken
    /// is not among them.
    /// </summary>
    /// <returns>The number of files that could not be deleted. They stay for whoever lists the directory next.</returns>
    /// <remarks>
    /// This changes the repository by path, and the ownership check that covers it is the caller's.
    /// </remarks>
    public int DeleteTemporaryFiles()
    {
        int left = 0;

        foreach (string name in _temporaryFiles)
        {
            if (!TryDelete(Directory.CombineFile(name, PathOptions.None)))
                left++;
        }

        return left;
    }

    private static bool IsListed(ReadOnlySpan<char> fileName) => JournalFileName.TryParse(fileName, out _) || JournalTemporaryFile.IsName(fileName);

    private static Entry GetEntry(ref FileSystemEntry entry) => GetEntry(entry.FileName);

    // Nothing is allocated for a segment or a carry. A temporary file is kept by its name.
    private static Entry GetEntry(ReadOnlySpan<char> fileName)
    {
        return JournalFileName.TryParse(fileName, out var name) ? new Entry(name, null) : new Entry(default, fileName.ToString());
    }

    private static bool TryDelete(IAbsoluteFilePath file)
    {
        try
        {
            return file.TryDelete().Status is FileDeleteStatus.Deleted or FileDeleteStatus.NotFound or FileDeleteStatus.DeletePending;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private int Delete(List<JournalFileName> files)
    {
        int left = 0;

        foreach (var name in files)
        {
            if (!TryDelete(name.GetFile(Directory)))
                left++;
        }

        return left;
    }

    private void EnsureCarryCanBeWritten()
    {
        if (IsEmpty)
            throw new InvalidOperationException("The journal holds no segment and no carry, so no carry is written from it.");

        if (IsCarryOnly)
            throw new InvalidOperationException("The input is one carry with nothing above it, which is used as it is: no carry is written from it.");
    }

    private readonly record struct Entry(JournalFileName Name, string? TemporaryFile);
}
