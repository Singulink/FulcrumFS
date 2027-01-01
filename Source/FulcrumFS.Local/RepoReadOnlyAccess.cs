using System.Runtime.ExceptionServices;

namespace FulcrumFS;

/// <summary>
/// What a read-only instance has in the place of an owner (see <see cref="FileRepoOptions.ReadOnly"/>; the plan's decisions 79, 132 and 139): the open,
/// which reads the info file without the lock, and the reading of the flags of an enumeration without the lock. It takes no lock, writes nothing,
/// creates nothing and raises nothing.
/// </summary>
/// <remarks>
/// <para>
/// <b>The open</b> (<see cref="EnsureOpenAsync"/>) reads the info file and looks for the files directory. It accepts format version 3, under the
/// <c>upgrading</c> flag as well, and format version 2, whose groups format version 3 reads as they stand (the plan's section 12). It refuses format
/// version 1 with a message that says to upgrade it, and a newer format version unless its <c>read-compat-version</c> says that this library reads its
/// files. It refuses a backup chain, which has the layout of a repository and holds files that the repository has deleted. What an open found is kept, and a failure is not: the next operation opens again, so a repository that its owner upgrades
/// from format version 1 meanwhile is opened then. What is kept is replaced when the application asks for the open itself (<see cref="ReopenAsync"/>),
/// and dropped when a fetch finds the files directory gone (<see cref="ThrowIfGone"/>): nothing else tells a read-only instance, which makes no
/// health checks, that its repository was upgraded, moved or deleted, or that its volume is away.</para>
/// <para>
/// <b>The flags</b> (<see cref="ReadFileFlagsAsync"/>) are read as well as they can be without the lock (decision 132). The info file is read again
/// first, and a repository of format version 2, one under the <c>upgrading</c> flag and one of a newer format version are refused, since their journal
/// is not one this reading understands (decision 139). The files of the journal are listed, read and listed again, by
/// <see cref="JournalFileFlagsReader"/>, and the reading is made again from the second listing while the two differ: two listings that are equal show
/// that the owner's housekeeping moved no line from one file to another while they were read (see <see cref="JournalFilesListing"/>). A short pause
/// comes before each further reading, since a step of a run that changes the listing usually changes it many times in a row. A file that is
/// gone, cut short or damaged while it is read is passed over or read as the owner reads it, and a failure to read one counts only when the listings
/// agree. The damage that the reading finds is not reported: the owner reports it, and what a read-only instance sees of a file that the owner is
/// changing can look like damage.</para>
/// <para>
/// What the flags cannot say is what the owner has in memory: the files of the transactions it has not written a line for, and those it adds after the
/// reading. A file of those has no flag. The enumeration says so.</para>
/// <para>
/// <b>An instance for a backup chain</b> (the plan's 10.7) opens nothing else. Its open wants the info file to mark the directory as a chain, and the
/// <c>chain.info</c> to be that of the chain and not to say that the chain is being deleted. Its flags are the markers of the chain's unresolved files,
/// and those that the plan of an apply which has not ended adds: an apply puts its markers only after its copies, and nothing but the plan names the files
/// that it has copied before. They are read once, with the same checks before and after: the removal of a chain deletes the markers too. An apply that is
/// under way can change them during the reading.</para>
/// <para>
/// The type is safe for concurrent use.</para>
/// </remarks>
internal sealed class RepoReadOnlyAccess
{
    // How many readings of the flags are made, from a new listing each, before an enumeration gives up because the journal changed during each.
    private const int MaxFlagsReadings = 3;

    // The pause before each further reading: a run that resolves lost files or removes waiting files changes the listing once for each.
    private static readonly TimeSpan FlagsReadingPause = TimeSpan.FromMilliseconds(250);

    // The chain that the instance is for, or null for a repository.
    private readonly FileSystemBackupChain? _chain;

