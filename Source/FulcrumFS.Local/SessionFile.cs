using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS;

/// <summary>
/// What a read of the session ID by the path of the session file came to (see <see cref="SessionFile.ReadByPath"/>).
/// </summary>
internal enum SessionIdRead
{
    /// <summary>
    /// The file holds an ID exactly as an instance writes it.
    /// </summary>
    Id,

    /// <summary>
    /// The file is there and holds anything else, which counts as an unknown session.
    /// </summary>
    Unknown,

    /// <summary>
    /// There is no session file at the path, or no directory for it.
    /// </summary>
    Missing,

    /// <summary>
    /// The file could not be opened or read for another reason, such as something holding it without sharing reads, or access that is denied. Nothing is
    /// known about what it holds.
    /// </summary>
    Unavailable,
}

/// <summary>
/// The session file of a repository, <c>fulcrumfs.session</c>, which holds one random value: the ID of the session of the instance that owns the repository.
/// </summary>
/// <remarks>
/// <para>
/// An instance writes a new ID each time it takes the repository lock, and never reads the file at a take: every take starts a new session. The ID
/// tells an instance, at an ownership check, that another instance has owned the repository since its session began: the check reads the file by
/// its path and finds a value that the instance did not write. A value that is missing, cut short or otherwise not exactly what an instance writes
/// is an unknown session, and counts as another instance's.</para>
/// <para>
/// The ID has a fixed length and is written in place and flushed, never replaced, so nothing has to be renamed over a file that something else may have
/// open. The owner keeps the file open for writing, sharing reads, for as long as it holds the lock, and opens it again each time it takes the lock, so a
/// reader that opens the file in the meantime cannot make a write fail. A write that a crash cuts short leaves a value that no instance wrote, which is
/// read as another session's and is therefore safe.</para>
/// <para>
/// Reading and writing go through the file handle and allocate nothing.</para>
/// </remarks>
internal sealed class SessionFile : IDisposable
{
    /// <summary>
    /// The name of the session file in the base directory of a repository.
    /// </summary>
    public const string FileName = "fulcrumfs.session";

    // The ID as 32 lowercase hex digits, and a line feed.
    private const int IdLength = 32;
    private const int ContentLength = IdLength + 1;

    private readonly SafeFileHandle _handle;
    private readonly IAbsoluteFilePath _file;

    private SessionFile(SafeFileHandle handle, IAbsoluteFilePath file)
    {
        _handle = handle;
        _file = file;
    }

    /// <summary>
    /// Opens the session file of the repository with the specified base directory, creating it empty if it does not exist.
    /// </summary>
    /// <exception cref="IOException">The file could not be opened, for example because something else has it open without sharing writes. The caller
    /// retries for as long as it waits for access to the repository.</exception>
    public static SessionFile Open(IAbsoluteDirectoryPath baseDirectory)
    {
        var file = baseDirectory.CombineFile(FileName, PathOptions.None);
        var handle = file.OpenHandle(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

        return new SessionFile(handle, file);
    }

    /// <summary>
    /// Gets the path of the session file.
    /// </summary>
    public IAbsoluteFilePath File => _file;

    /// <summary>
    /// Reads the session ID of the repository that a path leads to at this moment, through a handle that is opened for the read and closed again.
    /// </summary>
    /// <param name="file">The path of the session file.</param>
    /// <param name="sessionId">The ID, if the result is <see cref="SessionIdRead.Id"/>.</param>
    /// <remarks>
    /// <para>
    /// The owner keeps a handle open on the session file, and a read through that handle goes on answering with the owner's own ID when the repository
    /// directory has been swapped under the instance: the handle stays on the file it was opened on. Only a read by the path sees the file that is at the
    /// path now, so this is the read that an ownership check makes.</para>
    /// <para>
    /// The file is opened for reading and shares everything, so the read fails neither the owner's handle nor anybody else's. Apart from the handle it
    /// allocates nothing.</para>
    /// <para>
    /// While the owner keeps its handle on the file (see <see cref="Open"/>), the owner's file can always be opened this way: on Windows nothing
    /// can then have the file open without sharing reads and writes, and on Unix nothing can hold an exclusive lock on it beside the owner's shared
    /// one. A file at the path that cannot be opened is therefore another file. The read can still fail on the owner's own file: on Windows a
    /// handle that shares everything can lock a range of the file, and no other handle reads those bytes until it lets go. So
    /// <see cref="SessionIdRead.Unavailable"/> does not say whose file is at the path, and a caller that goes by it has to allow for both.</para>
    /// </remarks>
    public static SessionIdRead ReadByPath(IAbsoluteFilePath file, out Guid sessionId)
    {
        sessionId = default;
        SafeFileHandle handle;

        try
        {
            handle = file.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return SessionIdRead.Missing;
        }
        catch (IOException)
        {
            // Something has the file open without sharing reads, or access is denied, which the path library reports as an I/O exception as well
            // (UnauthorizedIOAccessException). Nothing is known about what the file holds.
            return SessionIdRead.Unavailable;
        }

        try
        {
            return TryRead(handle, out sessionId) ? SessionIdRead.Id : SessionIdRead.Unknown;
        }
        catch (IOException)
        {
            return SessionIdRead.Unavailable;
        }
        finally
        {
            handle.Dispose();
        }
    }

    private static bool TryRead(SafeFileHandle handle, out Guid sessionId)
    {
        sessionId = default;

        // One byte more than an ID takes, so that longer content is seen as such.
        Span<byte> content = stackalloc byte[ContentLength + 1];
        int length = 0;

        while (length < content.Length)
        {
            int read = RandomAccess.Read(handle, content[length..], length);

            if (read is 0)
                break;

            length += read;
        }

        var idBytes = content[..IdLength];

        // The GUID parser accepts upper case, which no instance writes.
        if (length is not ContentLength || content[IdLength] is not (byte)'\n' || idBytes.ContainsAnyExcept("0123456789abcdef"u8))
            return false;

        Span<char> idChars = stackalloc char[IdLength];
        Encoding.ASCII.GetChars(idBytes, idChars);

        return Guid.TryParseExact(idChars, "N", out sessionId);
    }

    /// <summary>
    /// Writes a session ID in place of the one in the file and flushes it to disk.
    /// </summary>
    /// <param name="sessionId">The ID, which the caller has made for this write.</param>
    /// <exception cref="IOException">The ID could not be written or flushed. The file may then hold the old value, the new one, or neither, and the
    /// caller does not know which. An owner's take fails for it and is made again, with another ID: an instance never accepts an ID that it reads
    /// at a take, so a write of unknown outcome can only make another instance's ownership check fail.</exception>
    public void Write(Guid sessionId)
    {
        Span<byte> content = stackalloc byte[ContentLength];
        sessionId.TryFormat(content, out _, "N");
        content[IdLength] = (byte)'\n';

        RandomAccess.Write(_handle, content, 0);

        if (RandomAccess.GetLength(_handle) is not ContentLength)
            RandomAccess.SetLength(_handle, ContentLength);

        DurableIO.FlushFile(_handle, _file);
    }

    /// <summary>
    /// Closes the file.
    /// </summary>
    public void Dispose() => _handle.Dispose();
}
