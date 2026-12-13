using System.Runtime.InteropServices;

namespace FulcrumFS.Journal;

/// <summary>
/// Reads what the files of the journal say of each file for the flags of an enumeration (the plan's section 13): the input, which is the carry that
/// counts and every segment above it, every lost file, and every waiting file in every day folder. It decides nothing and changes nothing.
/// </summary>
/// <remarks>
/// <para>
/// <b>Which line gives which flag.</b> A flag is given to the file that the line names, and the flags that several lines give one file add up.</para>
/// <list type="bullet">
/// <item><b>The input.</b> A <c>P</c> or a <c>Q</c> line of the carry gives <see cref="JournalFileFlags.PendingDeletion"/>. A <c>D</c> line gives it if
/// its transaction committed, and <see cref="JournalFileFlags.Indeterminate"/> if it is staged or lost; the deletions of a transaction that is not
/// staged, is being rolled back, was rolled back after a report or has ended are ignored. An <c>A</c> line gives
/// <see cref="JournalFileFlags.Indeterminate"/> if its transaction is not staged, staged, lost or being rolled back, which is every transaction that
/// has not finished, and <see cref="JournalFileFlags.PendingDeletion"/> if it was rolled back after a report, whose adds are deletions. The adds of a
/// committed transaction and of one that has ended give nothing.</item>
/// <item><b>A lost file</b>, under either extension, gives <see cref="JournalFileFlags.Indeterminate"/> to every file it lists, unless the input holds
/// a commit of its transaction, a late one or one that arrived while its lines were still in the journal: it is then read as the run reads it, as a
/// committed transaction, and each <c>D</c> line gives <see cref="JournalFileFlags.PendingDeletion"/>.</item>
/// <item><b>A waiting file</b>: each <c>D</c> and <c>S</c> line gives <see cref="JournalFileFlags.PendingDeletion"/>. A <c>K</c> line gives nothing:
/// the resolution kept the file.</item>
/// </list>
/// <para>
/// <b>What it does not read.</b> The set of files of unfinished transactions in memory is the caller's to add (<see cref="AddUnfinished"/>), and the
/// whole-file delete marker is in the group, where the enumeration looks for it.</para>
/// <para>
/// <b>Damage</b> is read as a run and a session start read it, and is listed for the caller to report (<see cref="DamagedJournalFiles"/>,
/// <see cref="DamagedLostFiles"/>, <see cref="DamagedWaitingFiles"/>). An input that holds damage can hide a state line of any of its transactions, and the
/// next session start makes every transaction that its readable lines leave unfinished lost, so every <c>A</c> and <c>D</c> line of a transaction that
/// is not staged or staged gives <see cref="JournalFileFlags.Indeterminate"/>. No line of a damaged lost file is read as committed, and a run writes
/// every line of a damaged waiting file into a lost file, so both give <see cref="JournalFileFlags.Indeterminate"/> to every well-formed line they hold.
/// </para>
/// <para>
/// <b>Failures.</b> The reading of the input fails as <see cref="JournalReader"/> fails, and a directory that cannot be listed fails it too. A lost file
/// or a waiting file that has gone since its directory was listed is passed over, by the rule a run goes by, and so is a waiting file whose day folder
/// has gone: it was consumed or resolved. Any other failure to read one fails the reading, so that no flag is left out for a file that could not be
/// read.</para>
/// <para>
/// <b>Without the lock.</b> Nothing here takes a lock or makes an ownership check. The owner reads while runs are held off, which keeps every file it
/// reads where it is, and lists each directory as it gets to it (<see cref="Read(Dictionary{Guid, JournalFileFlags}, CancellationToken)"/>). A reader
/// that holds no lock reads the files of a listing that it made first (<see cref="Read(Dictionary{Guid, JournalFileFlags}, JournalFilesListing,
/// CancellationToken)"/>), so that it can list again afterwards and tell whether a run moved a line from one file to another while it read (see
/// <see cref="JournalFilesListing"/>): a lost file or a waiting file that a run removes in the middle of it is passed over, and an input file that a run
/// deletes fails the reading of the input, and either is seen in the next listing.</para>
/// <para>
/// Each file is read through a buffer of a fixed size. The flags are the one thing that grows: one entry for each file that the journal names. The type
/// is not thread-safe.</para>
/// </remarks>
internal sealed class JournalFileFlagsReader : IDisposable
{
    // How many lines of the input are read between two looks at the cancellation token.
    private const int LinesPerCancellationCheck = 4096;

    private readonly JournalDirectory _directory;

    // The transactions of the input that committed, whose lost files are read as committed.
    private readonly HashSet<JournalTransactionId> _committed = [];

