using System.IO.Enumeration;
using System.Text;

namespace FulcrumFS;

/// <summary>
/// A point in an upgrade at which a test may observe progress, hold the upgrade up, or throw from <see cref="RepoUpgrade.StepHook"/> to leave what a
/// stop at that point leaves. The name that goes with a step is that of the entry of the cleanup directory, of the lost file or the waiting file, or
/// of the touch that the step is about, and <see langword="null"/> for the others. The hook is never set in production use.
/// </summary>
internal enum RepoUpgradeStep
{
    /// <summary>
    /// The lock file of the cleanup directory is held, if there is a cleanup directory, and nothing has been changed.
    /// </summary>
    CleanupLockTaken,

    /// <summary>
    /// The info file is about to be rewritten to format version 3 with the flag that says an upgrade is under way. Not met when an upgrade that was
    /// under way is carried on.
    /// </summary>
    InfoFileWriting,

    /// <summary>
    /// The info file has been rewritten to format version 3 with the flag. From here no library of format version 1 or 2 opens the repository.
    /// </summary>
    InfoFileWritten,

    /// <summary>
    /// The directories that format version 3 needs and format version 2 lacks are there, and nothing has been converted yet.
    /// </summary>
    DirectoriesCreated,

    /// <summary>
    /// A listing of the cleanup directory begins.
    /// </summary>
    Listing,

    /// <summary>
    /// An entry of the cleanup directory has been read: probed with an exclusive open, and a journal read through that open. Nothing has been
    /// written for it.
    /// </summary>
    EntryRead,

    /// <summary>
    /// A lost file or a waiting file is about to be written to its temporary file in the journal directory.
    /// </summary>
    FileWriting,

    /// <summary>
    /// A lost file or a waiting file has been written to its temporary file and not flushed.
    /// </summary>
    FileWritten,

    /// <summary>
    /// A lost file or a waiting file has been flushed and not moved into place.
    /// </summary>
    FileFlushed,

    /// <summary>
    /// A lost file or a waiting file has been moved into place and its folder flushed. The entries whose lines it holds are still there.
    /// </summary>
    FileMoved,

    /// <summary>
    /// A touch is about to be created.
    /// </summary>
    TouchCreating,

    /// <summary>
    /// A touch has been created, or was there already, and the touched directory has not been flushed.
    /// </summary>
    TouchCreated,

    /// <summary>
    /// The touched directory has been flushed after the touches of a batch were created. The hints they replace are still there.
    /// </summary>
    TouchesFlushed,

    /// <summary>
    /// An entry of the cleanup directory whose lines are in place, or which has none, is about to be removed.
    /// </summary>
    EntryRemoving,

    /// <summary>
    /// An entry of the cleanup directory has been removed, or was gone.
    /// </summary>
    EntryRemoved,

    /// <summary>
    /// Every listing is done and nothing is left to convert. The lock file of the cleanup directory is about to be released and removed.
    /// </summary>
    CleanupLockRemoving,

    /// <summary>
    /// The cleanup directory, which holds nothing that is not recognized, is about to be removed.
    /// </summary>
    CleanupDirectoryRemoving,

    /// <summary>
    /// The cleanup directory has been removed, and the flag is still set.
    /// </summary>
    CleanupDirectoryRemoved,

    /// <summary>
    /// The flag that says an upgrade is under way is about to be cleared.
    /// </summary>
    InfoFileClearing,

    /// <summary>
    /// The flag has been cleared: the upgrade is complete.
    /// </summary>
    InfoFileCleared,
}

