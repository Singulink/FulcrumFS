using FulcrumFS.Backup;

namespace FulcrumFS;

/// <summary>
/// Holds the services that a repository instance uses for a repository that has a backup policy. It is created by
/// <see cref="FileRepoOptions.UseBackupServices"/>.
/// </summary>
public sealed class FileRepoBackupServices
{
    internal FileRepoBackupServices(IBackupTargetProvider targetProvider, IReferenceTimeSource? timeSource)
    {
        // Everything that this package does with a target begins with these services or with a call of FileRepoBackup. A target only checks its own package, so one
        // of the right version could otherwise be used by an older or a newer engine. No test can show this check at work, since it takes two versions of the
        // packages: the comparison and its message are tested by themselves (BackupPackageVersionTests).
        BackupPackageVersion.ThrowIfDifferent(typeof(FileRepoBackupServices).Assembly);

        TargetProvider = targetProvider;
        TimeSource = timeSource;
    }

    /// <summary>
    /// Gets the provider of the targets that the backup policy names.
    /// </summary>
    public IBackupTargetProvider TargetProvider { get; }

    /// <summary>
    /// Gets the time source that the system clock is checked against, or <see langword="null"/> if the instance has none.
    /// </summary>
    public IReferenceTimeSource? TimeSource { get; }
}
