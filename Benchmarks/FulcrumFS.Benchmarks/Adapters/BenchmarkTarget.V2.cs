#if FULCRUMFS_BASELINE

using Singulink.IO;

namespace FulcrumFS.Benchmarks.Adapters;

/// <summary>
/// The version of FulcrumFS that this build measures: the released 2.3.x, from its NuGet packages.
/// </summary>
internal static class BenchmarkTarget
{
    public const string Name = "v2";

    public static bool CanReplaceVariants => false;

    /// <summary>
    /// Creates an instance for a repository directory, with the default options of the version.
    /// </summary>
    /// <param name="directory">The directory of the repository.</param>
    /// <param name="isSetUp">Whether the instance only prepares a repository and is not measured. It makes no difference in this version, which never cleans
    /// by itself.</param>
    public static IBenchmarkRepo Create(string directory, bool isSetUp) => new RepoV2(new FileRepo(CreateOptions(directory)));

    /// <summary>
    /// Describes the options of the instances that are measured.
    /// </summary>
    public static string DescribeOptions(string directory)
    {
        var options = CreateOptions(directory);

        return
            $"MinimumFormatVersion = {options.MinimumFormatVersion} (required, no default); defaults: DeleteMode = {options.DeleteMode}, " +
            $"FileIdMode = {options.FileIdMode}, HealthCheckInterval = {options.HealthCheckInterval}, MarkerFileLogging = {options.MarkerFileLogging}, " +
            $"MaxAccessWaitOrRetryTime = {options.MaxAccessWaitOrRetryTime}";
    }

    private static FileRepoOptions CreateOptions(string directory) => new(DirectoryPath.ParseAbsolute(directory), RepoFormatVersion.Version2);
}

#endif
