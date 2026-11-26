using System.Diagnostics;

namespace FulcrumFS;

// Makes a path lead to one directory and then to another while files under it are open, which is what a repository directory swapped under a live
// instance is. The path is a link: a junction on Windows, where a directory cannot be renamed while a file in it is open, and a symbolic link elsewhere.
// Handles that were opened through the path stay on the files of the directory it led to then.
internal static class DirectorySwap
{
    public static void Link(IAbsoluteDirectoryPath path, IAbsoluteDirectoryPath target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(LinkPath(path), target.PathExport);
            return;
        }

        // A junction needs no privilege, which a symbolic link does on Windows.
        var start = new ProcessStartInfo("cmd.exe")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(LinkPath(path));
        start.ArgumentList.Add(target.PathExport);

        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();

        process.ExitCode.ShouldBe(0, output);
    }

    public static void Relink(IAbsoluteDirectoryPath path, IAbsoluteDirectoryPath target)
    {
        // Removes the link and nothing of what it leads to.
        Directory.Delete(LinkPath(path));
        Link(path, target);
    }

    // The path of a directory ends with a separator, which names what the link leads to and not the link.
    private static string LinkPath(IAbsoluteDirectoryPath path) => Path.TrimEndingDirectorySeparator(path.PathExport);
}
