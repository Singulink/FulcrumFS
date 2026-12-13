using System.IO.Enumeration;

namespace FulcrumFS.Journal;

/// <summary>
/// The journal directory of a repository: where the files of the journal are, and how the lost files and the waiting files are listed.
/// </summary>
/// <remarks>
/// <para>
/// The segments, the carry and the temporary files are in the journal directory itself (see <see cref="JournalListing"/> for how they are listed
/// and which of them are input). A lost transaction has a file of its own in <c>lost/</c>, and the finished deletions that wait for the removal
/// rule are in <c>waiting/{yyyyMMdd}/</c>, the folder of the date of the time in their name, so that a run can rule waiting files out by date
/// without listing them.</para>
/// <para>
/// This class does the file system work only. It takes no lock and makes no ownership check: whoever calls it says what covers the call.</para>
/// </remarks>
internal sealed class JournalDirectory
{
    private const string DirectoryName = "journal";
    private const string LostDirectoryName = "lost";
    private const string WaitingDirectoryName = "waiting";

    private static readonly EnumerationOptions _listOptions = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalDirectory"/> class for the repository with the specified base directory.
    /// </summary>
    public JournalDirectory(IAbsoluteDirectoryPath baseDirectory)
    {
        Directory = baseDirectory.CombineDirectory(DirectoryName, PathOptions.None);
        LostDirectory = Directory.CombineDirectory(LostDirectoryName, PathOptions.None);
        WaitingDirectory = Directory.CombineDirectory(WaitingDirectoryName, PathOptions.None);
    }

    /// <summary>
    /// Gets the journal directory.
    /// </summary>
    public IAbsoluteDirectoryPath Directory { get; }

    /// <summary>
    /// Gets the directory that holds the lost files, <c>journal/lost/</c>: one file for each lost transaction, which a run writes.
    /// </summary>
    public IAbsoluteDirectoryPath LostDirectory { get; }

    /// <summary>
    /// Gets the directory that holds the waiting files, <c>journal/waiting/</c>, in a folder for each day: the finished deletions that wait for
    /// the removal rule.
    /// </summary>
    public IAbsoluteDirectoryPath WaitingDirectory { get; }

    /// <summary>
    /// Gets the path of a segment or a carry relative to the base directory of the repository, with <c>/</c> as the separator, such as
    /// <c>journal/0000000042.log</c>: the form in which a file of the journal is named to the application.
    /// </summary>
    public static string GetRelativePath(JournalFileName name) => $"{DirectoryName}/{name}";

    /// <summary>
    /// Gets the path of a lost file relative to the base directory of the repository, with <c>/</c> as the separator, such as
    /// <c>journal/lost/4f9c2a7d31b8e605.20261111T020004Z.lost</c>.
    /// </summary>
    public static string GetRelativePath(JournalLostFileName name) => $"{DirectoryName}/{LostDirectoryName}/{name}";

    /// <summary>
    /// Gets the path of a waiting file relative to the base directory of the repository, with <c>/</c> as the separator, in the day folder of the
    /// time in its name, such as <c>journal/waiting/20261111/20261111T020004Z.0000000041.del</c>.
    /// </summary>
    public static string GetRelativePath(JournalWaitingFileName name)
    {
        Span<char> day = stackalloc char[JournalTime.DateLength];
        JournalTime.Format(name.Time, day);

        return $"{DirectoryName}/{WaitingDirectoryName}/{(ReadOnlySpan<char>)day}/{name}";
    }

    /// <summary>
    /// Creates the journal directory and the directories of the lost files and the waiting files if they do not exist, and flushes their creation
    /// to disk.
    /// </summary>
    public void Create()
    {
        Directory.Create();
        LostDirectory.Create();
        WaitingDirectory.Create();

        DurableIO.FlushDirectory(LostDirectory);
        DurableIO.FlushDirectory(WaitingDirectory);
        DurableIO.FlushDirectory(Directory);
        DurableIO.FlushDirectory(Directory.ParentDirectory!);
    }

    /// <summary>
    /// Gets the path of the day folder of the waiting files for the specified date, <c>waiting/{yyyyMMdd}/</c>.
    /// </summary>
    public IAbsoluteDirectoryPath GetWaitingDayFolder(DateTime date)
    {
        Span<char> name = stackalloc char[JournalTime.DateLength];
        JournalTime.Format(date, name);

        return WaitingDirectory.CombineDirectory(name, PathOptions.None);
    }

    /// <summary>
    /// Adds the dates of the day folders of the waiting files to a list. A name that is not exactly a date as the repository writes it is left
    /// out, as is every file. No folder is opened.
    /// </summary>
    /// <exception cref="IOException">The directory of the waiting files could not be listed.</exception>
    public void ListWaitingDays(List<DateTime> destination)
    {
        var dates = new FileSystemEnumerable<DateTime>(WaitingDirectory.PathExport, static (ref entry) => ParseWaitingDay(ref entry), _listOptions)
        {
            ShouldIncludePredicate = static (ref entry) => entry.IsDirectory && IsWaitingDay(entry.FileName),
        };

        foreach (var date in dates)
            destination.Add(date);
    }

