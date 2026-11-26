using Microsoft.Win32.SafeHandles;

namespace FulcrumFS;

/// <summary>
/// The lock file of a repository, <c>fulcrumfs.lock</c>, held open exclusively by the instance that owns the repository.
/// </summary>
/// <remarks>
/// <para>
/// The lock is the exclusive handle: nothing else can open the file while it is held, in this process or another, so another instance can take the lock
/// only once this handle is closed or has died with its volume. On Unix the exclusive open is an advisory lock that the runtime takes on the file, which
/// every instance of this library honours.</para>
/// <para>
/// <b>The file is never deleted,</b> unlike in format version 2, where the handle was opened to delete the file when it closed. On Unix that deletion is
/// an unlink by path, and an instance that drops a handle that has died could unlink the lock file that the next owner has just opened, after which a
/// third instance would create a new file and hold "the lock" alongside it. A lock file that nobody holds means nothing and costs nothing.</para>
/// <para>
/// The file's content means nothing either. Its first byte is overwritten in place to find out whether the handle, and the volume with it, still works
/// (see <see cref="Probe"/>).</para>
/// <para>
/// The type is thread-safe. A probe and the closing of the handle need no lock between them: the runtime keeps the operating system's handle open while
/// a call on it is under way, so closing it never waits for a probe that the volume does not answer, and a probe that comes after the closing throws.
/// </para>
/// </remarks>
internal sealed class RepoLockFile : IDisposable
{
    private readonly SafeFileHandle _handle;
    private int _probeCount;

    private RepoLockFile(SafeFileHandle handle) => _handle = handle;

    /// <summary>
    /// Gets a value indicating whether the handle has been closed.
    /// </summary>
    public bool IsClosed => _handle.IsClosed;

    /// <summary>
    /// Takes the lock: opens the lock file exclusively, creating it if it does not exist.
    /// </summary>
    /// <exception cref="IOException">The file could not be opened: another instance holds the lock, or the base directory cannot be reached.</exception>
    public static RepoLockFile Open(IAbsoluteFilePath file)
    {
        return new RepoLockFile(file.OpenHandle(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
    }

    /// <summary>
    /// Finds out whether the handle still works, by overwriting the first byte of the file in place. Allocates nothing.
    /// </summary>
    /// <remarks>
    /// An in-place data write goes down the write path, which fails at once on a volume that is dismounted or disconnected. It changes nothing of
    /// the file but one byte of its content and, when the file system gets to it, its write time, so unlike a change of length it never forces the
    /// file system's journal or the device's cache to be flushed.
    /// </remarks>
    /// <exception cref="IOException">The write failed: the handle, and normally the volume with it, has gone.</exception>
    /// <exception cref="ObjectDisposedException">The handle has been closed.</exception>
    public void Probe()
    {
        byte value = (byte)(Interlocked.Increment(ref _probeCount) & 1);
        RandomAccess.Write(_handle, new ReadOnlySpan<byte>(in value), 0);
    }

    /// <summary>
    /// Gives the lock up by closing the handle. The file stays.
    /// </summary>
    public void Dispose() => _handle.Dispose();
}