    private JournalRecordLineReader? _recordReader;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalFileFlagsReader"/> class for the journal directory of a repository. Nothing is read yet.
    /// </summary>
    public JournalFileFlagsReader(JournalDirectory directory)
    {
        _directory = directory;
    }

    /// <summary>
    /// Gets the files of the input that hold damage, which the caller reports.
    /// </summary>
    public List<JournalFileName> DamagedJournalFiles { get; } = [];

    /// <summary>
    /// Gets the lost files that hold damage, which the caller reports.
    /// </summary>
    public List<JournalLostFileName> DamagedLostFiles { get; } = [];

    /// <summary>
    /// Gets the waiting files that hold damage, which the caller reports.
    /// </summary>
    public List<JournalWaitingFileName> DamagedWaitingFiles { get; } = [];

    /// <summary>
    /// Adds the flags that the set of files of unfinished transactions gives (see <see cref="JournalEngine.CopyFilesTo"/>): every file in it is
    /// <see cref="JournalFileFlags.Indeterminate"/>, since the transaction that adds it has not finished, whether it is not staged, staged, lost with no
    /// lost file yet, or being rolled back.
    /// </summary>
    /// <param name="files">The set, as it was copied.</param>
    /// <param name="flags">The flags to add to.</param>
    public static void AddUnfinished(Dictionary<Guid, JournalFileStatus> files, Dictionary<Guid, JournalFileFlags> flags)
    {
        foreach (var fileGuid in files.Keys)
            Add(flags, fileGuid, JournalFileFlags.Indeterminate);
    }

    /// <summary>
    /// Reads the input, the lost files and the waiting files, and adds the flags they give to a dictionary.
    /// </summary>
    /// <param name="flags">The flags to add to.</param>
    /// <param name="cancellationToken">A token that stops the reading between two files, and every few thousand lines of the input. The first pass
    /// over the input and the reading of one lost file or waiting file are not stopped.</param>
    /// <exception cref="IOException">A directory of the journal could not be listed, a file of the input is gone, or a file could not be read.
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">A directory or a file of the journal could not be read for want of access.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public void Read(Dictionary<Guid, JournalFileFlags> flags, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadInput(flags, JournalListing.Read(_directory.Directory), cancellationToken);