    /// <summary>
    /// Adds the names of the waiting files in the day folder of the specified date to a list, and returns the number of other entries of the
    /// folder: names the repository did not write there, which are not acted on and keep the folder from being removed. A day folder that is not
    /// there has neither.
    /// </summary>
    /// <remarks>
    /// A waiting file is in the folder of the date of the time in its name. A name with another date is not one the repository wrote there.
    /// </remarks>
    /// <exception cref="IOException">The folder could not be listed.</exception>
    public int ListWaitingFiles(DateTime date, List<JournalWaitingFileName> destination)
    {
        var day = date.Date;
        int others = 0;

        try
        {
            var names = new FileSystemEnumerable<JournalWaitingFileName>(
                GetWaitingDayFolder(day).PathExport, static (ref entry) => ParseWaitingFile(ref entry), _listOptions);

            foreach (var name in names)
            {
                if (name != default && name.Time.Date == day)
                    destination.Add(name);
                else
                    others++;
            }
        }
        catch (DirectoryNotFoundException) when (WaitingDirectory.Exists)
        {
            // A run removed the folder, or nothing was ever filed on that date.
        }

        return others;
    }

    /// <summary>
    /// Adds the names of the lost files, under either extension, to a list, and counts every name of a lost file that the listing gives. A name that
    /// is not exactly one the repository writes is left out, as is every directory.
    /// </summary>
    /// <param name="destination">The list.</param>
    /// <param name="transactions">The transactions whose lost files are wanted, or <see langword="null"/> for every lost file.</param>
    /// <returns>The number of all the lost files and the earliest time in their names, whichever of them are wanted: a count of names, as the
    /// warning about indeterminate files takes it.</returns>
    /// <exception cref="IOException">The directory of the lost files could not be listed.</exception>
    public JournalLostFileCount ListLostFiles(List<JournalLostFileName> destination, HashSet<JournalTransactionId>? transactions = null)
    {
        var names = new FileSystemEnumerable<JournalLostFileName>(LostDirectory.PathExport, static (ref entry) => ParseLostFile(ref entry), _listOptions)
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory && JournalLostFileName.TryParse(entry.FileName, out _),
        };

        int count = 0;
        var oldest = DateTime.MaxValue;

        foreach (var name in names)
        {
            count++;

            if (name.Time < oldest)
                oldest = name.Time;

            if (transactions is null || transactions.Contains(name.Transaction))
                destination.Add(name);
        }

        return new JournalLostFileCount(count, count > 0 ? oldest : default);
    }

    /// <summary>
    /// Creates the day folder of the waiting files for the specified date if it is missing, and flushes its creation to disk.
    /// </summary>
    /// <remarks>
    /// Only a run files into a day folder and removes one, a resolution is a step of a run, and whatever else writes a waiting file does so
    /// between runs. So nothing can meet the removal of a folder at midnight.
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The directory of the waiting files cannot be reached.</exception>
    public IAbsoluteDirectoryPath CreateWaitingDayFolder(DateTime date)
    {
        // Creating a day folder creates every directory above it that is missing. If the directory of the waiting files itself is gone, the
        // volume is away or the repository has been removed, and creating the folder would bring back an empty journal.
        if (!WaitingDirectory.Exists)
            throw new DirectoryNotFoundException($"The journal directory '{WaitingDirectory.PathDisplay}' cannot be reached.");

        var folder = GetWaitingDayFolder(date);

        folder.Create();
        DurableIO.FlushDirectory(WaitingDirectory);

        return folder;
    }

    /// <summary>
    /// Removes the day folder of the waiting files for the specified date if it is empty, and returns <see langword="false"/> if it still holds
    /// something. A folder that is not there counts as removed.
    /// </summary>
    public bool TryRemoveWaitingDayFolder(DateTime date)
    {
        var folder = GetWaitingDayFolder(date);

        try
        {
            folder.Delete(recursive: false, ignoreNotFound: true);
            return true;
        }
        catch (IOException) when (folder.Exists)
        {
            // Not empty, or held open: it stays for a later run.
            return false;
        }
    }

    private static bool IsWaitingDay(ReadOnlySpan<char> name) => name.Length is JournalTime.DateLength && JournalTime.TryParse(name, out _);

    private static DateTime ParseWaitingDay(ref FileSystemEntry entry)
    {
        JournalTime.TryParse(entry.FileName, out var day);
        return day;
    }

    // The default value for a directory and for a name that is not one of a waiting file.
    private static JournalWaitingFileName ParseWaitingFile(ref FileSystemEntry entry)
    {
        JournalWaitingFileName name = default;

        if (!entry.IsDirectory)
            JournalWaitingFileName.TryParse(entry.FileName, out name);

        return name;
    }

    private static JournalLostFileName ParseLostFile(ref FileSystemEntry entry)
    {
        JournalLostFileName.TryParse(entry.FileName, out var name);
        return name;
    }
}

/// <summary>
/// The number of the lost files that a listing gave, under either extension, and the earliest time in their names (see
/// <see cref="JournalDirectory.ListLostFiles"/>).
/// </summary>
/// <param name="Count">The number of names of lost files.</param>
/// <param name="OldestTime">The earliest time in their names, in UTC; the default value if there is none.</param>
internal readonly record struct JournalLostFileCount(int Count, DateTime OldestTime)
{
    /// <summary>
    /// Gets how long the oldest lost file has been lost at the specified time, by the time in its name: zero if that time is ahead, and if there is
    /// no lost file.
    /// </summary>
    public TimeSpan GetOldestAge(DateTime utcNow) => Count > 0 && utcNow > OldestTime ? utcNow - OldestTime : TimeSpan.Zero;
}