/// <summary>
/// The upgrade of a repository of format version 1 or 2 to format version 3, in place (the plan's section 12): the info file is rewritten, and each
/// entry of the cleanup directory is converted into what format version 3 keeps in its place. It only reads the state of the earlier format and runs
/// none of its behaviour.
/// </summary>
/// <remarks>
/// <para>
/// <b>Order.</b> Under the repository lock, which the caller holds, and the lock file of the cleanup directory, which this takes, since that is the
/// only lock that a cleaner of format version 2 takes:</para>
/// <list type="number">
/// <item>The info file is rewritten to format version 3 with the flag that says an upgrade is under way (<see cref="InfoFile.StartUpgrade"/>). From
/// here no library of format version 1 or 2 opens the repository, so a cleanup directory that is half converted is never read by one. The
/// directories that format version 3 needs and the earlier formats lack are created.</item>
/// <item>Each entry is converted by the table of the plan (see <see cref="RepoUpgradeEntryKind"/>): what is written is flushed, and moved into place,
/// before the entry it replaces is removed.</item>
/// <item>The cleanup directory is listed again, and what is new is converted, until a listing converts nothing more. That is for an instance of
/// format version 2 that has lost the lock and is still running: it can write an entry after the first listing, though it can no longer clean, since
/// its cleaner checks the version once it has the lock file. Then the lock file of the cleanup directory is removed, the directory is removed without
/// recursion if nothing that is not recognized is left in it, and the flag is cleared.</item>
/// </list>
/// <para>
/// <b>Every step can be repeated.</b> An upgrade that finds the flag carries on from the second step. An entry is removed only once what replaces it is
/// in place, so an upgrade that stops anywhere leaves the entry, the line that replaces it, or both. A line that is written twice is harmless: a second
/// <c>D</c> line of a file finds its group gone, and a touch that is there already is not created again.</para>
/// <para>
/// <b>What is written.</b> The lost files and the waiting files take the time at which each is written, which is the time of the upgrade. A lost file
/// therefore waits the longest-commit time before the database is asked, which covers a process of format version 2 that stopped a moment ago with a
/// database commit in flight; and the removal rule counts a waiting file from the upgrade. Each holds at most <see cref="MaxLinesPerFile"/> lines,
/// and each has a new random transaction ID: the lost files of an upgrade are not one transaction's, and a lost file is resolved as a whole, so a
/// failure of the resolver costs the answers of one file. Lines are packed into the files in the order of the listing, the lines of one journal
/// across two files where it crosses the limit.</para>
/// <para>
/// <b>An entry that something holds open, or that cannot be read or removed,</b> is left where it is for a later take, and the flag stays set (see
/// <see cref="RepoUpgradeLeftEntry"/>). The repository is not kept from being used: the session starts, and every take carries the upgrade on. An
/// entry of a transaction of format version 2 that is still running is held open by that transaction, which can still finish it; nothing is read from
/// it until it is let go. An entry that was converted and could not be removed is only removed again by the same upgrade, not converted again, and
/// does not keep the flag: what it recorded is in place.</para>
/// <para>
/// <b>Cancellation</b> is looked at before each entry and each listing. An upgrade that is cancelled leaves the flag, and the next take carries it on.
/// </para>
/// <para>
/// This type takes no repository lock and makes no ownership check: the owner calls it inside a take, with the lock file open and before a session
/// ID is written. A volume that goes away fails the upgrade at its next write, and the take with it.</para>
/// </remarks>
internal sealed class RepoUpgrade
{
    /// <summary>
    /// The most lines that a lost file or a waiting file that an upgrade writes holds (the plan's 5.6), and the most touches that are created before
    /// the touched directory is flushed and the hints they replace are removed.
    /// </summary>
    public const int MaxLinesPerFile = 1000;

    // How often a name that is taken is given a new random transaction ID before the upgrade gives up. A taken name is not expected at all.
    private const int MaxNameAttempts = 16;

    private const string IndeterminateExtension = FileRepoPaths.IndeterminateMarkerExtension;
    private const string DeleteExtension = FileRepoPaths.DeleteMarkerExtension;
    private const string StagedExtension = FileRepoPaths.StagedJournalExtension;
    private const string CommittedExtension = FileRepoPaths.CommittedJournalExtension;

    private static readonly EnumerationOptions _listOptions = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    private readonly RepoLayout _layout;
    private readonly TimeProvider _time;
    private readonly IAbsoluteDirectoryPath _cleanupDirectory;
    private readonly IAbsoluteFilePath _cleanupLockFile;

    // The state of one run of the upgrade.
    private RepoUpgradeResult _result = null!;
    private PendingFile _lost = null!;
    private PendingFile _waiting = null!;
    private readonly List<(string Name, RepoUpgradeEntryKind Kind)> _touchedEntries = [];

    // The entries whose lines this run has put in place and which it could not remove: a later listing only removes them.
    private readonly Dictionary<string, RepoUpgradeEntryKind> _converted = new(StringComparer.Ordinal);

    // The number of entries that the listing under way has removed, which says whether another listing is made.
    private int _removed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoUpgrade"/> class for the repository of a layout.
    /// </summary>
    /// <param name="layout">The layout of the repository.</param>
    /// <param name="timeProvider">The source of the system time, which the names of the lost files and the waiting files take.</param>
    public RepoUpgrade(RepoLayout layout, TimeProvider timeProvider)
    {
        _layout = layout;
        _time = timeProvider;
        _cleanupDirectory = layout.BaseDirectory.CombineDirectory(FileRepoPaths.CleanupDirectoryName, PathOptions.None);
        _cleanupLockFile = _cleanupDirectory.CombineFile(FileRepoPaths.CleanupLockFileName, PathOptions.None);
    }

