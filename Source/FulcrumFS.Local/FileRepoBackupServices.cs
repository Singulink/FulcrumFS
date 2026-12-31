namespace FulcrumFS;

/// <summary>
/// Holds the services that a repository instance uses for a repository that has a backup policy. It is created by
/// <see cref="FileRepoOptions.UseBackupServices"/>.
/// </summary>
public sealed class FileRepoBackupServices
{
    internal FileRepoBackupServices(IBackupTargetProvider targetProvider, IReferenceTimeSource? timeSource)
    {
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