        var names = new List<JournalLostFileName>();
        _directory.ListLostFiles(names);

        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadLostFile(flags, name);
        }

        ReadWaitingFiles(flags, cancellationToken);
    }

    /// <summary>
    /// Reads the input, the lost files and the waiting files of a listing made before, and adds the flags they give to a dictionary: a file that is
    /// gone is passed over as <see cref="Read(Dictionary{Guid, JournalFileFlags}, CancellationToken)"/> passes it over, and nothing is listed.
    /// </summary>
    /// <param name="flags">The flags to add to.</param>
    /// <param name="listing">The listing whose files are read.</param>
    /// <param name="cancellationToken">A token that stops the reading between two files, and every few thousand lines of the input. The first pass
    /// over the input and the reading of one lost file or waiting file are not stopped.</param>
    /// <exception cref="IOException">A file of the input is gone, or a file could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A file of the journal could not be read for want of access.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public void Read(Dictionary<Guid, JournalFileFlags> flags, JournalFilesListing listing, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadInput(flags, listing.Journal, cancellationToken);

        foreach (var name in listing.LostFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadLostFile(flags, name);
        }

        foreach (var name in listing.WaitingFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadWaitingFile(flags, name, _directory.GetWaitingDayFolder(name.Time));
        }
    }

    /// <summary>
    /// Gives the buffer of the reader of lost files and waiting files back to the pool.
    /// </summary>
    public void Dispose()
    {
        _recordReader?.Dispose();
        _recordReader = null;
    }

    private static void Add(Dictionary<Guid, JournalFileFlags> flags, Guid fileGuid, JournalFileFlags flag)
    {
        CollectionsMarshal.GetValueRefOrAddDefault(flags, fileGuid, out _) |= flag;
    }

    // The flag that a line of the input gives its file, by the state that the first pass gave its transaction from the whole input.
    private static JournalFileFlags GetFlag(in JournalSegmentLine line, JournalReadState state, bool isDamaged)
    {
        return line.Kind switch
        {
            JournalSegmentLineKind.ReleasedDeletion or JournalSegmentLineKind.ReportedDeletion => JournalFileFlags.PendingDeletion,

            JournalSegmentLineKind.Add => state switch
            {
                JournalReadState.NotStaged or JournalReadState.Staged or JournalReadState.Lost or JournalReadState.RollingBack =>
                    JournalFileFlags.Indeterminate,
                JournalReadState.RolledBackAfterReport => JournalFileFlags.PendingDeletion,
                _ => JournalFileFlags.None,
            },

            JournalSegmentLineKind.Delete => state switch
            {
                JournalReadState.Committed => JournalFileFlags.PendingDeletion,
                JournalReadState.Staged or JournalReadState.Lost => JournalFileFlags.Indeterminate,

                // Damage can hide the S of a transaction that the next session start makes lost.
                JournalReadState.NotStaged when isDamaged => JournalFileFlags.Indeterminate,
                _ => JournalFileFlags.None,
            },

            _ => JournalFileFlags.None,
        };
    }

    // A lost file or a waiting file that is gone was consumed or resolved: the run's rule, with the directory of the lost files or of the waiting files
    // as the one that has to be there, since a run removes a day folder that it has emptied. A name whose directory is gone too is not that, and fails.
    private static bool IsGone(Exception ex, IAbsoluteDirectoryPath directory)
    {
        return ex is FileDeletePendingException || (ex is FileNotFoundException or DirectoryNotFoundException && directory.Exists);
    }

    private void ReadInput(Dictionary<Guid, JournalFileFlags> flags, JournalListing listing, CancellationToken cancellationToken)
    {
        using var reader = new JournalReader(listing);
        reader.ReadStates();

        bool isDamaged = reader.IsDamaged;

        if (isDamaged)
            DamagedJournalFiles.AddRange(reader.GetDamagedFiles());

        foreach (var (id, status) in reader.Transactions)
        {
            if (status.State is JournalReadState.Committed or JournalReadState.LateCommit)
                _committed.Add(id);
        }

        int linesToCheck = LinesPerCancellationCheck;

        while (reader.TryReadLine(out var line, out var status))
        {
            if (--linesToCheck is 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                linesToCheck = LinesPerCancellationCheck;
            }

            var flag = GetFlag(line, status.State, isDamaged);

            if (flag is not JournalFileFlags.None)
                Add(flags, line.FileGuid, flag);
        }
    }

    private void ReadLostFile(Dictionary<Guid, JournalFileFlags> flags, JournalLostFileName name)
    {
        if (!TryOpen(name.GetFile(_directory.LostDirectory), _directory.LostDirectory, out var reader))
            return;

        try
        {
            // No line of a damaged lost file is read as committed: a resolution puts each of its well-formed lines to the database.
            bool isCommitted = !reader.IsDamaged && _committed.Contains(name.Transaction);

            if (reader.IsDamaged)
                DamagedLostFiles.Add(name);

            while (reader.TryRead(out var line))
            {
                if (!isCommitted)
                    Add(flags, line.FileGuid, JournalFileFlags.Indeterminate);
                else if (line.Kind is JournalLineKind.Delete)
                    Add(flags, line.FileGuid, JournalFileFlags.PendingDeletion);
            }
        }
        finally
        {
            reader.Close();
        }
    }

    private void ReadWaitingFiles(Dictionary<Guid, JournalFileFlags> flags, CancellationToken cancellationToken)
    {
        var days = new List<DateTime>();
        var names = new List<JournalWaitingFileName>();

        _directory.ListWaitingDays(days);

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            names.Clear();
            _directory.ListWaitingFiles(day, names);

            var folder = _directory.GetWaitingDayFolder(day);

            foreach (var name in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadWaitingFile(flags, name, folder);
            }
        }
    }

    private void ReadWaitingFile(Dictionary<Guid, JournalFileFlags> flags, JournalWaitingFileName name, IAbsoluteDirectoryPath folder)
    {
        if (!TryOpen(name.GetFile(folder), _directory.WaitingDirectory, out var reader))
            return;

        try
        {
            // A run writes every line of a damaged waiting file into a lost file.
            bool isDamaged = reader.IsDamaged;

            if (isDamaged)
                DamagedWaitingFiles.Add(name);

            while (reader.TryRead(out var line))
            {
                if (isDamaged)
                    Add(flags, line.FileGuid, JournalFileFlags.Indeterminate);
                else if (line.Kind is JournalLineKind.Delete or JournalLineKind.Stuck)
                    Add(flags, line.FileGuid, JournalFileFlags.PendingDeletion);
            }
        }
        finally
        {
            reader.Close();
        }
    }

    // Opens a lost file or a waiting file, and returns false if it is gone.
    private bool TryOpen(IAbsoluteFilePath file, IAbsoluteDirectoryPath directory, [NotNullWhen(true)] out JournalRecordLineReader? reader)
    {
        reader = _recordReader ??= new JournalRecordLineReader();

        try
        {
            reader.Open(file);
            return true;
        }
        catch (Exception ex) when (IsGone(ex, directory))
        {
            reader = null;
            return false;
        }
    }
}