    /// <summary>
    /// Gets or sets what is told of a committed journal that failed validation, with its name in the cleanup directory, as soon as it has been read.
    /// It is told each time the journal is read, and the journal is removed once its lines are in a lost file. It must not throw, do I/O or run
    /// application code: the owner queues a notice (see <see cref="RepoOwnerNoticeKind.DamagedCleanupJournal"/>).
    /// </summary>
    public Action<string>? DamagedJournalFound { get; set; }

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="RepoUpgradeStep"/>. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<RepoUpgradeStep, string?>? StepHook { get; set; }

    /// <summary>
    /// Returns <see langword="true"/> if a repository with the specified info file needs an upgrade: it is of format version 1 or 2, or an upgrade of
    /// it is under way.
    /// </summary>
    public static bool IsNeeded(InfoFile info) => info.Versions.Format < InfoFile.SupportedVersion || info.IsUpgrading;

    /// <summary>
    /// Reports what an upgrade of the repository with the specified base directory would convert, by kind and count, and what it would leave and
    /// report, and changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It takes no lock and opens nothing exclusively, so it can be made while an instance of format version 2 uses the repository, which is what a
    /// host does before it stops that instance to upgrade. What it reports is what the cleanup directory held when it was listed. Entries that a
    /// transaction holds open are counted as what they are: the upgrade would leave them until they are let go. An entry that cannot be read is in
    /// <see cref="RepoUpgradeResult.Left"/>.</para>
    /// <para>
    /// The numbers of lost files and waiting files are those of an upgrade that converts everything in one listing: the lines packed into files of
    /// <see cref="MaxLinesPerFile"/>.</para>
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The base directory does not exist or is not a repository.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    /// <exception cref="NotSupportedException">The repository has a format version newer than this library supports.</exception>
    /// <exception cref="IOException">The info file or the cleanup directory could not be read.</exception>
    public static RepoUpgradeResult DryRun(IAbsoluteDirectoryPath baseDirectory)
    {
        var layout = new RepoLayout(baseDirectory);
        var info = layout.ReadAnyInfoFile();

        return new RepoUpgrade(layout, TimeProvider.System).Inspect(info);
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Upgrades the repository, or carries on an upgrade that is under way.
    /// </summary>
    /// <param name="info">The info file as it was read under the repository lock. <see cref="IsNeeded"/> must be <see langword="true"/> for it.</param>
    /// <param name="cancellationToken">A token that stops the upgrade before its next entry, leaving the flag for the next take.</param>
    /// <returns>What the upgrade did. If it is not complete, the flag is still set and the next take carries the upgrade on.</returns>
    /// <exception cref="IOException">The lock file of the cleanup directory is held, or the info file, a lost file, a waiting file, a touch or a
    /// directory could not be written. What was done is kept, and the next take carries the upgrade on.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public RepoUpgradeResult Run(InfoFile info, CancellationToken cancellationToken)
    {
        if (!IsNeeded(info))
            throw new InvalidOperationException("The repository needs no upgrade.");

        cancellationToken.ThrowIfCancellationRequested();

        StartResult(new RepoUpgradeResult(isDryRun: false, info.Versions.Format, isNeeded: true));

        var result = _result;
        var cleanupLock = TakeCleanupLock();

        try
        {
            StepHook?.Invoke(RepoUpgradeStep.CleanupLockTaken, null);

            // 1. From here no library of format version 1 or 2 opens the repository.
            if (!info.IsUpgrading)
            {
                cancellationToken.ThrowIfCancellationRequested();
                StepHook?.Invoke(RepoUpgradeStep.InfoFileWriting, null);

                info = info.StartUpgrade();
                info.Write(_layout.BaseDirectory);

                StepHook?.Invoke(RepoUpgradeStep.InfoFileWritten, null);
            }

            CreateDirectories();
            StepHook?.Invoke(RepoUpgradeStep.DirectoriesCreated, null);

            // 2 and 3. Listed until a listing converts nothing more. A cleanup directory that is not there has nothing to convert.
            if (cleanupLock is not null)
            {
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ConvertListing(cancellationToken);
                }
                while (_removed > 0);
            }

            // What could not be converted keeps the flag, and the next take carries the upgrade on.
            if (result.Left.Count > 0)
                return result;

            if (cleanupLock is not null)
            {
                StepHook?.Invoke(RepoUpgradeStep.CleanupLockRemoving, null);

                // Opened to be deleted when it is closed, as a cleaner of format version 2 opens it.
                cleanupLock.Dispose();
                cleanupLock = null;
            }
        }
        finally
        {
            cleanupLock?.Dispose();
            _lost.DeleteTemporaryFile();
            _waiting.DeleteTemporaryFile();
        }

        if (result.Unrecognized.Count is 0 && result.ConvertedNotRemoved.Count is 0)
        {
            StepHook?.Invoke(RepoUpgradeStep.CleanupDirectoryRemoving, null);

            // Something that came after the last listing keeps it, and the flag with it: the next take converts that.
            if (!TryRemoveCleanupDirectory())
                return result;

            StepHook?.Invoke(RepoUpgradeStep.CleanupDirectoryRemoved, null);
            result.IsCleanupDirectoryRemoved = true;
        }
        else if (!HoldsOnlyWhatWasReported())
        {
            // The cleanup directory stays, so its removal cannot be what finds an entry that came after the last listing: one more listing does, made
            // after the lock of the cleanup directory was given back. Such an entry keeps the flag, and the next take converts it.
            return result;
        }

        StepHook?.Invoke(RepoUpgradeStep.InfoFileClearing, null);
        info.WithUpgrading(false).Write(_layout.BaseDirectory);
        StepHook?.Invoke(RepoUpgradeStep.InfoFileCleared, null);

        result.IsComplete = true;
        return result;
    }

