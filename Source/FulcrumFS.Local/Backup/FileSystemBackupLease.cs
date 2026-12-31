using Microsoft.Win32.SafeHandles;

namespace FulcrumFS.Backup;

/// <summary>
/// The lease of a chain on a file-system target: its lock file, <c>fulcrumfs.lock</c>, held open exclusively by the writer.
/// </summary>
/// <remarks>
/// <para>
/// It is held as the lock file of a repository is (see <see cref="RepoLockFile"/>): the lease is the exclusive handle, and ends by itself with the process that
/// has it.</para>
/// <para>
/// <b>The file goes only with its chain,</b> which that of a repository never does. On Unix it is deleted while the handle is still open, so that nobody else
/// can take it in between, and is then marked through the handle. Somebody who had opened the file before that and gets the lock on it once the handle is
/// closed finds the mark, or no file under the name, and has not taken anything.</para>
/// </remarks>
internal sealed class FileSystemBackupLease : IDisposable
{
    // The first byte of the file, which says nothing unless it is this one.
    private const byte RemovedMark = 0xFF;

    private readonly IAbsoluteFilePath _file;
    private readonly SafeFileHandle _handle;
    private int _probeCount;

    private FileSystemBackupLease(IAbsoluteFilePath file, SafeFileHandle handle)
    {
        _file = file;
        _handle = handle;
    }

    /// <summary>
    /// Takes the lease, creating the lock file if it does not exist.
    /// </summary>
    /// <returns>The lease, or <see langword="null"/> if another writer holds it or is just removing the chain.</returns>
    /// <exception cref="IOException">The file could not be opened.</exception>
    public static FileSystemBackupLease? TryTake(IAbsoluteFilePath file)
    {
        SafeFileHandle handle;

        try
        {
            handle = file.OpenHandle(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (FileSystemBackupErrors.IsInUse(ex))
        {
            return null;
        }

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Span<byte> mark = stackalloc byte[1];

                if ((RandomAccess.Read(handle, mark, 0) is 1 && mark[0] is RemovedMark) || file.State is not EntryState.Exists)
                {
                    handle.Dispose();
                    return null;
                }
            }

            var lease = new FileSystemBackupLease(file, handle);

            // So that the file has the space for its byte from now on, and no later write to it needs any.
            lease.Probe();
            return lease;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Finds out whether the lease is still held, by overwriting the first byte of the file in place, which fails once the handle has died with its volume.
    /// </summary>
    /// <exception cref="IOException">The handle, and normally the volume with it, has gone.</exception>
    /// <exception cref="ObjectDisposedException">The handle has been closed.</exception>
    public void Probe()
    {
        try
        {
            Write((byte)(Interlocked.Increment(ref _probeCount) & 1));
        }
        catch (IOException ex) when (FileSystemBackupErrors.IsOutOfSpace(ex))
        {
            // Whoever says so is there. A file system that never overwrites in place, or that had no room for the byte yet, can say it.
        }
    }

    /// <summary>
    /// Makes every change of a directory on the volume that was made before the call durable on Windows, where a directory cannot be flushed itself: NTFS writes
    /// the changes to its log in order, and the flush of a file writes the log up to the last change of that file, which the probe before it has just made.
    /// </summary>
    /// <exception cref="IOException">The handle has gone, or the flush failed.</exception>
    /// <exception cref="ObjectDisposedException">The handle has been closed.</exception>
    public void FlushVolumeLog()
    {
        Probe();
        DurableIO.FlushFile(_handle, _file);
    }

    /// <summary>
    /// Gives the lease up and deletes the lock file, which is the end of the chain.
    /// </summary>
    /// <exception cref="IOException">The file could not be deleted. The lease is given up all the same.</exception>
    public void Remove()
    {
        using (_handle)
        {
            if (!OperatingSystem.IsWindows())
            {
                _file.Delete();
                Write(RemovedMark);
            }
        }

        // A file that is open exclusively cannot be deleted here. If somebody has taken it by now, it stays and is theirs.
        if (OperatingSystem.IsWindows())
            _file.TryDelete();
    }

    /// <summary>
    /// Gives the lease up by closing the handle. The file stays.
    /// </summary>
    public void Dispose() => _handle.Dispose();

    private void Write(byte value) => RandomAccess.Write(_handle, new ReadOnlySpan<byte>(in value), 0);
}
