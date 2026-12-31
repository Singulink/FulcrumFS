using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS.Utilities;

/// <summary>
/// Which file it is on Linux and macOS, whatever its name: its device and its inode. .NET gives neither.
/// </summary>
/// <remarks>
/// On Linux <c>statx</c> says it, whose result has one layout on every processor. The C library has it from glibc 2.28 and musl 1.2.5 on. On macOS it is
/// <c>stat</c>, whose result begins in one way on both processors that .NET runs on.
/// </remarks>
internal readonly record struct UnixFileIdentity(ulong Device, ulong Inode)
{
    private const int CurrentDirectory = -100; // AT_FDCWD
    private const int EmptyPath = 0x1000; // AT_EMPTY_PATH
    private const uint InodeMask = 0x100; // STATX_INO

    // The errors have the same numbers on both.
    private const int NotFound = 2;
    private const int NoDirectory = 20;
    private const int NoSuchCall = 38;

    /// <summary>
    /// Returns the identity of the file that a handle is open on, or <see langword="null"/> if the system cannot say it.
    /// </summary>
    /// <exception cref="IOException">The handle could not be looked at.</exception>
    public static UnixFileIdentity? Get(SafeFileHandle handle)
    {
        Span<byte> result = stackalloc byte[256];

        try
        {
            if (OperatingSystem.IsLinux())
            {
                if (StatX(handle, [0], EmptyPath, InodeMask, ref result[0]) is 0)
                    return ReadStatX(result);
            }
            else if (OperatingSystem.IsMacOS())
            {
                if ((RuntimeInformation.ProcessArchitecture is Architecture.X64 ? FStatOfX64(handle, ref result[0]) : FStat(handle, ref result[0])) is 0)
                    return ReadStat(result);
            }
            else
            {
                return null;
            }
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }

        int error = Marshal.GetLastPInvokeError();
        return error is NoSuchCall && OperatingSystem.IsLinux() ? null : throw GetException("The open file", error);
    }

    /// <summary>
    /// Returns the identity of the file at a path, or <see langword="null"/> if there is none. Only for a system on which <see cref="Get"/> gives one.
    /// </summary>
    /// <param name="path">The path as UTF-8 with a zero at its end (see <see cref="GetPath"/>).</param>
    /// <exception cref="IOException">The file could not be looked at.</exception>
    public static UnixFileIdentity? TryGet(byte[] path)
    {
        Span<byte> result = stackalloc byte[256];

        if (OperatingSystem.IsLinux())
        {
            if (StatX(CurrentDirectory, path, 0, InodeMask, ref result[0]) is 0)
                return ReadStatX(result);
        }
        else if ((RuntimeInformation.ProcessArchitecture is Architecture.X64 ? StatOfX64(path, ref result[0]) : Stat(path, ref result[0])) is 0)
        {
            return ReadStat(result);
        }

        int error = Marshal.GetLastPInvokeError();
        return error is NotFound or NoDirectory ? null : throw GetException($"The file '{Encoding.UTF8.GetString(path.AsSpan(..^1))}'", error);
    }

    /// <summary>
    /// Returns a path in the form that <see cref="TryGet"/> takes, which a caller that asks often keeps.
    /// </summary>
    public static byte[] GetPath(IAbsoluteFilePath file) => Encoding.UTF8.GetBytes(file.PathExport + '\0');

    private static UnixFileIdentity ReadStatX(ReadOnlySpan<byte> result)
    {
        // stx_ino, stx_dev_major and stx_dev_minor.
        ulong device = ((ulong)MemoryMarshal.Read<uint>(result[136..]) << 32) | MemoryMarshal.Read<uint>(result[140..]);
        return new(device, MemoryMarshal.Read<ulong>(result[32..]));
    }

    // st_dev and st_ino.
    private static UnixFileIdentity ReadStat(ReadOnlySpan<byte> result) => new(MemoryMarshal.Read<uint>(result), MemoryMarshal.Read<ulong>(result[8..]));

    private static IOException GetException(string what, int error)
    {
        return new IOException($"{what} could not be looked at: error {error} ({Marshal.GetPInvokeErrorMessage(error)}).", error);
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(SafeFileHandle directory, byte[] path, int flags, uint mask, ref byte result);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(int directory, byte[] path, int flags, uint mask, ref byte result);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStat(SafeFileHandle file, ref byte result);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int Stat(byte[] path, ref byte result);

    // The names without the ending are those of an older form of the result there.
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FStatOfX64(SafeFileHandle file, ref byte result);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int StatOfX64(byte[] path, ref byte result);
}
