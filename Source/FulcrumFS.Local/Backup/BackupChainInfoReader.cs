namespace FulcrumFS.Backup;

/// <summary>
/// Reads the <c>chain.info</c> of a chain through a reader or a writer of it.
/// </summary>
internal static class BackupChainInfoReader
{
    /// <summary>
    /// Reads the file and makes sure that it is that of the chain it was read from.
    /// </summary>
    /// <returns>The content of the file and its tag, or <see langword="null"/> if there is none: a chain without the file was only half created, or is gone.
    /// </returns>
    /// <exception cref="InvalidDataException">The file is damaged, or is that of another chain.</exception>
    /// <exception cref="NotSupportedException">A newer version of the library wrote the file.</exception>
    /// <exception cref="BackupTargetException">The target could not give the file.</exception>
    public static async ValueTask<(BackupChainInfoFile File, string Tag)?> TryReadAsync(
        BackupChainReader reader, BackupChainAddress address, CancellationToken cancellationToken)
    {
        BackupObjectStream source;

        try
        {
            source = await reader.OpenReadAsync(BackupChainLayout.ChainInfoFileKey, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
            return null;
        }

        await using (source.ConfigureAwait(false))
        {
            // One byte more than such a file can have, which is refused for its length.
            byte[] content = new byte[Math.Min(source.Info.Length, BackupKeyReader.MaxFileLength + 1)];
            await source.Content.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);

            var result = BackupChainInfoFile.Parse(content);

            if (result.File is not { } file)
            {
                string message = $"The file '{BackupChainLayout.ChainInfoFileKey}' of the backup chain '{address}' cannot be read: {result.Problem}";
                throw result.Status is BackupFileReadStatus.NotSupported ? new NotSupportedException(message) : new InvalidDataException(message);
            }

            if (file.RepositoryId != address.RepositoryId || file.ChainId != address.ChainId)
            {
                throw new InvalidDataException(
                    $"The file '{BackupChainLayout.ChainInfoFileKey}' of the backup chain '{address}' is that of another chain, " +
                    $"'{new BackupChainAddress(file.RepositoryId, file.ChainId)}'.");
            }

            return (file, source.Info.Tag!);
        }
    }
}
