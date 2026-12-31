using FulcrumFS.Backup;

namespace FulcrumFS;

/// <summary>
/// The layout of a format version 3 repository: where its files and directories are, how the layout is created on a new directory, and what an instance
/// requires of it before it works on it.
/// </summary>
/// <remarks>
/// <para>
/// The layout, with what this type creates marked by a star:</para>
/// <code>
/// fulcrumfs.info      *  the format version, the repository ID and the flags (InfoFile)
/// fulcrumfs.lock         created by the first instance that takes the lock, and never deleted
/// fulcrumfs.session      created by the first instance that takes the lock (SessionFile)
/// fulcrumfs.lastrun      written by a housekeeping run (RepoLastRunFile)
/// files/              *  the groups, as in format version 2
/// temp/               *  working directories, and groups on their way out (RepoTempDirectory)
/// journal/            *  the journal: its segments and its carry (JournalDirectory)
/// journal/lost/       *  the lost files, one for each lost transaction
/// journal/waiting/    *  the day folders of the waiting files
/// touched/            *  the touches (TouchedDirectory)
/// retained/           *  groups removed from files/ that are not yet destroyed
/// backup/                only with a backup policy (BackupDirectory)
/// upgrade-leftovers/     only after an upgrade from format version 1 or 2 set something aside, which nothing reads (RepoUpgrade)
/// </code>
/// <para>
/// This type does the file system work only and takes no lock. The owner creates and verifies a layout while it holds the repository lock (see
/// <see cref="RepoOwner"/>), except for <see cref="PrepareForCreate"/> and <see cref="IsRepository"/>, which it calls before it opens the lock file so that
/// no lock file is left in a directory that is not a repository.</para>
/// <para>
/// <b>An info file that is being replaced can look as if it was missing.</b> On Windows the name is not there at some moments of a rename that replaces it,
/// which has been seen to last for a tenth of a second, and an open at such a moment can also be denied. The info file is never deleted, and only the
/// holder of the repository lock replaces it, so the lock file, which is never deleted either, is there whenever this can happen. Whoever does not hold the
/// lock therefore looks for the info file again, for up to <see cref="InfoFileWait"/>, before it believes that it is missing beside a lock file. A
/// directory without a lock file is answered for at once.</para>
/// <para>
/// The names <c>retained</c> and <c>$deleted</c> are placeholders until format version 3 ships, like the other names of the format.</para>
/// </remarks>
internal sealed class RepoLayout
{
    /// <summary>
    /// The name of the directory that holds the groups removed from the files directory that are not yet destroyed.
    /// </summary>
    public const string RetainedDirectoryName = "retained";

    /// <summary>
    /// The name of the whole-file delete marker: an empty file in a group that says the file is deleted and only its removal is pending.
    /// </summary>
    public const string DeletedMarkerName = "$deleted";

    private static readonly TimeSpan InfoFileRetryDelay = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoLayout"/> class for the repository with the specified base directory. Nothing is read or created.
    /// </summary>
    public RepoLayout(IAbsoluteDirectoryPath baseDirectory)
    {
        BaseDirectory = baseDirectory;
        InfoFilePath = baseDirectory.CombineFile(FileRepoPaths.InfoFileName, PathOptions.None);
        LockFilePath = baseDirectory.CombineFile(FileRepoPaths.RepoLockFileName, PathOptions.None);
        SessionFilePath = baseDirectory.CombineFile(SessionFile.FileName, PathOptions.None);
        LastRunFilePath = baseDirectory.CombineFile(RepoLastRunFile.FileName, PathOptions.None);
        FilesDirectory = baseDirectory.CombineDirectory(FileRepoPaths.FilesDirectoryName, PathOptions.None);
        TempDirectory = baseDirectory.CombineDirectory(FileRepoPaths.TempDirectoryName, PathOptions.None);
        RetainedDirectory = baseDirectory.CombineDirectory(RetainedDirectoryName, PathOptions.None);
        Journal = new JournalDirectory(baseDirectory);
        Touched = new TouchedDirectory(baseDirectory);
        Backup = new BackupDirectory(baseDirectory);
    }

    /// <summary>
    /// Gets the base directory of the repository.
    /// </summary>
    public IAbsoluteDirectoryPath BaseDirectory { get; }

    /// <summary>
    /// Gets the path of the info file.
    /// </summary>
    public IAbsoluteFilePath InfoFilePath { get; }

    /// <summary>
    /// Gets the path of the lock file.
    /// </summary>
    public IAbsoluteFilePath LockFilePath { get; }

    /// <summary>
    /// Gets the path of the session file.
    /// </summary>
    public IAbsoluteFilePath SessionFilePath { get; }

