#if !FULCRUMFS_BASELINE

using Singulink.IO;

namespace FulcrumFS.Benchmarks.Adapters;

/// <summary>
/// The version of FulcrumFS that this build measures: version 3, from the projects of this branch.
/// </summary>
internal static class BenchmarkTarget
{
    public const string Name = "v3";

    public static bool CanReplaceVariants => true;

    /// <summary>
    /// Creates an instance for a repository directory, with the default options of the version.
    /// </summary>
    /// <param name="directory">The directory of the repository.</param>
    /// <param name="isSetUp">Whether the instance only prepares a repository and is not measured. It then makes no housekeeping runs by itself, so that
    /// what it leaves does not depend on how long the preparation took.</param>
    public static IBenchmarkRepo Create(string directory, bool isSetUp) => new RepoV3(new FileRepo(CreateOptions(directory, isSetUp)));

    /// <summary>
    /// Describes the options of the instances that are measured.
    /// </summary>
    public static string DescribeOptions(string directory)
    {
        var options = CreateOptions(directory, isSetUp: false);

        return
            $"MinimumFormatVersion = {options.MinimumFormatVersion}, DeletedFileRemoval = {options.DeletedFileRemoval} (both required, no default); " +
            $"defaults: Housekeeping = {options.Housekeeping}, FileIdMode = {options.FileIdMode}, HealthCheckInterval = {options.HealthCheckInterval}, " +
            $"MinimumFreeSpace = {options.MinimumFreeSpace}, MaxDatabaseCommitTime = {options.MaxDatabaseCommitTime}, " +
            $"MaxTransactionIdleTime = {options.MaxTransactionIdleTime}, MaxAccessWaitOrRetryTime = {options.MaxAccessWaitOrRetryTime}";
    }

    // Manual is the removal that keeps deleted files until the application asks for them to be removed, as version 2 does by default.
    private static FileRepoOptions CreateOptions(string directory, bool isSetUp)
    {
        var options = new FileRepoOptions(DirectoryPath.ParseAbsolute(directory), RepoFormatVersion.Version3, DeletedFileRemoval.Manual);

        if (isSetUp)
            options.Housekeeping = HousekeepingSchedule.Manual;

        return options;
    }
}

#endif
