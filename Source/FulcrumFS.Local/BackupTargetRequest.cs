namespace FulcrumFS;

/// <summary>
/// Describes the backup target that a repository asks an <see cref="IBackupTargetProvider"/> for.
/// </summary>
public readonly struct BackupTargetRequest
{
    internal BackupTargetRequest(string targetId, Guid repositoryId)
    {
        TargetId = targetId;
        RepositoryId = repositoryId;
    }

    /// <summary>
    /// Gets the ID of the target as the backup policy names it, which is always in lower case (see <see cref="BackupPolicyTarget.Id"/>).
    /// </summary>
    public string TargetId { get; }

    /// <summary>
    /// Gets the ID of the repository that asks (see <see cref="FileRepo.RepositoryId"/>), for a provider that serves several repositories.
    /// </summary>
    public Guid RepositoryId { get; }
}
