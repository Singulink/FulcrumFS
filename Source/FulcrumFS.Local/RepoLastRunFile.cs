using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS;

/// <summary>
/// The file <c>fulcrumfs.lastrun</c> in the base directory of a repository, which records the time of the last completed housekeeping run: one UTC
/// time in a fixed-length form (the plan's 7.7).
/// </summary>
/// <remarks>
/// <para>
/// The owner writes it at the end of every run that made its steps in the repository, with or without a policy: the outcomes
/// <see cref="FileRepoRunOutcome.Completed"/>, <see cref="FileRepoRunOutcome.NotSealed"/> and <see cref="FileRepoRunOutcome.BackupNotConfigured"/>. An
/// upgrade of a repository of an earlier format version writes the time of the upgrade where none is recorded (see <see cref="RepoUpgrade"/>). A
/// session start reads it. The time keeps a process that opens and closes a repository again and again from making a run at each open; it decides
/// nothing but when a run is due and whether the housekeeping is reported as overdue.</para>
/// <para>
/// It is written in place and not flushed, and a write that fails is not reported: losing the time, or reading one that a crash cut short, costs
/// one early run and, in a repository that was created more than a week ago, one report of overdue housekeeping, since the creation time then
/// stands in for it there (decision 169). A time that cannot be read, that is not exactly what an instance writes, or that is later than now,
/// counts as no time recorded: a clock that was once wrong cannot hold the first run back by more than one interval.</para>
/// <para>
/// The time is written as the round-trip form of a UTC time, <c>2026-11-12T10:20:30.1234567Z</c>, as the info file writes its creation time,
/// and a line feed. Reading and writing allocate nothing but the handle.</para>
/// </remarks>
internal static class RepoLastRunFile
{
    /// <summary>
    /// The name of the file in the base directory of a repository.
    /// </summary>
    public const string FileName = "fulcrumfs.lastrun";

    private const string TimeFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff'Z'";

    // The time and a line feed.
    private const int TimeLength = 28;
    private const int ContentLength = TimeLength + 1;

    /// <summary>
    /// Reads the time of the last completed run that the file at a path records.
    /// </summary>
    /// <param name="file">The path of the file.</param>
    /// <param name="utcNow">The time now, by the system clock. A recorded time later than this counts as none.</param>
    /// <returns>The time, or <see langword="null"/> if there is no file, it cannot be read, it holds anything but a time as an instance writes it,
    /// or the time is later than now. Never throws for the file.</returns>
    public static DateTimeOffset? Read(IAbsoluteFilePath file, DateTimeOffset utcNow)
    {
        SafeFileHandle handle;

        try
        {
            handle = file.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            return TryRead(handle, out var time) && time <= utcNow ? time : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            handle.Dispose();
        }
    }

    /// <summary>
    /// Writes a time in place of the one in the file, creating the file if it is not there, without a flush.
    /// </summary>
    /// <param name="file">The path of the file.</param>
    /// <param name="time">The time of the run.</param>
    /// <returns><see langword="true"/> if the time was written; <see langword="false"/> if the file could not be opened or written, which costs one
    /// early run at the next open and is not reported. Never throws for the file.</returns>
    /// <remarks>
    /// The caller acts by path here and covers it with an ownership check (see <see cref="RepoHousekeeping"/>).
    /// </remarks>
    public static bool Write(IAbsoluteFilePath file, DateTimeOffset time)
    {
        Span<byte> content = stackalloc byte[ContentLength];
        Span<char> chars = stackalloc char[TimeLength];

        if (!time.UtcDateTime.TryFormat(chars, out int written, TimeFormat, CultureInfo.InvariantCulture) || written is not TimeLength)
            return false;

        Encoding.ASCII.GetBytes(chars, content);
        content[TimeLength] = (byte)'\n';

        if (TryWrite(file, content))
            return true;

        // A file that a restore or a copy left read-only can be read and not written: every run would then leave the old time, and a week
        // later every open would report housekeeping as overdue while runs complete. The attribute is taken off and the write made once more.
        return TryMakeWritable(file) && TryWrite(file, content);
    }

    private static bool TryWrite(IAbsoluteFilePath file, ReadOnlySpan<byte> content)
    {
        try
        {
            using var handle = file.OpenHandle(FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete);

            RandomAccess.Write(handle, content, 0);

            if (RandomAccess.GetLength(handle) is not ContentLength)
                RandomAccess.SetLength(handle, ContentLength);

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryMakeWritable(IAbsoluteFilePath file)
    {
        try
        {
            var attributes = File.GetAttributes(file.PathExport);

            if ((attributes & (FileAttributes.ReadOnly | FileAttributes.Directory)) is not FileAttributes.ReadOnly)
                return false;

            File.SetAttributes(file.PathExport, attributes & ~FileAttributes.ReadOnly);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryRead(SafeFileHandle handle, out DateTimeOffset time)
    {
        time = default;

        // One byte more than a time takes, so that longer content is seen as such.
        Span<byte> content = stackalloc byte[ContentLength + 1];
        int length = 0;

        while (length < content.Length)
        {
            int read = RandomAccess.Read(handle, content[length..], length);

            if (read is 0)
                break;

            length += read;
        }

        if (length is not ContentLength || content[TimeLength] is not (byte)'\n' || !Ascii.IsValid(content[..TimeLength]))
            return false;

        Span<char> chars = stackalloc char[TimeLength];
        Encoding.ASCII.GetChars(content[..TimeLength], chars);

        if (!DateTime.TryParseExact(chars, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
            return false;

        time = new DateTimeOffset(utc, TimeSpan.Zero);
        return true;
    }
}
