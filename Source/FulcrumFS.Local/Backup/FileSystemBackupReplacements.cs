using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS.Backup;

/// <summary>
/// What a reader has read from the file <c>temp/replacing</c> of a chain: which keys a writer has replaced, and whether it can still be replacing the last one
/// (see <see cref="FileSystemBackupReplacementsFile"/>). Two of them, from before and after a look at the chain, say what the look can have missed.
/// </summary>
/// <param name="WriterId">A random ID that each writer makes at its opening.</param>
/// <param name="Count">How many replacements that writer has announced.</param>
/// <param name="IsUnderWay">Whether the last one can still be under way.</param>
/// <param name="Keys">The keys of the last replacements, the newest last. The older ones can have been dropped.</param>
internal sealed record FileSystemBackupReplacements(Guid WriterId, long Count, bool IsUnderWay, string[] Keys)
{
    /// <summary>
    /// Gets what is read if there is no file: no writer that replaces anything has opened the chain yet.
    /// </summary>
    public static FileSystemBackupReplacements None { get; } = new(Guid.Empty, 0, false, []);

    /// <summary>
    /// Returns <see langword="true"/> if the file of a key can be away just now.
    /// </summary>
    public bool IsReplacing(string key) => IsUnderWay && Keys is [.., var last] && last == key;

    /// <summary>
    /// Returns <see langword="true"/> if nothing was announced between an earlier reading and this one.
    /// </summary>
    public bool IsAsOf(FileSystemBackupReplacements earlier) => WriterId == earlier.WriterId && Count == earlier.Count;

    /// <summary>
    /// Returns the keys whose files can have been away at some moment between an earlier reading and this one.
    /// </summary>
    /// <param name="earlier">The earlier reading.</param>
    /// <param name="isKnown">Whether that can be said. If not, another writer has opened the chain, or there were more than the file has room for.</param>
    public ReadOnlySpan<string> GetKeysSince(FileSystemBackupReplacements earlier, out bool isKnown)
    {
        // The one that was under way at the earlier reading is among them.
        long count = Count - earlier.Count + (earlier.IsUnderWay ? 1 : 0);
        isKnown = WriterId == earlier.WriterId && count >= 0 && count <= Keys.Length;

        return isKnown ? Keys.AsSpan(Keys.Length - (int)count) : [];
    }
}

/// <summary>
/// The file <c>temp/replacing</c>, in which the writer of a chain names each key before it replaces the file of the key (see
/// <see cref="FileSystemBackupChain"/> for what that is good for).
/// </summary>
/// <remarks>
/// <para>
/// <b>It is there for as long as the chain,</b> from the first opening of a writer on, and is only ever written in place. So a replacement needs no space for
/// it on a volume that is full. The next writer goes on with the same file under an ID of its own.</para>
/// <para>
/// <b>The form.</b> The file always has <see cref="FileLength"/> bytes. What counts of them is a header, with its numbers as little-endian, and the keys of the
/// last replacements after it, as UTF-8 with a line feed after each, the oldest first. The rest means nothing:</para>
/// <code>
/// 4 bytes     the CRC-32C of everything that counts after these bytes
/// 4 bytes     the length of the keys
/// 16 bytes    the ID of the writer
/// 8 bytes     how many replacements it has announced
/// 1 byte      1 while the last of them can be under way, and otherwise 0
/// </code>
/// <para>
/// A reader can come upon a write that is under way, which the checksum shows, and reads again.</para>
/// <para>
/// <b>After a power loss</b> the file can say whatever it has said since it was flushed last, also that a replacement is under way which had long ended. That does
/// no harm for as long as the file of the key is there, and the next writer says at its opening that nothing is under way. But if the key was deleted since,
/// whoever looks for it waits and fails, and if that key is <c>chain.info</c> no writer can open the chain to put it right. So before a writer deletes the file
/// of a key it makes durable that nothing is under way (see <see cref="Settle"/>). Otherwise the file is flushed at its creation only.</para>
/// </remarks>
internal sealed class FileSystemBackupReplacementsFile : IDisposable
{
    /// <summary>
    /// The length of the file. It has room for hundreds of keys, which is more than a writer replaces while a directory is listed.
    /// </summary>
    public const int FileLength = 64 * 1024;