    private volatile OpenedRepository? _opened;
    private volatile bool _isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoReadOnlyAccess"/> class for the repository with the specified base directory. Nothing is read.
    /// </summary>
    /// <param name="baseDirectory">The base directory of the repository.</param>
    public RepoReadOnlyAccess(IAbsoluteDirectoryPath baseDirectory)
    {
        Layout = new RepoLayout(baseDirectory);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoReadOnlyAccess"/> class for a backup chain, which only the entry point for chains does (see
    /// <see cref="FileRepoBackup.OpenChainReadOnly"/>). Nothing is read.
    /// </summary>
    public RepoReadOnlyAccess(FileSystemBackupChain chain) : this(chain.Directory)
    {
        _chain = chain;
    }

    /// <summary>
    /// Gets the layout of the repository.
    /// </summary>
    public RepoLayout Layout { get; }

    /// <summary>
    /// Gets a value indicating whether the instance has been disposed: a volatile read.
    /// </summary>
    public bool IsDisposed => _isDisposed;

    /// <summary>
    /// Gets a value indicating whether an open has succeeded.
    /// </summary>
    public bool IsOpen => _opened is not null;

    /// <summary>
    /// Gets the format version of the repository when it was opened, or zero if it has not been opened.
    /// </summary>
    public int FormatVersion => _opened?.FormatVersion ?? 0;

    /// <summary>
    /// Gets the ID of the repository when it was opened, or <see langword="null"/> if it has not been opened or had none then: format version 2 has
    /// none, and the info file of a newer format version is not read beyond its versions.
    /// </summary>
    public Guid? RepositoryId => _opened?.RepositoryId;

    /// <summary>
    /// Gets or sets an action that the tests run before each reading of the flags, with the number of the reading from 1, once the listing that it
    /// reads has been made. Of a chain the first is the listing of the plans, once the chain has been checked, the second the reading of those that were listed,
    /// and the third the reading of the markers.
    /// </summary>
    internal Action<int>? FlagsReadingHook { get; set; }

    /// <summary>
    /// Marks the instance disposed. Nothing is held, so nothing is given up.
    /// </summary>
    public void Dispose() => _isDisposed = true;

    /// <summary>
    /// Opens the repository if no open has succeeded yet: reads its info file, refuses what a read-only instance does not read, and makes sure that its
    /// files directory is there. Nothing is written.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The base directory does not exist, is not a repository, or has no files directory.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    /// <exception cref="NotSupportedException">The directory is a backup chain, or the repository has format version 1, or a newer format version
    /// whose files this library does not read.</exception>
    /// <exception cref="IOException">The info file could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The info file could not be read for want of access.</exception>
    /// <exception cref="InvalidOperationException">The instance is for a backup chain, and the chain is being deleted or the directory is no chain.
    /// </exception>
    /// <exception cref="BackupTargetException">The instance is for a backup chain, and its target is not there or cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async ValueTask EnsureOpenAsync(CancellationToken cancellationToken)
    {
        if (_opened is not null)
            return;

        cancellationToken.ThrowIfCancellationRequested();

        // Two opens at the same moment read the same file and keep the same values, so neither waits for the other.
        _opened = await OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the repository again, as <see cref="EnsureOpenAsync"/> opens it the first time, and keeps what this open found in the place of what an
    /// earlier one did: the format version and the ID of a repository that was upgraded since. An open that fails changes nothing.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The base directory does not exist, is not a repository, or has no files directory.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    /// <exception cref="NotSupportedException">The directory is a backup chain, or the repository has format version 1, or a newer format version
    /// whose files this library does not read.</exception>
    /// <exception cref="IOException">The info file could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The info file could not be read for want of access.</exception>
    /// <exception cref="InvalidOperationException">The instance is for a backup chain, and the chain is being deleted or the directory is no chain.
    /// </exception>
    /// <exception cref="BackupTargetException">The instance is for a backup chain, and its target is not there or cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async ValueTask ReopenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _opened = await OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Throws if the files directory of the repository is no longer there, and forgets the open, so that the next operation opens again. A fetch
    /// that found no file calls it: with the directory gone every file reads as not found, which is an answer about the repository and not about
    /// the file.
    /// </summary>
    /// <param name="notFound">The failure of the fetch, which becomes the inner exception, or <see langword="null"/> at the end of an enumeration.</param>
    /// <exception cref="DirectoryNotFoundException">The files directory is not there.</exception>
    public void ThrowIfGone(Exception? notFound)
    {
        if (Layout.FilesDirectory.Exists)
            return;

        _opened = null;

        throw new DirectoryNotFoundException(
            $"The files directory of the FulcrumFS {What} at '{Layout.BaseDirectory.PathDisplay}' is no longer there: the {What} was moved " +
            "or deleted after this read-only instance opened it, or its volume is away. No file can be read until it is back.",
            notFound);
    }

    /// <summary>
    /// Throws if what an enumeration has walked is no longer there, as <see cref="ThrowIfGone"/> does. A chain is checked again as at its open, so this also
    /// throws if the chain is being deleted.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The files directory or the chain is not there.</exception>
    /// <exception cref="InvalidOperationException">The chain is being deleted.</exception>
    /// <exception cref="BackupTargetException">The target of the chain is not there or cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async ValueTask ThrowIfGoneAsync(CancellationToken cancellationToken)
    {
        if (_chain is not null)
            await CheckChainAsync(_chain, cancellationToken).ConfigureAwait(false);
        else
            ThrowIfGone(null);
    }

    /// <summary>
    /// Reads the flags of an enumeration without the lock (see the remarks of the type), on a thread of the thread pool.
    /// </summary>
    /// <exception cref="NotSupportedException">The repository has format version 2, is being upgraded, or has a newer format version, or the directory
    /// is a backup chain.</exception>
    /// <exception cref="DirectoryNotFoundException">The base directory or a directory of the journal is missing, or the directory of the markers of a chain.
    /// </exception>
    /// <exception cref="InvalidDataException">The info file is malformed, or a plan of a chain is.</exception>
    /// <exception cref="IOException">A file or a directory of the journal could not be read, or the journal changed during each reading.</exception>
    /// <exception cref="UnauthorizedAccessException">A file or a directory of the journal could not be read for want of access.</exception>
    /// <exception cref="InvalidOperationException">The instance is for a backup chain, and the chain is being deleted or the directory is no chain.
    /// </exception>
    /// <exception cref="BackupTargetException">The instance is for a backup chain, and its target is not there or cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async ValueTask<RepoFileFlags> ReadFileFlagsAsync(CancellationToken cancellationToken)
    {
        // The reading is synchronous I/O over the whole journal. ForceYielding without ContinueOnCapturedContext is Task.Yield without capturing the
        // caller's synchronization context.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        if (_chain is not null)
            return await ReadChainFlagsAsync(_chain, cancellationToken).ConfigureAwait(false);

        ThrowIfNotEnumerable(ReadInfoFile());

        var journal = Layout.Journal;
        var listing = new JournalFilesListing();
        var next = new JournalFilesListing();

        listing.Read(journal);

        for (int reading = 1; ; reading++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FlagsReadingHook?.Invoke(reading);

            var flags = new JournalFileFlagsTable();
            IOException? failure = null;

            // The damage that the reader lists is left: see the remarks of the type.
            using (var reader = new JournalFileFlagsReader(journal))
            {
                try
                {
                    reader.Read(flags, listing, cancellationToken);
                }
                catch (IOException ex)
                {
                    // A file of the input that a run consumed meanwhile, or one that changed while it was read: the next listing tells.
                    failure = ex;
                }
            }

            next.Read(journal);

            if (next.IsSameAs(listing))
            {
                if (failure is not null)
                    ExceptionDispatchInfo.Throw(failure);

                flags.Complete();
                return new RepoFileFlags(flags);
            }

            if (reading is MaxFlagsReadings)
            {
                throw new IOException(
                    $"The records of the FulcrumFS repository at '{Layout.BaseDirectory.PathDisplay}' changed during each of {MaxFlagsReadings} " +
                    "readings, as the housekeeping of the instance that owns the repository changes them, so the enumeration could not read the state " +
                    "of its files. Nothing was enumerated. Enumerate again.",
                    failure);
            }

            (listing, next) = (next, listing);
            await Task.Delay(FlagsReadingPause, cancellationToken).ConfigureAwait(false);
        }
    }

    private string What => _chain is null ? "repository" : "backup chain";

    // Reads the info file, and refuses a backup chain. One of a newer format version, whose info file is not read beyond its versions, is told by its
    // chain.info alone.
    private InfoFileReadResult ReadInfoFile()
    {
        var result = Layout.ReadInfoFileOfAnyVersion();
        Layout.ThrowIfBackupChain(result.File);

        return result;
    }

    // An instance for a repository has nothing to wait for.
    private ValueTask<OpenedRepository> OpenAsync(CancellationToken cancellationToken)
    {
        return _chain is null ? ValueTask.FromResult(Open()) : OpenChainAsync(_chain, cancellationToken);
    }

    private async ValueTask<OpenedRepository> OpenChainAsync(FileSystemBackupChain chain, CancellationToken cancellationToken)
    {
        await CheckChainAsync(chain, cancellationToken).ConfigureAwait(false);
        return new OpenedRepository(InfoFile.SupportedVersion, chain.Address.RepositoryId);
    }

    // What the open of a chain checks, and each enumeration of one again. Returns what its chain.info says. All is read, and nothing is held: a chain can be
    // written to, closed and marked for deletion at any moment after this.
    private async ValueTask<BackupChainInfoFile> CheckChainAsync(FileSystemBackupChain chain, CancellationToken cancellationToken)
    {
        BackupChainInfoFile file;
        string path = chain.Directory.PathDisplay;

        // A target that is away is told from a chain that does not exist.
        chain.ThrowIfNotReachable();

        if (!FileSystemBackupChain.Exists(chain.InfoFile))
            throw NoChain();

        var result = Layout.ReadInfoFileOfAnyVersion();

        if (result.Status is InfoFileReadStatus.NewerFormat)
        {
            throw new NotSupportedException(
                $"The backup chain at '{path}' has format version {result.Versions.Format}, which is newer than this version of FulcrumFS supports " +
                $"({InfoFile.SupportedVersion}).");
        }

        if (!result.File!.IsBackupChain)
        {
            if (Layout.HasChainInfo)
                throw new InvalidDataException($"The info file of the backup chain at '{path}' is damaged: it does not mark the directory as a chain.");

            throw new InvalidOperationException(
                $"The directory '{path}' is a FulcrumFS repository and not a backup chain of one. To read it, open it with " +
                $"{nameof(FileRepo)}.{nameof(FileRepo.OpenReadOnly)}.");
        }

        var reader = new FileSystemBackupReader(chain);

        await using (reader.ConfigureAwait(false))
        {
            if (await BackupChainInfoReader.TryReadAsync(reader, chain.Address, cancellationToken).ConfigureAwait(false) is not { } info)
                throw NoChain();

            file = info.File;

            if (file.IsBeingDeleted)
            {
                throw new InvalidOperationException(
                    $"The backup chain at '{path}' is being deleted, and some of the files that it held may be gone, so it cannot be opened.");
            }
        }

        if (!Layout.FilesDirectory.Exists)
            throw new DirectoryNotFoundException($"The backup chain at '{path}' is damaged: its files directory is missing.");

        return file;

        DirectoryNotFoundException NoChain() => new(
            $"There is no backup chain at '{path}': the directory does not exist or is not that of a chain, or the chain was only half created or is all but " +
            "deleted.");
    }

    // The flags of the files of a chain (the plan's 10.7): those with a marker were unresolved in the last run that was applied, and of those that an apply which
    // has not ended was to add nothing says yet which are.
    private async ValueTask<RepoFileFlags> ReadChainFlagsAsync(FileSystemBackupChain chain, CancellationToken cancellationToken)
    {
        var info = await CheckChainAsync(chain, cancellationToken).ConfigureAwait(false);

        const string prefix = BackupChainLayout.IndeterminateDirectoryKey + "/";
        var flags = new JournalFileFlagsTable();
        var reader = new FileSystemBackupReader(chain);

        await using (reader.ConfigureAwait(false))
        {
            // The plans come before the markers: an apply puts its markers before it deletes its plan, so one that ends in between is seen by its markers.
            FlagsReadingHook?.Invoke(1);
            await AddPlannedFilesAsync(reader, info, flags, cancellationToken).ConfigureAwait(false);

            FlagsReadingHook?.Invoke(3);

            await foreach (var marker in reader.ListAsync(prefix, cancellationToken).ConfigureAwait(false))
            {
                if (BackupText.TryParseFileId(marker.Key.AsSpan(prefix.Length), out var fileGuid))
                    flags.Add(fileGuid, JournalFileFlags.Indeterminate);
            }
        }

        // That a file has no marker says something only if the markers were not deleted with the chain meanwhile, and are not lost. A chain has their directory
        // from before it has a chain.info until its removal, also when it is empty.
        await CheckChainAsync(chain, cancellationToken).ConfigureAwait(false);
        var markersDirectory = chain.Directory.CombineDirectory(BackupChainLayout.IndeterminateDirectoryKey, PathOptions.None);

        if (!markersDirectory.Exists)
        {
            throw new DirectoryNotFoundException(
                $"The backup chain at '{chain.Directory.PathDisplay}' is damaged: its directory '{markersDirectory.Name}' is missing, so it cannot be said which " +
                "of its files are indeterminate. Nothing was enumerated.");
        }

        flags.Complete();
        return new RepoFileFlags(flags);
    }

    // Adds the files that the plan of an apply which has not committed its manifest brings to the chain. A plan up to the newest run of the chain means nothing.
    // That run is the higher of the newest manifest and the run the chain is as of, whose manifest a trim can have removed.
    private async ValueTask AddPlannedFilesAsync(
        FileSystemBackupReader reader, BackupChainInfoFile chain, JournalFileFlagsTable flags, CancellationToken cancellationToken)
    {
        const string prefix = BackupChainLayout.BackupsDirectoryKey + "/";
        var address = new BackupChainAddress(chain.RepositoryId, chain.ChainId);
        var rules = new BackupContentRules(chain.Content);
        var planRuns = new List<long>();
        long newestRun = chain.AsOf?.Run ?? 0;

        await foreach (var info in reader.ListAsync(prefix, cancellationToken).ConfigureAwait(false))
        {
            if (!BackupRunFileName.TryParse(info.Key.AsSpan(prefix.Length), out var name))
                continue;

            if (name.Kind is BackupRunFileKind.Manifest)
                newestRun = Math.Max(newestRun, name.Run);
            else if (name.Kind is BackupRunFileKind.ManifestPlan)
                planRuns.Add(name.Run);
        }

        FlagsReadingHook?.Invoke(2);

        foreach (long run in planRuns.Where(r => r > newestRun))
        {
            string key = BackupChainLayout.GetPlanKey(run);

            try
            {
                var source = await reader.OpenReadAsync(key, 0, cancellationToken).ConfigureAwait(false);
                await using var disposeSource = source.ConfigureAwait(false);
                using var plan = ManifestReader.Open(source.Content, isPlan: true);

                if (plan.Header.ChainId != chain.ChainId || plan.Header.LastRun != run)
                    throw new InvalidDataException($"It is that of run {plan.Header.LastRun} of the chain '{plan.Header.ChainId}'.");

                while (plan.TryRead(out var line))
                {
                    if (rules.IsCopyPlanned(line.Kind))
                        flags.Add(line.FileGuid, JournalFileFlags.Indeterminate);
                }
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
            {
                // The apply has ended since the listing.
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException(
                    $"The file '{key}' of the backup chain '{address}', which names the files that a backup that has not completed adds, is damaged: " +
                    ex.Message, ex);
            }
        }
    }

    private OpenedRepository Open()
    {
        var result = ReadInfoFile();
        var versions = result.Versions;
        OpenedRepository opened;

        if (result.Status is InfoFileReadStatus.NewerFormat)
        {
            if (versions.ReadCompat > InfoFile.SupportedVersion)
            {
                throw new NotSupportedException(
                    $"The FulcrumFS repository at '{Layout.BaseDirectory.PathDisplay}' has format version {versions.Format}, whose files only a " +
                    $"library that supports format version {versions.ReadCompat} reads. This version of FulcrumFS supports format version " +
                    $"{InfoFile.SupportedVersion}.");
            }

            opened = new OpenedRepository(versions.Format, RepositoryId: null);
        }
        else if (versions.Format is (int)RepoFormatVersion.Version1)
        {
            throw new NotSupportedException(
                $"The FulcrumFS repository at '{Layout.BaseDirectory.PathDisplay}' has format version 1, which a read-only instance does not read. " +
                $"Upgrade it first: an instance that is not read-only, with {nameof(FileRepoOptions)}." +
                $"{nameof(FileRepoOptions.MinimumFormatVersion)} set to {nameof(RepoFormatVersion.Version3)} or {nameof(RepoFormatVersion.Latest)}, " +
                $"upgrades it to format version {InfoFile.SupportedVersion} in place when it opens it, which cannot be undone; " +
                $"{nameof(FileRepo)}.{nameof(FileRepo.DryRunUpgrade)} reports what the upgrade would do without changing anything. To keep the " +
                "repository as it is, read it with FulcrumFS 2.x.");
        }
        else
        {
            // SEAM (the plan's phase 3): the detaching flag is not looked at. A read-only instance reads the groups, which a detach does not change.
            opened = new OpenedRepository(versions.Format, result.File!.RepositoryId);
        }

        if (!Layout.FilesDirectory.Exists)
        {
            throw new DirectoryNotFoundException(
                $"The FulcrumFS repository at '{Layout.BaseDirectory.PathDisplay}' is in an incomplete state: its files directory is missing. An " +
                "instance that is not read-only repairs it when it opens it with creation allowed.");
        }

        return opened;
    }

    private void ThrowIfNotEnumerable(InfoFileReadResult result)
    {
        string path = Layout.BaseDirectory.PathDisplay;

        if (result.Status is InfoFileReadStatus.NewerFormat)
        {
            throw new NotSupportedException(
                $"The FulcrumFS repository at '{path}' has format version {result.Versions.Format}, which is newer than this version of FulcrumFS " +
                $"supports ({InfoFile.SupportedVersion}): a read-only instance fetches and opens its files, and does not enumerate them.");
        }

        var info = result.File!;

        if (info.Versions.Format is not InfoFile.SupportedVersion)
        {
            throw new NotSupportedException(
                $"The FulcrumFS repository at '{path}' has format version {info.Versions.Format}: a read-only instance fetches and opens its files, " +
                "and does not enumerate them, because that format keeps what the flags of an enumeration say in its cleanup directory. Enumerate " +
                $"it once it has been upgraded to format version {InfoFile.SupportedVersion}.");
        }

        if (info.IsUpgrading)
        {
            throw new NotSupportedException(
                $"The FulcrumFS repository at '{path}' is being upgraded to format version {InfoFile.SupportedVersion}: a read-only instance " +
                "fetches and opens its files meanwhile, and does not enumerate them until the upgrade is done. The instance that owns the " +
                "repository finishes the upgrade when it opens it.");
        }
    }

    // What an open found: the format version, and the repository ID, which format version 2 does not have.
    private sealed record OpenedRepository(int FormatVersion, Guid? RepositoryId);
}