    /// <summary>
    /// Gets the path of the file that records the time of the last completed housekeeping run (see <see cref="RepoLastRunFile"/>).
    /// </summary>
    public IAbsoluteFilePath LastRunFilePath { get; }

    /// <summary>
    /// Gets the directory that holds the groups.
    /// </summary>
    public IAbsoluteDirectoryPath FilesDirectory { get; }

    /// <summary>
    /// Gets the directory that holds working directories and the groups that are being removed.
    /// </summary>
    public IAbsoluteDirectoryPath TempDirectory { get; }

    /// <summary>
    /// Gets the directory that holds the groups removed from the files directory that are not yet destroyed.
    /// </summary>
    public IAbsoluteDirectoryPath RetainedDirectory { get; }

    /// <summary>
    /// Gets the journal directory.
    /// </summary>
    public JournalDirectory Journal { get; }

    /// <summary>
    /// Gets the touched directory.
    /// </summary>
    public TouchedDirectory Touched { get; }

    /// <summary>
    /// Gets the paths of the backup directory, which is there only with a backup policy.
    /// </summary>
    public BackupDirectory Backup { get; }

    /// <summary>
    /// Gets a value indicating whether the base directory holds an info file, which is what makes a directory a repository. One look at the file system, which
    /// can miss an info file that another instance is replacing (see the remarks of the type).
    /// </summary>
    public bool IsRepository => InfoFilePath.Exists;

    /// <summary>
    /// Gets a value indicating whether the base directory holds the <c>chain.info</c> of a backup chain, which no repository has.
    /// </summary>
    public bool HasChainInfo => BaseDirectory.CombineFile(BackupChainLayout.ChainInfoFileKey, PathOptions.None).Exists;

    /// <summary>
    /// Gets or sets how long an info file that is missing or denied beside a lock file is looked for again (see the remarks of the type). Only the tests set
    /// it.
    /// </summary>
    internal TimeSpan InfoFileWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets the directory of the group of a file in the files directory: <c>files/{shard}/{shard}/{file-id}</c>, as in format version 2.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    public IAbsoluteDirectoryPath GetGroupDirectory(Guid fileGuid) => GetGroupDirectory(FilesDirectory, fileGuid);

    /// <summary>
    /// Gets the directory that the group of a file has in the retained directory once a committed deletion has moved it there.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    public IAbsoluteDirectoryPath GetRetainedGroupDirectory(Guid fileGuid) => GetGroupDirectory(RetainedDirectory, fileGuid);

    /// <summary>
    /// Gets the path of the whole-file delete marker of a group.
    /// </summary>
    public static IAbsoluteFilePath GetDeletedMarker(IAbsoluteDirectoryPath groupDirectory)
    {
        return groupDirectory.CombineFile(DeletedMarkerName, PathOptions.None);
    }