    private void StartResult(RepoUpgradeResult result)
    {
        _result = result;
        _lost = new PendingFile(this, isLost: true);
        _waiting = new PendingFile(this, isLost: false);
        _touchedEntries.Clear();
        _converted.Clear();
    }

    private RepoUpgradeResult Inspect(InfoFile info)
    {
        var result = new RepoUpgradeResult(isDryRun: true, info.Versions.Format, IsNeeded(info));

        if (!result.IsNeeded)
        {
            result.IsComplete = true;
            result.IsCleanupDirectoryRemoved = !_cleanupDirectory.Exists;

            return result;
        }

        try
        {
            foreach (var (name, isDirectory) in ListCleanupDirectory())
            {
                if (!isDirectory && name is FileRepoPaths.CleanupLockFileName)
                {
                    result.Count(RepoUpgradeEntryKind.CleanupLock);
                    continue;
                }

                if (isDirectory || !TryClassify(name, out var kind, out _, out _))
                {
                    result.AddUnrecognized(name);
                    continue;
                }

                switch (kind)
                {
                    case RepoUpgradeEntryKind.IndeterminateMarker:
                        result.LostLines++;
                        break;

                    case RepoUpgradeEntryKind.DeleteMarker:
                        result.WaitingLines++;
                        break;

                    case RepoUpgradeEntryKind.VariantHint:
                        result.TouchesCreated++;
                        break;

                    case RepoUpgradeEntryKind.StagedJournal or RepoUpgradeEntryKind.CommittedJournal:
                        if (!TryInspectJournal(name, ref kind, result))
                            continue;

                        break;
                }

                result.Count(kind);
            }
        }
        catch (DirectoryNotFoundException) when (_layout.BaseDirectory.Exists)
        {
            // No cleanup directory: nothing to convert.
        }

        result.LostFiles = (int)((result.LostLines + MaxLinesPerFile - 1) / MaxLinesPerFile);
        result.WaitingFiles = (int)((result.WaitingLines + MaxLinesPerFile - 1) / MaxLinesPerFile);
        result.IsCleanupDirectoryRemoved = result.Unrecognized.Count is 0;
        result.IsComplete = result.Left.Count is 0;

        return result;
    }

    // Reads a journal for a dry run, sharing everything, and counts its lines where an upgrade would write them. Returns false, with the journal left,
    // if it could not be read.
    private bool TryInspectJournal(string name, ref RepoUpgradeEntryKind kind, RepoUpgradeResult result)
    {
        byte[] content;

        try
        {
            using var stream = _cleanupDirectory.CombineFile(name, PathOptions.None)
                .OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            content = ReadContent(stream);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.SetLeft(name, kind, ex);
            return false;
        }

        bool isValid = RepoFileSystem.TryParseJournal(content, out var fileIds);

        if (kind is RepoUpgradeEntryKind.StagedJournal)
        {
            if (isValid)
                result.LostLines += fileIds!.Count;
            else
                kind = RepoUpgradeEntryKind.TornStagedJournal;
        }
        else if (isValid)
        {
            result.WaitingLines += fileIds!.Count;
        }
        else
        {
            kind = RepoUpgradeEntryKind.DamagedJournal;
            result.AddDamagedJournal(name);

            foreach (var _ in new SalvagedLines(content))
                result.LostLines++;
        }

        return true;
    }

