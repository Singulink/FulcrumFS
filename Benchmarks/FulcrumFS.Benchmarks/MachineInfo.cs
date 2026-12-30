using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// Describes the machine and the volume for the report.
/// </summary>
internal static class MachineInfo
{
    /// <summary>
    /// Returns the properties of the machine and of the volume of a directory, as names and values.
    /// </summary>
    public static Dictionary<string, string> Describe(string directory)
    {
        var properties = new Dictionary<string, string>
        {
            ["Processor"] = $"{GetProcessorName()}, {Environment.ProcessorCount} logical processors",
            ["Memory"] = FormatGigabytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes),
            ["Operating system"] = $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})",
            [".NET"] = $"{RuntimeInformation.FrameworkDescription}, {(GCSettings.IsServerGC ? "server" : "workstation")} garbage collector",
        };

        if (GetVolume(directory) is { } volume)
        {
            properties["Volume"] =
                $"{volume.Name}, {volume.DriveFormat}, {volume.DriveType}, {FormatGigabytes(volume.TotalSize)}, " +
                $"{FormatGigabytes(volume.AvailableFreeSpace)} free";
        }

        return properties;
    }

    /// <summary>
    /// Returns the volume that a directory is on, or <see langword="null"/> if it cannot be told.
    /// </summary>
    public static DriveInfo? GetVolume(string directory)
    {
        try
        {
            // The mount point with the longest path that the directory is under. On Windows that is the drive.
            return DriveInfo.GetDrives()
                .Where(d => d.IsReady && IsUnder(directory, d.RootDirectory.FullName))
                .MaxBy(d => d.RootDirectory.FullName.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsUnder(string directory, string mountPoint)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!Path.EndsInDirectorySeparator(mountPoint))
            mountPoint += Path.DirectorySeparatorChar;

        return (directory + Path.DirectorySeparatorChar).StartsWith(mountPoint, comparison);
    }

    private static string GetProcessorName()
    {
        string? name = null;

        if (OperatingSystem.IsWindows())
            name = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string;
        else if (File.Exists("/proc/cpuinfo"))
            name = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1];

        return name?.Trim() ?? RuntimeInformation.ProcessArchitecture.ToString();
    }

    private static string FormatGigabytes(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):N0} GB");
}
