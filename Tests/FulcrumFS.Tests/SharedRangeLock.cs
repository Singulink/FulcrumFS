using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS;

// A shared lock on a range of a file on Windows, which FileStream.Lock cannot take: that one is exclusive and keeps every other handle from reading
// the range as well. Under a shared lock every handle goes on reading the range and none can write it, whichever handle took the lock. The lock is
// given up when the handle that took it is closed.
[SupportedOSPlatform("windows")]
internal static class SharedRangeLock
{
    // LOCKFILE_FAIL_IMMEDIATELY, without LOCKFILE_EXCLUSIVE_LOCK.
    private const uint FailImmediately = 0x1;

    // Locks the first kilobyte of the file, which is more than a session file holds.
    public static void Lock(SafeFileHandle handle)
    {
        var overlapped = default(NativeOverlapped);

        if (!LockFileEx(handle, FailImmediately, 0, 1024, 0, ref overlapped))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(
        SafeFileHandle file, uint flags, uint reserved, uint numberOfBytesLow, uint numberOfBytesHigh, ref NativeOverlapped overlapped);
}