    // Takes the lock of a cleaner of format version 2, as that cleaner takes it, and keeps it until the upgrade has converted everything. A cleaner
    // that is running holds it, and the take fails and is made again. Null if there is no cleanup directory.
    private FileStream? TakeCleanupLock()
    {
        bool existed = _cleanupLockFile.Exists;
        FileStream stream;

        try
        {
            stream = _cleanupLockFile.OpenStream(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex is FileNotFoundException or DirectoryNotFoundException) && !_cleanupDirectory.Exists && _layout.BaseDirectory.Exists)
        {
            return null;
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException)
        {
            throw new IOException(
                $"The lock file of the cleanup directory of the FulcrumFS repository at '{_layout.BaseDirectory.PathDisplay}' could not be taken. A " +
                "cleaner of FulcrumFS 2.x that is still running holds it while it runs.", ex);
        }

        if (existed)
            _result.Count(RepoUpgradeEntryKind.CleanupLock);

        return stream;
    }

    private void CreateDirectories()
    {
        _layout.Journal.Create();
        _layout.Touched.Create();
        _layout.RetainedDirectory.Create();

        DurableIO.FlushDirectory(_layout.BaseDirectory);
    }

    // One listing of the cleanup directory: each entry that is recognized is converted, and what replaces it is in place and its entry removed by the
    // end of the listing. The entries are removed as the listing goes, which a listing allows: an entry is either seen or not, and one that is seen
    // after it was removed is gone when it is read.
    private void ConvertListing(CancellationToken cancellationToken)
    {
        _removed = 0;
        _result.ClearLeft();
        StepHook?.Invoke(RepoUpgradeStep.Listing, null);

        foreach (var (name, isDirectory) in ListCleanupDirectory())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (isDirectory)
            {
                _result.AddUnrecognized(name);
                continue;
            }

            // The upgrade's own lock.
            if (name is FileRepoPaths.CleanupLockFileName)
                continue;

            if (_converted.TryGetValue(name, out var convertedKind))
            {
                RemoveEntry(name, convertedKind);
                continue;
            }

            if (!TryClassify(name, out var kind, out var fileGuid, out string? variantId))
            {
                _result.AddUnrecognized(name);
                continue;
            }

            Convert(name, kind, fileGuid, variantId);
        }

