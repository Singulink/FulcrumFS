namespace FulcrumFS.Backup;

/// <summary>
/// Reads and replaces the small <c>key=value</c> files of the backup in the repository, such as <c>backup/policy</c>. What they hold is the business of their
/// own types (see <see cref="BackupPolicyFile"/>).
/// </summary>
internal static class BackupKeyFile
{
    /// <summary>
    /// Reads the whole content of a file, in one call, and closes it at once: on Windows a rewrite cannot replace the file while a handle is open on it.
    /// </summary>
    /// <returns>The content, or its beginning if the file is larger than <see cref="BackupKeyReader.MaxFileLength"/>: one byte more than that, which
    /// <see cref="BackupKeyReader"/> refuses for its length.</returns>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="DirectoryNotFoundException">Its directory does not exist.</exception>
    /// <exception cref="IOException">The file could not be read.</exception>
    public static byte[] Read(IAbsoluteFilePath file)
    {
        using var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);

        byte[] content = new byte[Math.Min(stream.Length, BackupKeyReader.MaxFileLength + 1)];
        stream.ReadExactly(content);

        return content;
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Writes a file durably and in one step, as <see cref="InfoFile.Write"/> writes the info file: a crash
    /// leaves the old file, or none, or the new one, and never a part of one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The content goes to the temporary file beside it (see <see cref="BackupDirectory.GetTemporaryFile"/>), which is created or truncated, and is flushed.
    /// The temporary file is then renamed over the file, and the directory is flushed.</para>
    /// <para>
    /// On Windows the rename fails while any other handle is open on the file. The file is then unchanged, and the caller tries again for as long as it waits
    /// for access to the repository.</para>
    /// </remarks>
    /// <exception cref="IOException">The file could not be written, flushed or renamed. It is then the old one or the new one; the temporary file is deleted if
    /// it can be.</exception>
    public static void Write(IAbsoluteFilePath file, ReadOnlySpan<byte> content)
    {
        var tempFile = BackupDirectory.GetTemporaryFile(file);

        try
        {
            using (var stream = tempFile.OpenStream(FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0))
            {
                stream.Write(content);

                // Flushed before the rename, so that a power loss cannot leave the file renamed but empty.
                DurableIO.FlushFile(stream);
            }

            tempFile.MoveTo(file, overwrite: true);
            DurableIO.FlushDirectory(file.ParentDirectory);
        }
        catch
        {
            tempFile.TryDelete(out _);
            throw;
        }
    }
}
