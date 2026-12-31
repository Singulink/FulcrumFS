namespace FulcrumFS.Backup;

/// <summary>
/// The local files that the work on a chain needs while it goes on: the plans and the manifests that it writes before they are put, and those of the chain that
/// it reads. They are in a directory of their own in the working directory of the repository, which goes with the dispose.
/// </summary>
internal sealed class BackupWorkFiles : IDisposable
{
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

        try
        {
            _entry.Path.Create();
        }
        catch
        {
            _entry.Dispose();
            throw;
        }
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
        file = _entry.Path.CombineFile($"{++_count}.tmp", PathOptions.None);
        return file.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 0);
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
            _entry.Path.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        _entry.Dispose();
    }
}
