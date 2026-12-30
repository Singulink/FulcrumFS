namespace FulcrumFS.Benchmarks;

/// <summary>
/// The directory that the program works in, on the volume to measure. The program uses only a directory that was empty or that it has marked as its own, and
/// deletes nothing but the directories it made in it.
/// </summary>
internal sealed class BenchmarkRoot : IDisposable
{
    private const string MarkerName = ".fulcrumfs-benchmarks";
    private const string MarkerText = "This directory belongs to FulcrumFS.Benchmarks, which deletes the 'work' directory in it.";

    private const long FullFreeSpace = 10L * 1024 * 1024 * 1024;
    private const long QuickFreeSpace = 2L * 1024 * 1024 * 1024;

    // Held open by the process that the user started, so that no other run uses the directory. A process that it started itself holds none.
    private readonly FileStream? _marker;

    private BenchmarkRoot(string path, FileStream? marker)
    {
        FullPath = path;
        _marker = marker;
    }

    public string FullPath { get; }

    public string ResultsDirectory => Path.Combine(FullPath, "results");

    private string WorkDirectory => Path.Combine(FullPath, "work");

    /// <summary>
    /// Takes a directory for a run and empties its work directory, in which an interrupted run can have left something.
    /// </summary>
    /// <exception cref="UsageException">The directory was not made by the program and is not empty, is in use by another run, or is on a volume without
    /// enough free space.</exception>
    public static BenchmarkRoot Take(string path, bool isQuick)
    {
        path = Path.GetFullPath(path);
        string markerPath = Path.Combine(path, MarkerName);

        if (File.Exists(path))
            throw new UsageException($"The root '{path}' is a file.");

        if (Directory.Exists(path) && !File.Exists(markerPath) && Directory.EnumerateFileSystemEntries(path).Any())
            throw new UsageException($"The root '{path}' is not empty and was not made by this program. Name an empty directory or one that does not exist.");

        Directory.CreateDirectory(path);
        FileStream marker;

        try
        {
            marker = new FileStream(markerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        }
        catch (IOException ex)
        {
            throw new UsageException($"The root '{path}' is in use by another run: {ex.Message}");
        }

        var root = new BenchmarkRoot(path, marker);

        try
        {
            if (marker.Length is 0)
            {
                using var writer = new StreamWriter(marker, leaveOpen: true);
                writer.WriteLine(MarkerText);
            }

            root.DeleteWorkDirectory();
            long requiredSpace = isQuick ? QuickFreeSpace : FullFreeSpace;

            if (MachineInfo.GetVolume(path) is { } volume && volume.AvailableFreeSpace < requiredSpace)
                throw new UsageException($"The volume of '{path}' has less than {requiredSpace >> 30} GB of free space.");

            Directory.CreateDirectory(root.WorkDirectory);
            File.WriteAllText(Path.Combine(root.WorkDirectory, MarkerName), MarkerText);
        }
        catch
        {
            root.Dispose();
            throw;
        }

        return root;
    }

    /// <summary>
    /// Opens the directory that the process which started this one has taken.
    /// </summary>
    public static BenchmarkRoot Join(string path)
    {
        path = Path.GetFullPath(path);

        if (!File.Exists(Path.Combine(path, "work", MarkerName)))
            throw new UsageException($"The root '{path}' has no work directory of a run.");

        return new BenchmarkRoot(path, marker: null);
    }

    public string GetWorkDirectory(string name) => Path.Combine(WorkDirectory, name);

    /// <summary>
    /// Deletes the work directory with everything in it.
    /// </summary>
    /// <exception cref="UsageException">The work directory was not made by the program.</exception>
    public void DeleteWorkDirectory()
    {
        if (!Directory.Exists(WorkDirectory))
            return;

        if (!File.Exists(Path.Combine(WorkDirectory, MarkerName)) && Directory.EnumerateFileSystemEntries(WorkDirectory).Any())
            throw new UsageException($"The directory '{WorkDirectory}' was not made by this program, so it is not deleted.");

        // The marker goes last, so that a deletion that is interrupted can be made again.
        foreach (string directory in Directory.GetDirectories(WorkDirectory))
            RepoDirectories.Delete(directory);

        Directory.Delete(WorkDirectory, recursive: true);
    }

    public void Dispose() => _marker?.Dispose();
}
