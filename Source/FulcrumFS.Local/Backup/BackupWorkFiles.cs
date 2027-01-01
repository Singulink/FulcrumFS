namespace FulcrumFS.Backup;

/// <summary>
/// The local files that the work on a chain needs while it goes on: the plans and the manifests that it writes before they are put, and those of the chain that
/// it reads. They are in a directory of their own, in the working directory of the repository or elsewhere, which goes with the dispose.
/// </summary>
internal sealed class BackupWorkFiles : IDisposable
{
    private readonly IAbsoluteDirectoryPath _directory;

    // Not used for a directory that is not in that of a repository.
    private readonly RepoTempDirectory.Entry _entry;

    private int _count;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupWorkFiles"/> class and creates the directory.
    /// </summary>
    /// <param name="temp">The working directory of the repository.</param>
    /// <param name="chainId">The ID of the chain, which the directory is named after.</param>
    /// <exception cref="IOException">The directory could not be created.</exception>
    public BackupWorkFiles(RepoTempDirectory temp, Guid chainId)
    {
        _entry = temp.Reserve(chainId);
        _directory = _entry.Path;

        try
        {
            _directory.Create();
        }
        catch
        {
            _entry.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupWorkFiles"/> class for work that has no repository, and creates the directory. Nothing clears away what a
    /// crash leaves of it.
    /// </summary>
    /// <param name="parentDirectory">An existing directory, or <see langword="null"/> for that of the system for temporary files.</param>
    /// <param name="prefix">What the name of the directory begins with.</param>
    /// <exception cref="IOException">The directory could not be created (including <see cref="UnauthorizedIOAccessException"/>).</exception>
    public BackupWorkFiles(IAbsoluteDirectoryPath? parentDirectory, string prefix)
    {
        if (parentDirectory is null)
        {
            // Nobody else can open it, on systems where that directory is shared.
            try
            {
                _directory = DirectoryPath.ParseAbsolute(Directory.CreateTempSubdirectory(prefix).FullName, PathOptions.None);
            }
            catch (UnauthorizedAccessException ex)
            {
                // The runtime reports a denied access with an exception that is not an I/O exception, and not with the one that the path library has for it.
                throw new UnauthorizedIOAccessException($"The directory for temporary files '{Path.GetTempPath()}' cannot be written to. {ex.Message}", ex);
            }

            return;
        }

        _directory = parentDirectory.CombineDirectory($"{prefix}{Guid.NewGuid():N}", PathOptions.None);
        _directory.Create();
    }

    /// <summary>
    /// Opens a file of the directory, or a change set, for reading from its start to its end.
    /// </summary>
    public static FileStream OpenRead(IAbsoluteFilePath file)
    {
        return file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);
    }

    /// <summary>
    /// Returns a file as the content of an object. It must stay as it is until the object was put.
    /// </summary>
    public static BackupContent GetContent(IAbsoluteFilePath file)
    {
        return new BackupContent(
            file.Length, null, _ => new(file.OpenAsyncStream(FileMode.Open, FileAccess.Read, FileShare.Read, options: FileOptions.SequentialScan)));
    }

    /// <summary>
    /// Creates a file and opens it for writing.
    /// </summary>
    public FileStream Create(out IAbsoluteFilePath file)
    {
        file = _directory.CombineFile($"{++_count}.tmp", PathOptions.None);
        return file.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 0);
    }

    /// <summary>
    /// Deletes a file that is not needed any more. One that cannot be deleted goes with the directory.
    /// </summary>
    public void Delete(IAbsoluteFilePath file)
    {
        try
        {
            file.TryDelete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Reads an object of a chain into a new file. Returns <see langword="null"/> if it is not there.
    /// </summary>
    /// <returns>The file, and the tag of the object.</returns>
    /// <exception cref="BackupTargetException">The object could not be read.</exception>
    /// <exception cref="IOException">The file could not be written.</exception>
    public async ValueTask<(IAbsoluteFilePath File, string Tag)?> TryDownloadAsync(BackupChainReader reader, string key, CancellationToken cancellationToken)
    {
        BackupObjectStream source;

        try
        {
            source = await reader.OpenReadAsync(key, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
            return null;
        }

        await using (source.ConfigureAwait(false))
        {
            var destination = Create(out var file);

            await using (destination.ConfigureAwait(false))
                await source.Content.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);

            return (file, source.Info.Tag!);
        }
    }

    /// <summary>
    /// Deletes the directory. What cannot be deleted is left to the next clearing of the working directory.
    /// </summary>
    public void Dispose()
    {
        try
        {
            _directory.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        _entry.Dispose();
    }
}
