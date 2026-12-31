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
    /// <remarks>
    /// The files are read by whoever keeps them from being written meanwhile: a session start, which holds the repository lock and has waited for the passes of
    /// the session before, or the pass of the target. Whoever does not, as a change of the policy, can find a file missing or denied that a pass is replacing,
    /// because on Windows a rename that replaces a file is not one step for whoever looks at its name.
    /// </remarks>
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
    /// <para>
    /// A caller that has to confirm ownership between the two steps makes them itself (see <see cref="WriteTemporary"/> and <see cref="MoveIntoPlace"/>).</para>
    /// </remarks>
    /// <exception cref="IOException">The file could not be written, flushed or renamed. It is then the old one or the new one; the temporary file is deleted if
    /// it can be.</exception>
    public static void Write(IAbsoluteFilePath file, ReadOnlySpan<byte> content)
    {
        WriteTemporary(file, content);
        MoveIntoPlace(file);
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Makes the first step of <see cref="Write"/>: writes the content to the temporary file beside the file
    /// and flushes it. The file is as it was.
    /// </summary>
    /// <exception cref="IOException">The temporary file could not be written or flushed. It is deleted if it can be.</exception>
    public static void WriteTemporary(IAbsoluteFilePath file, ReadOnlySpan<byte> content)
    {
        var tempFile = BackupDirectory.GetTemporaryFile(file);

        try
        {
            using var stream = tempFile.OpenStream(FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0);
            stream.Write(content);

            // Flushed before the rename, so that a power loss cannot leave the file renamed but empty.
            DurableIO.FlushFile(stream);
        }
        catch
        {
            tempFile.TryDelete(out _);
            throw;
        }
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Makes the second step of <see cref="Write"/>: renames the temporary file that
    /// <see cref="WriteTemporary"/> has written over the file, and flushes the directory.
    /// </summary>
    /// <param name="file">The path of the file.</param>
    /// <param name="movedHook">The test hook that is called after the rename, before the directory is flushed; <see langword="null"/> in all production
    /// use.</param>
    /// <exception cref="IOException">The file could not be renamed, and is the old one; or the directory could not be flushed, and the file is the new one. The
    /// temporary file is deleted if it can be.</exception>
    public static void MoveIntoPlace(IAbsoluteFilePath file, Action? movedHook = null)
    {
        var tempFile = BackupDirectory.GetTemporaryFile(file);

        try
        {
            tempFile.MoveTo(file, overwrite: true);
            movedHook?.Invoke();
            DurableIO.FlushDirectory(file.ParentDirectory);
        }
        catch
        {
            tempFile.TryDelete(out _);
            throw;
        }
    }
}