    /// <summary>
    /// Makes sure that a repository can be created in the base directory, before anything is written into it: creates the directory if it is missing, and
    /// refuses a directory that is not a repository and holds something that a repository does not.
    /// </summary>
    /// <remarks>
    /// This guards against a base directory that was pointed at the wrong place, as format version 2 does. A lock file, a session file and the temporary
    /// file of an info file may be there: a creation that was interrupted before the info file was written leaves them. Anything else can be that of a
    /// repository whose info file another instance is replacing, or has created since the first look, so the info file is looked for again before the
    /// directory is refused.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The directory is not a repository and contains content that does not belong to one.</exception>
    /// <exception cref="NotSupportedException">The directory holds the <c>chain.info</c> of a backup chain.</exception>
    public void PrepareForCreate()
    {
        ThrowIfBackupChain(null);

        if (IsRepository)
            return;

        if (!BaseDirectory.Exists)
        {
            BaseDirectory.Create();
            return;
        }

        foreach (var entry in BaseDirectory.GetChildEntries())
        {
            if (entry is IAbsoluteFilePath { Name: FileRepoPaths.RepoLockFileName or SessionFile.FileName or InfoFile.TempFileName })
                continue;

            if (WaitForInfoFile())
                return;

            throw new InvalidOperationException(
                $"Cannot initialize a FulcrumFS repository at '{BaseDirectory.PathDisplay}': the directory contains content that does not belong to a " +
                "repository. Repository directories must be empty or contain only repository-managed content on initial creation.");
        }
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Creates the layout if the base directory holds no repository, or restores the directories that an
    /// existing format version 3 repository is missing.
    /// </summary>
    /// <param name="utcNow">The current time in UTC, which a new repository records as the time it was created.</param>
    /// <remarks>
    /// <para>
    /// The info file is written first, with a new random repository ID, so that a creation that is interrupted leaves a directory that is recognisable
    /// as a repository and that the next call completes. The directories follow, each flushed with the directory that holds it.</para>
    /// <para>
    /// The repository lock is what keeps two instances from creating the same repository with two different IDs.</para>
    /// </remarks>
    /// <exception cref="NotSupportedException">The base directory is a backup chain, or holds a repository that this type cannot own (see
    /// <see cref="ReadInfoFile"/>).</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    public void CreateOrRepair(DateTime utcNow)
    {
        if (IsRepository)
        {
            // Nothing is created in a repository of another format version, or in one that a detach has not finished with.
            ReadInfoFile();
        }
        else
        {
            ThrowIfBackupChain(null);
            InfoFile.CreateNew(utcNow).Write(BaseDirectory);
        }

        CreateDirectories();
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Creates the directories of the layout that are missing, each flushed with the directory that holds
    /// it. This alone does not make the base directory a repository: a restore does it first and writes the info file last (see <see cref="RestoreWriter"/>).
    /// </summary>
    public void CreateDirectories()
    {
        FilesDirectory.Create();
        TempDirectory.Create();
        RetainedDirectory.Create();
        Journal.Create();
        Touched.Create();

        DurableIO.FlushDirectory(BaseDirectory);
    }

    /// <summary>
    /// Reads the info file and makes sure that it describes a repository that an instance of this library can own: of format version 3, with no detach
    /// under way. An upgrade may be under way: the owner carries it on before it gets here (see <see cref="RepoUpgrade"/>), and one that is still under
    /// way has left entries that it could not convert yet, which do not keep the repository from being used.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The base directory does not exist or is not a repository.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    /// <exception cref="NotSupportedException">The directory is a backup chain, or the repository has another format version, or a detach of it is under
    /// way, which is not built yet (see the remarks).</exception>
    /// <remarks>
    /// <para>
    /// <b>Open (to settle with the owner of the project).</b> Three refusals here stand in for work of later slices or are the smallest thing that is
    /// safe meanwhile:</para>
    /// <list type="bullet">
    /// <item>A repository of format version 1 or 2 is refused. The owner upgrades one before it reads the info file here, if it is allowed to, and
    /// refuses it with a message of its own if not.</item>
    /// <item>A repository whose info file says that a detach is under way is refused. Whoever builds the detach resumes it here instead.</item>
    /// <item>A repository of a newer format version is refused whatever its <c>clean-compat-version</c> says, because the info file of a newer
    /// version is not interpreted beyond its versions, and an owner has to know whether a backup policy is attached.</item>
    /// </list>
    /// <para>
    /// Whether a policy that the info file says is attached can be read from <c>backup/policy</c> is not checked here: the owner reads it once it has read
    /// this file (see <see cref="RepoOwner"/>).</para>
    /// </remarks>
    public InfoFile ReadInfoFile()
    {
        var info = ReadAnyInfoFile();

        if (info.Versions.Format != InfoFile.SupportedVersion)
        {
            throw new NotSupportedException(
                $"The FulcrumFS repository at '{BaseDirectory.PathDisplay}' has format version {info.Versions.Format}. Only format version " +
                $"{InfoFile.SupportedVersion} can be opened by this type.");
        }

        if (info.IsDetaching)
        {
            throw new NotSupportedException(
                $"The FulcrumFS repository at '{BaseDirectory.PathDisplay}' has a detach under way, which this type cannot resume.");
        }

        return info;
    }

    /// <summary>
    /// Reads the info file of a repository of any format version that this library reads, 1 to 3, and refuses a backup chain, with no look at the other
    /// flags: what an upgrade reads.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The base directory does not exist or is not a repository.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    /// <exception cref="NotSupportedException">The directory is a backup chain, or the repository has a format version newer than this library supports.
    /// </exception>
    public InfoFile ReadAnyInfoFile()
    {
        var result = ReadInfoFileOfAnyVersion();

        if (result.Status is InfoFileReadStatus.NewerFormat)
        {
            throw new NotSupportedException(
                $"The FulcrumFS repository at '{BaseDirectory.PathDisplay}' has format version {result.Versions.Format}, which is newer than this " +
                $"version of FulcrumFS supports ({InfoFile.SupportedVersion}).");
        }

        var info = result.File!;
        ThrowIfBackupChain(info);

        return info;
    }

    /// <summary>
    /// Throws if the directory is a backup chain: if its info file marks it as one, or if it holds a <c>chain.info</c>, which only a chain has. A chain has
    /// the layout of a repository, so nothing else keeps it from being opened as one: read-only it would serve files that the repository has deleted, and
    /// with full access it would be taken over.
    /// </summary>
    /// <param name="info">The info file, or <see langword="null"/> if there is none or it is that of a newer format version, whose mark is not read.</param>
    /// <remarks>
    /// The <c>chain.info</c> tells where the mark cannot: where the info file has lost it, and in a chain of a newer format version whose files this library
    /// reads. A chain that is only half created has the mark alone.
    /// </remarks>
    /// <exception cref="NotSupportedException">The directory is a backup chain.</exception>
    public void ThrowIfBackupChain(InfoFile? info)
    {
        if (info is { IsBackupChain: true })
        {
            throw new NotSupportedException(
                $"The directory '{BaseDirectory.PathDisplay}' is a backup chain of a FulcrumFS repository and cannot be opened as a repository: it still " +
                $"holds files that the repository has deleted. To read it, open it with {nameof(FileRepoBackup)}.{nameof(FileRepoBackup.OpenChainReadOnly)}.");
        }

        if (HasChainInfo)
        {
            throw new NotSupportedException(
                $"The directory '{BaseDirectory.PathDisplay}' holds a '{BackupChainLayout.ChainInfoFileKey}', which only a backup chain of a FulcrumFS " +
                "repository has, and cannot be opened as a repository, whatever its info file says: a chain still holds files that the repository has " +
                $"deleted. To read it, open it with {nameof(FileRepoBackup)}.{nameof(FileRepoBackup.OpenChainReadOnly)}.");
        }
    }

    /// <summary>
    /// Reads the info file of a repository of any format version, a newer one than this library supports included, with no look at its flags: what a
    /// read-only instance reads (see <see cref="RepoReadOnlyAccess"/>). The result is <see cref="InfoFileReadStatus.Valid"/>, or
    /// <see cref="InfoFileReadStatus.NewerFormat"/> with the versions alone.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The base directory does not exist or is not a repository.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    public InfoFileReadResult ReadInfoFileOfAnyVersion()
    {
        InfoFileReadResult result;

        try
        {
            result = ReadReplaceableInfoFile();
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (!BaseDirectory.Exists)
                throw new DirectoryNotFoundException($"The file repository base directory '{BaseDirectory.PathDisplay}' was not found.", ex);

            throw new DirectoryNotFoundException($"The directory '{BaseDirectory.PathDisplay}' is not a FulcrumFS repository.", ex);
        }

        if (result.Status is InfoFileReadStatus.NotAnInfoFile or InfoFileReadStatus.Malformed)
            throw new InvalidDataException($"The info file of the FulcrumFS repository at '{BaseDirectory.PathDisplay}' cannot be read: {result.Problem}");

        return result;
    }

    /// <summary>
    /// Makes sure that the directories an instance works on are there, and creates the working directory if it is missing, which needs no repair by its
    /// owner: nothing in it is ever required.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">A directory of the layout is missing. A creating open restores it.</exception>
    public void VerifyDirectories()
    {
        if (!FilesDirectory.Exists || !Journal.Directory.Exists || !Journal.LostDirectory.Exists || !Journal.WaitingDirectory.Exists ||
            !Touched.Directory.Exists || !RetainedDirectory.Exists)
        {
            throw new DirectoryNotFoundException(
                $"The FulcrumFS repository at '{BaseDirectory.PathDisplay}' is in an incomplete state. Open it with creation allowed to repair it.");
        }

        TempDirectory.Create();
    }

    private InfoFileReadResult ReadReplaceableInfoFile()
    {
        var retry = RetryTimer.Start(InfoFileWait, InfoFileRetryDelay);

        while (true)
        {
            try
            {
                return InfoFile.Read(BaseDirectory);
            }
            catch (IOException ex) when (
                ex is FileNotFoundException or UnauthorizedIOAccessException or FileDeletePendingException && LockFilePath.Exists)
            {
                if (!retry.TryWait(CancellationToken.None))
                    throw;
            }
        }
    }

    // Returns whether there is an info file, which is looked for again as long as it can be one that is being replaced.
    private bool WaitForInfoFile()
    {
        var retry = RetryTimer.Start(InfoFileWait, InfoFileRetryDelay);

        while (!IsRepository)
        {
            if (!LockFilePath.Exists || !retry.TryWait(CancellationToken.None))
                return false;
        }

        return true;
    }

    private static IAbsoluteDirectoryPath GetGroupDirectory(IAbsoluteDirectoryPath root, Guid fileGuid)
    {
        Span<char> path = stackalloc char[BackupChainLayout.GroupPathLength];
        BackupChainLayout.FormatGroupPath(fileGuid, path);

        return root.CombineDirectory(path, PathFormat.Universal, PathOptions.None);
    }
}