    private const int KeysLengthOffset = 4;
    private const int WriterIdOffset = 8;
    private const int CountOffset = 24;
    private const int IsUnderWayOffset = 32;
    private const int HeaderLength = 33;

    // What is read at first, which is nearly always all that counts.
    private const int FirstReadLength = 4096;

    // How often a reader that has come upon a write reads again at once.
    private const int MaxReadsWithoutWait = 20;

    private readonly SafeFileHandle _handle;
    private readonly IAbsoluteFilePath _file;
    private readonly byte[] _content = new byte[FileLength];
    private int _length = HeaderLength;
    private long _count;

    // Whether the file can say that a replacement is under way, and whether it can after a power loss. At first the latter can be from an earlier writer.
    private bool _isUnderWay;
    private bool _isUnderWayOnDisk = true;

    private FileSystemBackupReplacementsFile(SafeFileHandle handle, IAbsoluteFilePath file)
    {
        _handle = handle;
        _file = file;
        Guid.NewGuid().TryWriteBytes(_content.AsSpan(WriterIdOffset));
    }

    /// <summary>
    /// Opens the file for the writer that has the lease of the chain, and says in it that nothing is being replaced. It is created if it is not there.
    /// </summary>
    /// <exception cref="IOException">The file could not be opened or written. One that is new needs space.</exception>
    public static FileSystemBackupReplacementsFile Open(IAbsoluteFilePath file, TimeSpan accessWait)
    {
        var handle = OpenHandle(file, FileMode.OpenOrCreate, FileAccess.Write, accessWait);

        try
        {
            var replacements = new FileSystemBackupReplacementsFile(handle, file);

            if (RandomAccess.GetLength(handle) == FileLength)
            {
                replacements.Write(false);
                return replacements;
            }

            // Written whole and flushed, so that all of it has its space from now on.
            RandomAccess.SetLength(handle, 0);
            replacements.Write(false, FileLength);
            DurableIO.FlushFile(handle, file);
            replacements._isUnderWayOnDisk = false;

            return replacements;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Names a key whose file is there and is about to be replaced. That counts as being under way until the next one is named or <see cref="End"/> is called.
    /// </summary>
    /// <exception cref="IOException">The file could not be written, and nothing may be replaced.</exception>
    public void Announce(string key)
    {
        int length = Encoding.UTF8.GetByteCount(key) + 1;

        if (_length + length > FileLength)
            DropOlderHalf();

        Encoding.UTF8.GetBytes(key, _content.AsSpan(_length));
        _length += length;
        _content[_length - 1] = (byte)'\n';
        _count++;

        // Also if the write fails, since it can have been made all the same.
        _isUnderWay = true;
        _isUnderWayOnDisk = true;
        Write(true);
    }

    /// <summary>
    /// Says that no replacement is under way any more, unless that was said already. The keys stay, for whoever has just missed one of them.
    /// </summary>
    /// <exception cref="IOException">The file could not be written. The next call tries it again.</exception>
    public void End()
    {
        if (!_isUnderWay)
            return;

        Write(false);
        _isUnderWay = false;
    }

    /// <summary>
    /// Makes durable that no replacement is under way, which a writer does before it deletes the file of a key (see the remarks of the type).
    /// </summary>
    /// <returns><see langword="true"/> if the file was flushed, or <see langword="false"/> if there was no need to.</returns>
    /// <exception cref="IOException">The file could not be written or flushed.</exception>
    public bool Settle()
    {
        End();

        if (!_isUnderWayOnDisk)
            return false;

        DurableIO.FlushFile(_handle, _file);
        _isUnderWayOnDisk = false;

        return true;
    }

    /// <summary>
    /// Closes the file as it is.
    /// </summary>
    public void Dispose() => _handle.Dispose();

    /// <summary>
    /// Reads what the file of a chain says, whether a writer is there or not.
    /// </summary>
    /// <exception cref="IOException">The file could not be read.</exception>
    public static FileSystemBackupReplacements Read(IAbsoluteFilePath file, TimeSpan accessWait)
    {
        if (!file.Exists)
            return FileSystemBackupReplacements.None;

        SafeFileHandle handle;

        try
        {
            handle = OpenHandle(file, FileMode.Open, FileAccess.Read, accessWait);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or FileDeletePendingException)
        {
            return FileSystemBackupReplacements.None;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(FileLength);

        try
        {
            using (handle)
            {
                var retry = new FileSystemBackupRetry(accessWait);

                for (int attempt = 1; ; attempt++)
                {
                    // One that is only being created: its writer has replaced nothing yet.
                    if (RandomAccess.GetLength(handle) != FileLength)
                        return FileSystemBackupReplacements.None;

                    if (TryRead(handle, buffer) is { } replacements)
                        return replacements;

                    if (attempt <= MaxReadsWithoutWait)
                        continue;

                    // It stays like that only if a crash cut the last write short, and then nobody is replacing anything.
                    if (!retry.CanRetry())
                        return FileSystemBackupReplacements.None;

                    FileSystemBackupRetry.Wait();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static SafeFileHandle OpenHandle(IAbsoluteFilePath file, FileMode mode, FileAccess access, TimeSpan accessWait)
    {
        var retry = new FileSystemBackupRetry(accessWait);

        while (true)
        {
            try
            {
                return file.OpenHandle(mode, access, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (FileDeletePendingException) when (mode is FileMode.Open)
            {
                throw;
            }
            catch (IOException ex) when (
                (FileSystemBackupErrors.IsInUse(ex) || (OperatingSystem.IsWindows() && ex is UnauthorizedIOAccessException)) && retry.CanRetry())
            {
                // Something else has it open, such as a virus scanner. Windows can also deny access to what is in a directory that is just being deleted.
            }

            FileSystemBackupRetry.Wait();
        }
    }

    private static FileSystemBackupReplacements? TryRead(SafeFileHandle handle, byte[] buffer)
    {
        int length = Fill(handle, buffer.AsSpan(0, FirstReadLength));

        if (length < HeaderLength || !TryGetContentLength(buffer, out int contentLength))
            return null;

        // Read again from the start, since what was read can be of an earlier write.
        if (contentLength > length)
        {
            length = Fill(handle, buffer.AsSpan(0, contentLength));

            if (!TryGetContentLength(buffer, out contentLength) || contentLength > length)
                return null;
        }

        var content = buffer.AsSpan(0, contentLength);

        if (BinaryPrimitives.ReadUInt32LittleEndian(content) != Crc32C.Compute(content[KeysLengthOffset..]))
            return null;

        return new FileSystemBackupReplacements(
            new Guid(content.Slice(WriterIdOffset, 16)),
            BinaryPrimitives.ReadInt64LittleEndian(content[CountOffset..]),
            content[IsUnderWayOffset] is not 0,
            Encoding.UTF8.GetString(content[HeaderLength..]).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private static int Fill(SafeFileHandle handle, Span<byte> buffer)
    {
        int length = 0;

        while (length < buffer.Length && RandomAccess.Read(handle, buffer[length..], length) is > 0 and int count)
            length += count;

        return length;
    }

    private static bool TryGetContentLength(ReadOnlySpan<byte> content, out int length)
    {
        length = BinaryPrimitives.ReadInt32LittleEndian(content[KeysLengthOffset..]);

        if (length is < 0 or > FileLength - HeaderLength)
            return false;

        length += HeaderLength;
        return true;
    }

    private void DropOlderHalf()
    {
        var keys = _content.AsSpan(HeaderLength, _length - HeaderLength);
        int dropped = (keys.Length / 2) + keys[(keys.Length / 2)..].IndexOf((byte)'\n') + 1;

        keys[dropped..].CopyTo(keys);
        _length -= dropped;
    }

    private void Write(bool isUnderWay, int length = 0)
    {
        _content[IsUnderWayOffset] = isUnderWay ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(_content.AsSpan(CountOffset), _count);
        BinaryPrimitives.WriteInt32LittleEndian(_content.AsSpan(KeysLengthOffset), _length - HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(_content, Crc32C.Compute(_content.AsSpan(KeysLengthOffset, _length - KeysLengthOffset)));

        RandomAccess.Write(_handle, _content.AsSpan(0, Math.Max(_length, length)), 0);
    }
}
