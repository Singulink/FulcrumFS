namespace FulcrumFS.Backup;

/// <summary>
/// The files of a group with their names and lengths, and the entries that the names give: what a copy of the group is decided from (see
/// <see cref="BackupGroupCopyPlan"/>). It is read from the repository for the group that is copied, or given by the caller for a chain's copy of it.
/// </summary>
/// <remarks>
/// The files are in ordinal order of their names, whatever order they were listed in. One instance can be used for one listing after another, so that its lists
/// are not allocated again. Not thread-safe.
/// </remarks>
internal sealed class BackupGroupListing
{
    private readonly List<RepoGroupFile> _files = [];

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file whose group was listed last.
    /// </summary>
    public Guid FileGuid { get; private set; }

    /// <summary>
    /// Gets where the last listing found the group in the repository; <see cref="RepoGroupPlace.None"/> for a listing of a chain.
    /// </summary>
    public RepoGroupPlace Place { get; private set; }

    /// <summary>
    /// Gets the files of the last listing in ordinal order of their names, without the whole-file delete marker of a group of the repository.
    /// </summary>
    public IReadOnlyList<RepoGroupFile> Files => _files;

    /// <summary>
    /// Gets the entries that the names of <see cref="Files"/> give, each at the index of its file, and what the slots of the group hold by them.
    /// </summary>
    public RepoGroupListing Entries { get; } = new();

    /// <summary>
    /// Gets or sets the test hook that is called once the names of a group of the repository are there and nothing else of the listing is, so that a test can
    /// have the listing fail. <see langword="null"/> in all production use.
    /// </summary>
    internal Action? NamesListedHook { get; set; }

    /// <summary>
    /// Takes the lock of a file, lists its group in the repository as <see cref="ReadSourceLocked"/> does and gives the lock back.
    /// </summary>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="lockWait">The longest time to wait for the file's lock, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <param name="cancellationToken">A token that cancels the wait for the file's lock.</param>
    /// <exception cref="TimeoutException">The file's lock was not had in the time given.</exception>
    /// <exception cref="IOException">The group could not be listed, or could not be looked for.</exception>
    public async ValueTask<RepoGroupPlace> ReadSourceAsync(RepoOwner owner, Guid fileGuid, TimeSpan lockWait, CancellationToken cancellationToken)
    {
        using var fileLock = await owner.FileLocks.LockAsync(fileGuid, lockWait, cancellationToken).ConfigureAwait(false);
        return ReadSourceLocked(owner.Layout, fileGuid);
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD. Lists the group of a file in the repository, wherever it is (see
    /// <see cref="RepoGroups.ListForCopyLocked"/>), with the lengths and write times of its main files and data files as the files themselves
    /// have them. If it fails, the listing is empty.
    /// </summary>
    /// <exception cref="IOException">The group could not be listed, or could not be looked for.</exception>
    public RepoGroupPlace ReadSourceLocked(RepoLayout layout, Guid fileGuid)
    {
        Load(fileGuid, []);

        try
        {
            var place = RepoGroups.ListForCopyLocked(layout, fileGuid, _files);
            NamesListedHook?.Invoke();
            ReadEntries();
            ReadDataFiles(place is RepoGroupPlace.Retained ? layout.GetRetainedGroupDirectory(fileGuid) : layout.GetGroupDirectory(fileGuid));

            return Place = place;
        }
        catch
        {
            // Nothing of what was listed before it failed is left.
            Load(fileGuid, []);
            throw;
        }
    }

    /// <summary>
    /// Takes files that the caller has listed: those of a chain's copy of a group, as a listing of the target gives them.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="files">The files, with names relative to the group, in any order; none for a group that the chain does not have.</param>
    /// <param name="place">Where the group is in the repository, for a listing of a source; <see cref="RepoGroupPlace.None"/> for one of a chain.</param>
    public void Load(Guid fileGuid, IEnumerable<RepoGroupFile> files, RepoGroupPlace place = RepoGroupPlace.None)
    {
        FileGuid = fileGuid;
        Place = place;
        _files.Clear();
        _files.AddRange(files);
        ReadEntries();
    }

    /// <summary>
    /// Returns the index of the file with the specified name, or -1 if there is none.
    /// </summary>
    public int IndexOf(string name)
    {
        for (int i = 0; i < _files.Count; i++)
        {
            if (_files[i].Name.Equals(name, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    // Reads the length and the write time of the main files and the data files by the path of each, which gives what an open handle of it gives, and not from
    // the enumeration of the directory: NTFS keeps a copy of both in the entry of the directory that can be behind. Without its time a file could not be told
    // from another one that gets its name, so one that cannot be looked at fails the listing. Nothing removes a file while the lock is held.
    private void ReadDataFiles(IAbsoluteDirectoryPath group)
    {
        for (int i = 0; i < _files.Count; i++)
        {
            if (Entries[i].Kind is not (RepoGroupEntryKind.Main or RepoGroupEntryKind.Data))
                continue;

            var file = group.CombineFile(_files[i].Name, PathOptions.None);
            var info = new FileInfo(file.PathExport);

            if (!info.Exists)
                throw new FileNotFoundException($"The file '{file.PathDisplay}' was listed and could not be looked at.", file.PathExport);

            _files[i] = _files[i] with { Length = info.Length, WriteTimeUtc = info.LastWriteTimeUtc };
        }
    }

    private void ReadEntries()
    {
        _files.Sort(static (x, y) => string.CompareOrdinal(x.Name, y.Name));
        Entries.Load(FileGuid, _files);
    }
}