        // What the end of the listing leaves unplaced is placed, and its entries removed, before the next listing.
        _lost.Place();
        _waiting.Place();
        PlaceTouches();
    }

    private void Convert(string name, RepoUpgradeEntryKind kind, Guid fileGuid, string? variantId)
    {
        if (!TryRead(name, kind, out byte[]? content))
            return;

        switch (kind)
        {
            case RepoUpgradeEntryKind.IndeterminateMarker:
                StepHook?.Invoke(RepoUpgradeStep.EntryRead, name);
                _result.Count(kind);
                _lost.Add(fileGuid);
                _lost.EndEntry(name, kind);
                break;

            case RepoUpgradeEntryKind.DeleteMarker:
                StepHook?.Invoke(RepoUpgradeStep.EntryRead, name);
                _result.Count(kind);
                _waiting.Add(fileGuid);
                _waiting.EndEntry(name, kind);
                break;

            case RepoUpgradeEntryKind.VariantHint:
                StepHook?.Invoke(RepoUpgradeStep.EntryRead, name);
                _result.Count(kind);
                CreateTouch(TouchMarker.ForVariant(fileGuid, variantId!), name);
                break;

            default:
                ConvertJournal(name, kind, content!);
                break;
        }
    }

    // A staged journal that is valid becomes lines of a lost file and one that is torn becomes nothing; a committed journal that is valid becomes lines
    // of a waiting file, and one that failed validation is reported as damaged and its well-formed lines become lines of a lost file.
    private void ConvertJournal(string name, RepoUpgradeEntryKind kind, byte[] content)
    {
        bool isValid = RepoFileSystem.TryParseJournal(content, out var fileIds);

        if (!isValid)
        {
            kind = kind is RepoUpgradeEntryKind.StagedJournal ? RepoUpgradeEntryKind.TornStagedJournal : RepoUpgradeEntryKind.DamagedJournal;

            if (kind is RepoUpgradeEntryKind.DamagedJournal)
            {
                _result.AddDamagedJournal(name);
                DamagedJournalFound?.Invoke(name);
            }
        }

        StepHook?.Invoke(RepoUpgradeStep.EntryRead, name);
        _result.Count(kind);

        switch (kind)
        {
            case RepoUpgradeEntryKind.StagedJournal:
                foreach (var fileId in fileIds!)
                    _lost.Add(fileId.Guid);

                _lost.EndEntry(name, kind);
                break;

            case RepoUpgradeEntryKind.CommittedJournal:
                foreach (var fileId in fileIds!)
                    _waiting.Add(fileId.Guid);

                _waiting.EndEntry(name, kind);
                break;

            case RepoUpgradeEntryKind.DamagedJournal:
                foreach (var fileGuid in new SalvagedLines(content))
                    _lost.Add(fileGuid);

                _lost.EndEntry(name, kind);
                break;

            default:
                // Torn: never staged, and nothing replaces it.
                RemoveEntry(name, kind);
                break;
        }
    }

    // Opens an entry exclusively, as a cleaner of format version 2 probes it, which fails while a transaction holds it, and reads a journal through that
    // open. Returns false, with the entry left or gone, if it could not be.
    private bool TryRead(string name, RepoUpgradeEntryKind kind, out byte[]? content)
    {
        content = null;

        try
        {
            using var stream = _cleanupDirectory.CombineFile(name, PathOptions.None).OpenStream(FileMode.Open, FileAccess.Read, FileShare.None);

            if (kind is RepoUpgradeEntryKind.StagedJournal or RepoUpgradeEntryKind.CommittedJournal)
                content = ReadContent(stream);
        }
        catch (FileNotFoundException)
        {
            // Removed since the listing, by a transaction of format version 2 that finished it.
            _result.RemoveLeft(name);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _result.SetLeft(name, kind, ex);
            return false;
        }

        return true;
    }

    private static byte[] ReadContent(FileStream stream)
    {
        long length = stream.Length;

        if (length > Array.MaxLength)
            throw new IOException($"The file is too large to be read: {length} bytes.");

        byte[] content = new byte[length];
        stream.ReadExactly(content);

        return content;
    }

    private void CreateTouch(TouchMarker marker, string name)
    {
        string? markerName = StepHook is null ? null : marker.ToString();

        StepHook?.Invoke(RepoUpgradeStep.TouchCreating, markerName);

        if (_layout.Touched.TryCreate(marker))
            _result.TouchesCreated++;

        StepHook?.Invoke(RepoUpgradeStep.TouchCreated, markerName);

        _touchedEntries.Add((name, RepoUpgradeEntryKind.VariantHint));

        if (_touchedEntries.Count >= MaxLinesPerFile)
            PlaceTouches();
    }

    // A touch is created before the hint it replaces is removed, and the touched directory is flushed in between, so that no order of the file
    // system's metadata can keep the removal and lose the touch.
    private void PlaceTouches()
    {
        if (_touchedEntries.Count is 0)
            return;

        DurableIO.FlushDirectory(_layout.Touched.Directory);
        StepHook?.Invoke(RepoUpgradeStep.TouchesFlushed, null);

        foreach (var (name, kind) in _touchedEntries)
            RemoveEntry(name, kind);

        _touchedEntries.Clear();
    }

    // Removes an entry whose replacement is in place, or which has none. One that cannot be removed is tried again by each later listing of this
    // upgrade, and reported as converted and not removed if it is still there at the end.
    private void RemoveEntry(string name, RepoUpgradeEntryKind kind)
    {
        StepHook?.Invoke(RepoUpgradeStep.EntryRemoving, name);

        Exception? error;

        try
        {
            var status = _cleanupDirectory.CombineFile(name, PathOptions.None).TryDelete().Status;

            error = status is FileDeleteStatus.Deleted or FileDeleteStatus.NotFound or FileDeleteStatus.DeletePending
                ? null
                : new IOException($"The entry could not be removed: {status}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
        }

        if (error is not null)
        {
            _converted[name] = kind;
            _result.SetNotRemoved(name, kind, error);

            return;
        }

        _converted.Remove(name);
        _result.RemoveNotRemoved(name);
        _removed++;

        StepHook?.Invoke(RepoUpgradeStep.EntryRemoved, name);
    }

    // Removes the cleanup directory, which holds nothing that is recognized and nothing that is not, without recursion. Returns false if it cannot be
    // removed: something came into it after the last listing, or something holds it.
    private bool TryRemoveCleanupDirectory()
    {
        try
        {
            _cleanupDirectory.Delete(recursive: false, ignoreNotFound: true);
        }
        catch (IOException) when (_cleanupDirectory.Exists)
        {
            return false;
        }
        catch (UnauthorizedAccessException) when (_cleanupDirectory.Exists)
        {
            return false;
        }

        DurableIO.FlushDirectory(_layout.BaseDirectory);
        return true;
    }

    // Whether the cleanup directory, which stays, holds nothing but what the upgrade reported: the entries that are not recognized, and those that
    // were converted and could not be removed. The lock file of the cleanup directory counts as something else: a cleaner of format version 2 that
    // has it now refuses the repository and removes it, and the next take looks again.
    private bool HoldsOnlyWhatWasReported()
    {
        var reported = new HashSet<string>(_result.Unrecognized, StringComparer.Ordinal);

        foreach (var entry in _result.ConvertedNotRemoved)
            reported.Add(entry.Name);

        try
        {
            foreach (var (name, _) in ListCleanupDirectory())
            {
                if (!reported.Contains(name))
                    return false;
            }
        }
        catch (DirectoryNotFoundException) when (_layout.BaseDirectory.Exists)
        {
            // Removed by someone since: nothing is in it.
        }

        return true;
    }

    // The entries of the cleanup directory, files and directories, as the listing goes.
    private FileSystemEnumerable<(string Name, bool IsDirectory)> ListCleanupDirectory()
    {
        return new FileSystemEnumerable<(string, bool)>(
            _cleanupDirectory.PathExport, static (ref entry) => (entry.FileName.ToString(), entry.IsDirectory), _listOptions);
    }

    // What an entry is, by its name, exactly as a cleaner of format version 2 tells it: an extension, compared exactly, and a name before it that is
    // a file ID in lowercase, a file ID and a normalized variant ID, or a journal ID in lowercase. A name that a cleaner of format version 2 would not
    // act on is not recognized. The lock file of the cleanup directory is the caller's to tell.
    private static bool TryClassify(string name, out RepoUpgradeEntryKind kind, out Guid fileGuid, out string? variantId)
    {
        kind = default;
        fileGuid = default;
        variantId = null;

        int dot = name.LastIndexOf('.');

        if (dot <= 0)
            return false;

        string stem = name[..dot];
        var extension = name.AsSpan(dot);

        if (extension.SequenceEqual(IndeterminateExtension))
        {
            if (!FileId.TryParseUnsafe(stem, out var fileId))
                return false;

            kind = RepoUpgradeEntryKind.IndeterminateMarker;
            fileGuid = fileId.Guid;

            return true;
        }

        if (extension.SequenceEqual(DeleteExtension))
        {
            if (!RepoFileSystem.TryParseFileIdAndVariant(stem, out var fileId, out variantId))
                return false;

            // A variant ID that a name in the cleanup directory can hold always fits a touch. The check keeps the conversion from throwing on one
            // that would not.
            if (variantId is { Length: > TouchMarker.MaxVariantIdLength })
                return false;

            kind = variantId is null ? RepoUpgradeEntryKind.DeleteMarker : RepoUpgradeEntryKind.VariantHint;
            fileGuid = fileId.Guid;

            return true;
        }

        if (extension.SequenceEqual(StagedExtension) || extension.SequenceEqual(CommittedExtension))
        {
            if (!RepoFileSystem.IsJournalName(stem))
                return false;

            kind = extension.SequenceEqual(StagedExtension) ? RepoUpgradeEntryKind.StagedJournal : RepoUpgradeEntryKind.CommittedJournal;
            return true;
        }

        return false;
    }

    // The lost or the waiting files of an upgrade: the lines that have not been placed yet, at most a file's worth, and the entries whose last line
    // is among them. A file is placed when it is full and at the end of each listing, and the entries it completes are removed once it is in place.
    private sealed class PendingFile(RepoUpgrade upgrade, bool isLost)
    {
        private readonly JournalLine[] _lines = new JournalLine[MaxLinesPerFile];
        private readonly List<(string Name, RepoUpgradeEntryKind Kind)> _entries = [];
        private JournalRecordFileWriter? _writer;
        private int _count;

        public void Add(Guid fileGuid)
        {
            // Converted lines are all D lines: format version 2 cannot tell a pending add from a pending deletion, and the kind of a lost line does
            // not matter to resolution.
            _lines[_count++] = JournalLine.Delete(fileGuid);

            if (_count is MaxLinesPerFile)
                Place();
        }

        // Every line of the entry has been added. It is removed once the file that holds its last line is in place, at once if that is already so.
        public void EndEntry(string name, RepoUpgradeEntryKind kind)
        {
            if (_count is 0)
                upgrade.RemoveEntry(name, kind);
            else
                _entries.Add((name, kind));
        }

        // ACTS BY PATH: covered by the repository lock, which the take holds and has not confirmed since it opened the lock file, as nothing in a take
        // before the session ID is written does. An instance that has lost its lock file to a volume that went away fails here at its first write.
        public void Place()
        {
            if (_count is 0)
                return;

            var result = upgrade._result;
            var time = upgrade._time.GetUtcNow().UtcDateTime;
            var writer = _writer = new JournalRecordFileWriter(upgrade._layout.Journal.Directory);
            var lines = _lines.AsSpan(0, _count);

            string name = GetName(time, out var destination);
            var hook = upgrade.StepHook;

            hook?.Invoke(RepoUpgradeStep.FileWriting, name);
            writer.Append(lines);
            hook?.Invoke(RepoUpgradeStep.FileWritten, name);
            writer.Flush();
            hook?.Invoke(RepoUpgradeStep.FileFlushed, name);

            var move = writer.TryMoveTo(destination);

            // A name with a new random transaction ID is never taken in practice. One that is gets another.
            for (int attempt = 1; move.Status is FileMoveStatus.DestinationExists && attempt < MaxNameAttempts; attempt++)
            {
                name = GetName(time, out destination);
                move = writer.TryMoveTo(destination);
            }

            move.ThrowIfFailed();
            _writer = null;

            hook?.Invoke(RepoUpgradeStep.FileMoved, name);

            if (isLost)
            {
                result.LostLines += _count;
                result.LostFiles++;
            }
            else
            {
                result.WaitingLines += _count;
                result.WaitingFiles++;
            }

            _count = 0;

            foreach (var (entryName, kind) in _entries)
                upgrade.RemoveEntry(entryName, kind);

            _entries.Clear();
        }

        // A file that a failure left in the journal directory is removed here, and if not, by the next session start.
        public void DeleteTemporaryFile()
        {
            _writer?.DeleteTemporaryFile();
            _writer = null;
        }

        private string GetName(DateTime time, out IAbsoluteFilePath destination)
        {
            var journal = upgrade._layout.Journal;

            if (isLost)
            {
                var lostName = new JournalLostFileName(JournalTransactionId.Create(), time);
                destination = lostName.GetFile(journal.LostDirectory);

                return lostName.ToString();
            }

            // The waiting files of an upgrade are named for a transaction, as the outcome of a resolution is, and filed in the folder of the day of
            // the upgrade, so that the removal rule counts them from the upgrade.
            var waitingName = JournalWaitingFileName.ForTransaction(time, JournalTransactionId.Create());
            destination = waitingName.GetFile(journal.CreateWaitingDayFolder(waitingName.Time));

            return waitingName.ToString();
        }
    }

    // The well-formed lines of a journal of format version 2 that failed validation: every complete line, between two line feeds or from the start, that is
    // a file ID as that format writes it, wherever it is. The header and the END line are not, and neither is a last line with no line feed.
    private ref struct SalvagedLines(ReadOnlySpan<byte> content)
    {
        private const int FileIdLength = 36;

        private readonly ReadOnlySpan<byte> _content = content;
        private int _position;

        public Guid Current { get; private set; }

        public readonly SalvagedLines GetEnumerator() => this;

        public bool MoveNext()
        {
            while (_position < _content.Length)
            {
                var remaining = _content[_position..];
                int lineFeed = remaining.IndexOf((byte)'\n');

                if (lineFeed < 0)
                {
                    _position = _content.Length;
                    return false;
                }

                _position += lineFeed + 1;

                // As format version 2 reads the file ID of a journal line. A byte that is not ASCII decodes to a question mark, which does not parse.
                if (lineFeed is FileIdLength && FileId.TryParseUnsafe(Encoding.ASCII.GetString(remaining[..FileIdLength]), out var fileId))
                {
                    Current = fileId.Guid;
                    return true;
                }
            }

            return false;
        }
    }
}
