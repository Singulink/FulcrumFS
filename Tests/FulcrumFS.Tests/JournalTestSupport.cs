using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using FulcrumFS.Journal;

namespace FulcrumFS;

// What the tests of the journal, of the run and of the groups share and no harness owns: the bytes of a record, a file whose deletion is pending,
// and a directory that cannot be looked into.
internal static class JournalTestSupport
{
    // The bytes of a record, which is the content of a lost file or a waiting file, that has these lines.
    public static byte[] GetContent(params JournalLine[] lines)
    {
        byte[] content = new byte[JournalRecordFormat.GetLength(lines, includeHeader: true)];
        JournalRecordFormat.Write(content, lines, includeHeader: true);

        return content;
    }

    // Deletes a file in such a way that its deletion is pending, which is a state that only Windows has: the name stays, is listed, looks as if it
    // existed and cannot be opened, until the returned object is disposed. That is what a file is that was deleted while a scanner had it open.
    //
    // Deleting the file while a handle is open on it would not do: where the file system allows it, Windows then takes the name away at once and
    // keeps only the data for the handles that are open. A handle that deletes the file when it is closed still deletes it the old way. A test
    // that needs this is inconclusive on any other platform.
    public static IDisposable DeleteAndKeepPending(IAbsoluteFilePath file)
    {
        if (!OperatingSystem.IsWindows())
            throw new AssertInconclusiveException("A file whose deletion is pending is a state that only Windows has.");

        const FileShare Share = FileShare.ReadWrite | FileShare.Delete;

        var keep = file.OpenHandle(FileMode.Open, FileAccess.Read, Share);
        file.OpenHandle(FileMode.Open, FileAccess.Read, Share, FileOptions.DeleteOnClose).Dispose();

        return keep;
    }

    // Keeps what is in a directory from being looked at, moved or changed, until the returned object is disposed: the access to it is denied, which
    // is a failure that says nothing about what is in the directory. A look that answers "no" to everything it cannot see takes a group in such a
    // directory for one that is not there.
    //
    // A process that the denial does not hold for cannot be put in this state, as root on Unix. A test that needs the state is inconclusive there.
    public static IDisposable DenyAccess(IAbsoluteDirectoryPath directory)
    {
        string path = directory.PathExport;
        string[] subdirectories = Directory.GetDirectories(path);

        IDisposable restorer = OperatingSystem.IsWindows() ? DenyAccessOnWindows(path) : DenyAccessOnUnix(path);
        string? reachable;

        try
        {
            reachable = CanBeLookedInto(path) ? "the directory" : subdirectories.Any(CanBeLookedInto) ? "a directory in it" : null;
        }
        catch
        {
            restorer.Dispose();
            throw;
        }

        if (reachable is null)
            return restorer;

        restorer.Dispose();
        throw new AssertInconclusiveException($"This process can still look into {reachable} after the access to it is denied.");
    }

    private static bool CanBeLookedInto(string path)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            entries.MoveNext();

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static UnixModeRestorer DenyAccessOnUnix(string path)
    {
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);

        return new UnixModeRestorer(path, mode);
    }

    // The rights are denied by name, and not all of them: the rights to read and to change the permissions stay, so that they can be given back.
    //
    // They are denied on the directory and on everything in it, each by a rule of its own. A rule that what is in the directory would only inherit
    // does not reach what is already there everywhere: on a hosted CI runner the directory was denied and the directories in it were not.
    [SupportedOSPlatform("windows")]
    private static WindowsAccessRestorer DenyAccessOnWindows(string path)
    {
        const FileSystemRights Denied =
            FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes | FileSystemRights.Traverse |
            FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles;

        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, Denied, AccessControlType.Deny);
        var directory = new DirectoryInfo(path);

        // What is deepest comes first and the directory last: once a directory is denied, what is in it cannot be listed.
        List<FileSystemInfo> entries =
            [.. directory.EnumerateFileSystemInfos("*", SearchOption.AllDirectories).OrderByDescending(e => e.FullName.Length), directory];

        var restorer = new WindowsAccessRestorer(entries, rule);

        try
        {
            foreach (var entry in entries)
                WindowsAccessRestorer.Change(entry, rule, deny: true);
        }
        catch
        {
            restorer.Dispose();
            throw;
        }

        return restorer;
    }

    private sealed class UnixModeRestorer(string path, UnixFileMode mode) : IDisposable
    {
        public void Dispose()
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, mode);
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsAccessRestorer(List<FileSystemInfo> entries, FileSystemAccessRule rule) : IDisposable
    {
        public static void Change(FileSystemInfo entry, FileSystemAccessRule rule, bool deny)
        {
            if (entry is DirectoryInfo directory)
            {
                var security = directory.GetAccessControl();
                _ = deny ? security.ModifyAccessRule(AccessControlModification.Add, rule, out _) : security.RemoveAccessRule(rule);
                directory.SetAccessControl(security);
            }
            else if (entry is FileInfo file)
            {
                var security = file.GetAccessControl();
                _ = deny ? security.ModifyAccessRule(AccessControlModification.Add, rule, out _) : security.RemoveAccessRule(rule);
                file.SetAccessControl(security);
            }
        }

        // The directory first, and what is in it from the top down: the other way around from the denial.
        public void Dispose()
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                try
                {
                    Change(entries[i], rule, deny: false);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Removed or moved by the test since.
                }
            }
        }
    }
}

#pragma warning disable RCS1194 // Implement exception constructors
// Thrown from a step hook to stop the work where a crash would.
internal sealed class SimulatedCrashException : Exception
{
    public SimulatedCrashException() : base("Simulated crash injected by test.") { }
}

// A clock on which every reading of the monotonic time takes a fixed time, for the steps that work until a point in time: the clock of the harness does
// not move by itself, so such a step would never reach that point. The time is the harness's own, which moves with each reading.
internal sealed class SteppingTimeProvider(ManualTimeProvider time, TimeSpan step) : TimeProvider
{
    public override long TimestampFrequency => time.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => time.GetUtcNow();

    public override long GetTimestamp()
    {
        time.Advance(step);
        return time.GetTimestamp();
    }
}
