using System.Globalization;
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
    /// The directories that format version 3 needs and format version 2 lacks are there, the time of the upgrade is recorded as the last completed
    /// housekeeping run if the repository recorded none, and nothing has been converted yet.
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
    /// The leftovers directory has been created, or was there already, and the base directory flushed, before the first entry that the upgrade sets
    /// aside is moved into it. Nothing has been set aside yet.
    /// </summary>
    LeftoversDirectoryCreated,

    /// <summary>
    /// An entry of the cleanup directory is about to be set aside: moved into the leftovers directory. It is one that is not recognized, or a damaged
    /// journal whose lines are in place.
    /// </summary>
    EntrySettingAside,

    /// <summary>
    /// An entry of the cleanup directory has been set aside, or was gone.
    /// </summary>
    EntrySetAside,

    /// <summary>
    /// Every listing is done and nothing is left to convert. The lock file of the cleanup directory is about to be released and removed.
    /// </summary>
    CleanupLockRemoving,

    /// <summary>
    /// The cleanup directory, which should hold nothing now, is about to be removed. What the upgrade set aside has been flushed.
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
/// directories that format version 3 needs and the earlier formats lack are created, and the time of the upgrade is recorded as the last completed
/// housekeeping run, if the repository records none (see <see cref="RecordUpgradeTime"/>).</item>
/// <item>Each entry is converted by the table of the plan (see <see cref="RepoUpgradeEntryKind"/>): what is written is flushed, and moved into place,
/// before the entry it replaces is taken out of the cleanup directory. What the upgrade does not convert is set aside, unchanged, in the leftovers
/// directory (see below).</item>
/// <item>The cleanup directory is listed again, and what is new is converted, until a listing takes nothing more out of it. That is for an instance of
/// format version 2 that has lost the lock and is still running: it can write an entry after the first listing, though it can no longer clean, since
/// its cleaner checks the version once it has the lock file. Then the lock file of the cleanup directory is removed, the directory, which holds
/// nothing now, is removed without recursion, and the flag is cleared. An entry that came after the last listing keeps the directory, and the flag
/// with it, and the next take converts it.</item>
/// </list>
/// <para>
/// <b>What is set aside.</b> An entry that is not recognized, and a damaged journal once its well-formed lines are in a lost file, are moved into
/// the leftovers directory (<see cref="LeftoversDirectoryName"/> in the base directory), unchanged, for a person to look at. Nothing of format version
/// 3 reads that directory, and nothing removes it: a person may, once they have looked. So an upgraded repository never holds a cleanup directory that
/// looks as if a library of format version 2 had work in it. The directory is created by the first entry that an upgrade sets aside. A name that is
/// taken in it, by an earlier upgrade or by a person, gets a number after it (<c>{name}.1</c>, <c>{name}.2</c>, ...). The move of a damaged journal is
/// what says that it was converted: a later listing or take never sees it again.</para>
/// <para>
/// <b>Every step can be repeated.</b> An upgrade that finds the flag carries on from the second step. An entry is taken out of the cleanup directory
/// only once what replaces it is in place, so an upgrade that stops anywhere leaves the entry, the line that replaces it, or both. A line that is
/// written twice is harmless: a second <c>D</c> line of a file finds its group gone, or is answered as the first was, and a touch that is there already
/// is not created again. A damaged journal is no exception: only a stop between the placement of its lost file and its move writes its lines again.
/// </para>
/// <para>
/// <b>What is written.</b> The lost files and the waiting files take the time at which each is written, which is the time of the upgrade. A lost file
/// therefore waits the longest-commit time before the database is asked, which covers a process of format version 2 that stopped a moment ago with a
/// database commit in flight; and the removal rule counts a waiting file from the upgrade. Each holds at most <see cref="MaxLinesPerFile"/> lines,
/// and each has a new random transaction ID: the lost files of an upgrade are not one transaction's, and a lost file is resolved as a whole, so a
/// failure of the resolver costs the answers of one file. Lines are packed into the files in the order of the listing, the lines of one journal
/// across two files where it crosses the limit.</para>
/// <para>
/// <b>An entry that something holds open, or that cannot be read or set aside,</b> is left where it is for a later take, and the flag stays
/// set (see <see cref="RepoUpgradeLeftEntry"/>). The repository is not kept from being used: the session starts, and every take carries the upgrade
/// on. An entry of a transaction of format version 2 that is still running is held open by that transaction, which can still finish it; nothing is
/// read from it until it is let go. An entry that was converted and could not be taken out is only tried again by the later listings of the same
/// upgrade, not converted again; if it is still there at the end it keeps the flag, and the next take converts it again, which writes its lines a
/// second time, and takes it out. Nothing else can say that it was converted, and the cleanup directory that it keeps must not be left in an upgraded
/// repository.</para>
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

    /// <summary>
    /// The name of the leftovers directory in the base directory: what an upgrade did not convert, set aside unchanged. It is a name of format version
    /// 3, which no earlier format uses, and nothing of format version 3 reads what it holds.
    /// </summary>
    public const string LeftoversDirectoryName = "upgrade-leftovers";

    // How often a name that is taken is given a new random transaction ID, or an entry that is set aside a new number, before the upgrade gives up. A
    // taken name of a lost file or a waiting file is not expected at all.
    private const int MaxNameAttempts = 16;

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
    private readonly IAbsoluteDirectoryPath _leftoversDirectory;

    // The state of one run of the upgrade.
    private RepoUpgradeResult _result = null!;
    private PendingFile _lost = null!;
    private PendingFile _waiting = null!;
    private readonly List<(string Name, RepoUpgradeEntryKind Kind)> _touchedEntries = [];

    // The entries whose lines this run has put in place and which it could not take out of the cleanup directory: a later listing only tries that
    // again.
    private readonly Dictionary<string, RepoUpgradeEntryKind> _converted = new(StringComparer.Ordinal);

    // The number of entries that the listing under way has taken out of the cleanup directory, which says whether another listing is made.
    private int _removed;

    // Whether this run has made sure of the leftovers directory, which it does before it sets the first entry aside.
    private bool _isLeftoversDirectoryReady;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoUpgrade"/> class for the repository of a layout.
    /// </summary>
    /// <param name="layout">The layout of the repository.</param>
    /// <param name="timeProvider">The source of the system time, which the names of the lost files and the waiting files take.</param>
    public RepoUpgrade(RepoLayout layout, TimeProvider timeProvider)
    {
        _layout = layout;
        _time = timeProvider;
        _cleanupDirectory = layout.BaseDirectory.CombineDirectory(CleanupDirectoryFormat.DirectoryName, PathOptions.None);
        _cleanupLockFile = _cleanupDirectory.CombineFile(CleanupDirectoryFormat.LockFileName, PathOptions.None);
        _leftoversDirectory = layout.BaseDirectory.CombineDirectory(LeftoversDirectoryName, PathOptions.None);
    }

    /// <summary>
    /// Gets or sets what is told of a committed journal that failed validation, with its name in the cleanup directory, as soon as it has been read.
    /// It is told each time the journal is read, and the journal is set aside once its lines are in a lost file, after which nothing reads it again.
    /// It must not throw, do I/O or run application code: the owner queues a notice (see <see cref="RepoOwnerNoticeKind.DamagedCleanupJournal"/>).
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
    /// Reports what an upgrade of the repository with the specified base directory would convert, by kind and count, what it would set aside in the
    /// leftovers directory, and what it would leave and report, and changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It takes no lock and opens nothing exclusively, so it can be made while an instance of format version 2 uses the repository, which is what a
    /// host does before it stops that instance to upgrade. What it reports is what the cleanup directory held when it was listed. Entries that a
    /// transaction holds open are counted as what they are: the upgrade would leave them until they are let go. An entry that cannot be read is in
    /// <see cref="RepoUpgradeResult.Left"/>. The entries it would set aside are given by their names in the cleanup directory: one whose name is
    /// taken in the leftovers directory gets a number after it there.</para>
    /// <para>
    /// The numbers of lost files and waiting files are those of an upgrade that converts everything in one listing: the lines packed into files of
    /// <see cref="MaxLinesPerFile"/>.</para>
    /// <para>
    /// A repository of format version 3 with no upgrade under way needs none, and is reported so (see <see cref="RepoUpgradeResult.IsNeeded"/>). One
    /// with an upgrade under way is looked at as one of format version 2 is, and reported as carried on.</para>
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The base directory does not exist or is not a repository.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    /// <exception cref="NotSupportedException">The directory is a backup chain, or the repository has a format version newer than this library supports.
    /// </exception>
    /// <exception cref="IOException">The info file or the cleanup directory could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The process may not read the info file or list the cleanup directory.</exception>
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

        StartResult(new RepoUpgradeResult(isDryRun: false, (RepoFormatVersion)info.Versions.Format, isNeeded: true, _leftoversDirectory));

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
            RecordUpgradeTime();
            StepHook?.Invoke(RepoUpgradeStep.DirectoriesCreated, null);

            // 2 and 3. Listed until a listing takes nothing more out of the directory. A cleanup directory that is not there has nothing to convert.
            if (cleanupLock is not null)
            {
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ConvertListing(cancellationToken);
                }
                while (_removed > 0);
            }

            // What could not be converted, set aside or taken out keeps the cleanup directory, and the flag with it, and the next take carries the
            // upgrade on.
            if (result.Left.Count > 0 || result.ConvertedNotRemoved.Count > 0)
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

        // What was set aside is in place before the directory that it came from is gone. Its moves are not flushed one by one: one that a crash undoes
        // puts the entry back in the cleanup directory, where the next take finds it. The directory is flushed whenever it is there, and not only when
        // this take moved something into it: an earlier take that ended before this point may have left moves that nothing has flushed.
        if (_isLeftoversDirectoryReady || _leftoversDirectory.Exists)
            DurableIO.FlushDirectory(_leftoversDirectory);

        StepHook?.Invoke(RepoUpgradeStep.CleanupDirectoryRemoving, null);

        // Something that came after the last listing keeps it, and the flag with it: the next take converts that, or sets it aside.
        if (!TryRemoveCleanupDirectory())
            return result;

        StepHook?.Invoke(RepoUpgradeStep.CleanupDirectoryRemoved, null);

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
        _isLeftoversDirectoryReady = false;
    }

    private RepoUpgradeResult Inspect(InfoFile info)
    {
        var result = new RepoUpgradeResult(isDryRun: true, (RepoFormatVersion)info.Versions.Format, IsNeeded(info), _leftoversDirectory);

        if (!result.IsNeeded)
        {
            result.IsComplete = true;
            return result;
        }

        // A file in the place of the leftovers directory: an upgrade could set nothing aside, and what a dry run would list as set aside is listed as
        // an upgrade would leave it.
        var blocked = _layout.BaseDirectory.CombineFile(LeftoversDirectoryName, PathOptions.None).Exists
            ? new IOException($"A file is in the place of the leftovers directory '{LeftoversDirectoryName}', so nothing can be set aside.")
            : null;

        try
        {
            foreach (var (name, isDirectory) in ListCleanupDirectory())
            {
                if (!isDirectory && name is CleanupDirectoryFormat.LockFileName)
                {
                    result.Count(RepoUpgradeEntryKind.CleanupLock);
                    continue;
                }

                if (isDirectory || !TryClassify(name, out var kind, out _, out _))
                {
                    result.AddUnrecognized(name);

                    if (blocked is not null)
                    {
                        result.SetLeft(name, RepoUpgradeEntryKind.Unrecognized, blocked);
                        continue;
                    }

                    result.Count(RepoUpgradeEntryKind.Unrecognized);
                    result.AddSetAside(name);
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
                        if (!TryInspectJournal(name, ref kind, result, blocked))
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
        result.IsComplete = result.Left.Count is 0 && result.ConvertedNotRemoved.Count is 0;

        return result;
    }

    // Reads a journal for a dry run, sharing everything, and counts its lines where an upgrade would write them. Returns false, with the journal left,
    // if it could not be read. A damaged journal that an upgrade could not set aside, since something blocks the leftovers directory, is listed as
    // converted and not removed, as an upgrade would list it.
    private bool TryInspectJournal(string name, ref RepoUpgradeEntryKind kind, RepoUpgradeResult result, IOException? blocked)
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

        bool isValid = CleanupJournalFormat.TryParse(content, out var fileIds);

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

            if (blocked is null)
                result.AddSetAside(name);
            else
                result.SetNotRemoved(name, kind, blocked);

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

    // The time of the upgrade stands in for the last completed housekeeping run of a repository that records none (decision 169): otherwise the
    // creation time in the info file, which is that of the repository of the earlier format, would stand in, and a repository that was just upgraded
    // would be reported overdue at once. A time that the repository records already stays, whether an earlier open of this upgrade or a run wrote it:
    // an upgrade that takes many opens must not keep the housekeeping from being found overdue. It does not hold back the first run, which an upgrade
    // that converted something makes due after the settling time (see RepoSessionStart.LeftUnfinishedWork). Written as a run writes it, in place and without a
    // flush, and never failing the upgrade (see RepoLastRunFile): a time that is lost costs what a lost time of a run costs.
    //
    // ACTS BY PATH: covered by the repository lock, as every write of the upgrade is (see PendingFile.Place).
    private void RecordUpgradeTime()
    {
        var now = _time.GetUtcNow();

        if (RepoLastRunFile.Read(_layout.LastRunFilePath, now) is null)
            RepoLastRunFile.Write(_layout.LastRunFilePath, now);
    }

    // One listing of the cleanup directory: each entry that is recognized is converted, and what replaces it is in place and its entry taken out by the
    // end of the listing; each entry that is not is set aside. The entries are taken out as the listing goes, which a listing allows: an entry is
    // either seen or not, and one that is seen after it was taken out is gone when it is read.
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
                SetAsideUnrecognized(name, isDirectory: true);
                continue;
            }

            // The upgrade's own lock.
            if (name is CleanupDirectoryFormat.LockFileName)
                continue;

            if (_converted.TryGetValue(name, out var convertedKind))
            {
                TakeOut(name, convertedKind);
                continue;
            }

            if (!TryClassify(name, out var kind, out var fileGuid, out string? variantId))
            {
                SetAsideUnrecognized(name, isDirectory: false);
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
    // of a waiting file, and one that failed validation is reported as damaged, its well-formed lines become lines of a lost file, and it is set aside
    // once they are in place.
    private void ConvertJournal(string name, RepoUpgradeEntryKind kind, byte[] content)
    {
        bool isValid = CleanupJournalFormat.TryParse(content, out var fileIds);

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
                TakeOut(name, kind);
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
            TakeOut(name, kind);

        _touchedEntries.Clear();
    }

    // Takes an entry whose replacement is in place, or which has none, out of the cleanup directory: a damaged journal is set aside, and any other
    // entry removed. An entry that cannot be removed where it is though nothing holds it, as a read-only file on Windows, is set aside as well: left
    // there it would be converted again by every take, each of which would write its lines once more, and nothing reads the leftovers directory. One
    // that something holds is not: it goes once it is let go. One that can be neither removed nor set aside is tried again by each later listing of
    // this upgrade, and reported as converted and not removed if it is still there at the end, which keeps the flag.
    private void TakeOut(string name, RepoUpgradeEntryKind kind)
    {
        Exception? error;

        if (kind is RepoUpgradeEntryKind.DamagedJournal)
        {
            error = TrySetAside(name, isDirectory: false, out _);
        }
        else
        {
            error = TryRemove(name, out bool isHeld);

            if (error is not null && !isHeld && TrySetAside(name, isDirectory: false, out _) is null)
                error = null;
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
    }

    // Sets aside an entry that is not recognized, unconverted. One that cannot be is left, which keeps the flag, and the next take tries again.
    //
    // An entry that the listing gave and the move did not find is left too, and is not counted as taken out. It is one that went between the two, which
    // the next listing or the next take no longer finds, or one whose name cannot be addressed: a name that is not valid UTF-8, on Linux, is listed
    // with replacement characters, under which no entry exists. Counted as taken out, that one would be listed and tried again without end.
    private void SetAsideUnrecognized(string name, bool isDirectory)
    {
        _result.AddUnrecognized(name);

        if (TrySetAside(name, isDirectory, out bool isGone) is { } error)
        {
            _result.SetLeft(name, RepoUpgradeEntryKind.Unrecognized, error);
            return;
        }

        if (isGone)
        {
            _result.SetLeft(name, RepoUpgradeEntryKind.Unrecognized, new IOException(
                "The entry was listed and was not found under its name when it was to be set aside. If it is still there, its name is one that " +
                "cannot be addressed, as a name that is not valid UTF-8: rename or remove it."));

            return;
        }

        _result.Count(RepoUpgradeEntryKind.Unrecognized);
        _removed++;
    }

    // Removes an entry. Returns null if it was removed or was gone, and the failure if it is still there; isHeld says whether that is because
    // something holds it open.
    private Exception? TryRemove(string name, out bool isHeld)
    {
        isHeld = false;
        StepHook?.Invoke(RepoUpgradeStep.EntryRemoving, name);

        try
        {
            var status = _cleanupDirectory.CombineFile(name, PathOptions.None).TryDelete().Status;

            if (status is not (FileDeleteStatus.Deleted or FileDeleteStatus.NotFound or FileDeleteStatus.DeletePending))
            {
                isHeld = status is FileDeleteStatus.InUse;
                return new IOException($"The entry could not be removed: {status}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
        }

        StepHook?.Invoke(RepoUpgradeStep.EntryRemoved, name);
        return null;
    }

    // Moves an entry into the leftovers directory, unchanged, under its own name or, if that is taken there, with a number after it. The directory is
    // created, if it is not there, and the base directory flushed, before the first entry of a run is moved into it. Returns null if the entry was set
    // aside or was not found under its name, which isGone says, and the failure if it is still in the cleanup directory: something holds it, or the
    // leftovers directory cannot be made or moved into.
    //
    // ACTS BY PATH: covered by the repository lock, as every write of the upgrade is (see PendingFile.Place).
    private Exception? TrySetAside(string name, bool isDirectory, out bool isGone)
    {
        isGone = false;

        if (!_isLeftoversDirectoryReady)
        {
            try
            {
                _leftoversDirectory.Create();
                DurableIO.FlushDirectory(_layout.BaseDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ex;
            }

            _isLeftoversDirectoryReady = true;
            StepHook?.Invoke(RepoUpgradeStep.LeftoversDirectoryCreated, null);
        }

        StepHook?.Invoke(RepoUpgradeStep.EntrySettingAside, name);

        var status = MoveStatus.NameTaken;
        string asideName = name;

        try
        {
            for (int attempt = 0; status is MoveStatus.NameTaken && attempt < MaxNameAttempts; attempt++)
            {
                asideName = attempt is 0 ? name : string.Create(CultureInfo.InvariantCulture, $"{name}.{attempt}");
                status = isDirectory ? TryMoveDirectory(name, asideName) : TryMoveFile(name, asideName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
        }

        if (status is MoveStatus.NameTaken)
        {
            return new IOException(
                $"The entry could not be set aside: its name, and the first {MaxNameAttempts - 1} numbered forms of it, are all taken in the " +
                "leftovers directory.");
        }

        if (status is MoveStatus.Moved)
            _result.AddSetAside(asideName);
        else
            isGone = true;

        StepHook?.Invoke(RepoUpgradeStep.EntrySetAside, name);
        return null;
    }

    // Moves a file of the cleanup directory into the leftovers directory without replacing anything. A move that fails for another reason throws.
    private MoveStatus TryMoveFile(string name, string asideName)
    {
        var move = _cleanupDirectory.CombineFile(name, PathOptions.None)
            .TryMoveToExclusive(_leftoversDirectory.CombineFile(asideName, PathOptions.None));

        if (move.Status is not (FileMoveStatus.Moved or FileMoveStatus.SourceNotFound or FileMoveStatus.DestinationExists))
            move.ThrowIfFailed();

        return move.Status switch
        {
            FileMoveStatus.Moved => MoveStatus.Moved,
            FileMoveStatus.SourceNotFound => MoveStatus.Gone,
            _ => MoveStatus.NameTaken,
        };
    }

    // Moves a directory of the cleanup directory into the leftovers directory, whole and without replacing anything. A move that fails for another
    // reason throws: on Windows a directory is not moved while anything in it is open.
    private MoveStatus TryMoveDirectory(string name, string asideName)
    {
        var move = _cleanupDirectory.CombineDirectory(name, PathOptions.None)
            .TryMoveToExclusive(_leftoversDirectory.CombineDirectory(asideName, PathOptions.None));

        if (move.Status is not (DirectoryMoveStatus.Moved or DirectoryMoveStatus.SourceNotFound or DirectoryMoveStatus.DestinationExists))
            move.ThrowIfFailed();

        return move.Status switch
        {
            DirectoryMoveStatus.Moved => MoveStatus.Moved,
            DirectoryMoveStatus.SourceNotFound => MoveStatus.Gone,
            _ => MoveStatus.NameTaken,
        };
    }

    // Removes the cleanup directory, which should hold nothing now, without recursion. Returns false if it cannot be removed: something came into it
    // after the last listing, or something holds it.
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

        if (extension.SequenceEqual(CleanupDirectoryFormat.IndeterminateMarkerExtension))
        {
            if (!FileId.TryParseUnsafe(stem, out var fileId))
                return false;

            kind = RepoUpgradeEntryKind.IndeterminateMarker;
            fileGuid = fileId.Guid;

            return true;
        }

        if (extension.SequenceEqual(CleanupDirectoryFormat.DeleteMarkerExtension))
        {
            if (!CleanupDirectoryFormat.TryParseFileIdAndVariant(stem, out var fileId, out variantId))
                return false;

            // A variant ID that a name in the cleanup directory can hold always fits a touch. The check keeps the conversion from throwing on one
            // that would not.
            if (variantId is { Length: > TouchMarker.MaxVariantIdLength })
                return false;

            kind = variantId is null ? RepoUpgradeEntryKind.DeleteMarker : RepoUpgradeEntryKind.VariantHint;
            fileGuid = fileId.Guid;

            return true;
        }

        bool isStaged = extension.SequenceEqual(CleanupDirectoryFormat.StagedJournalExtension);

        if (isStaged || extension.SequenceEqual(CleanupDirectoryFormat.CommittedJournalExtension))
        {
            if (!CleanupDirectoryFormat.IsJournalId(stem))
                return false;

            kind = isStaged ? RepoUpgradeEntryKind.StagedJournal : RepoUpgradeEntryKind.CommittedJournal;
            return true;
        }

        return false;
    }

    // What the move of an entry into the leftovers directory came to, but for a failure, which throws.
    private enum MoveStatus
    {
        Moved,
        Gone,
        NameTaken,
    }

    // The lost or the waiting files of an upgrade: the lines that have not been placed yet, at most a file's worth, and the entries whose last line
    // is among them. A file is placed when it is full and at the end of each listing, and the entries it completes are taken out once it is in place.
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

        // Every line of the entry has been added. It is taken out once the file that holds its last line is in place, at once if that is already so.
        public void EndEntry(string name, RepoUpgradeEntryKind kind)
        {
            if (_count is 0)
                upgrade.TakeOut(name, kind);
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
                upgrade.TakeOut(entryName, kind);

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
