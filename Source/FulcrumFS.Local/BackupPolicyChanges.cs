namespace FulcrumFS;

/// <summary>
/// Specifies the changes of a backup policy that cannot be undone and that a caller of <see cref="FileRepo.SetBackupPolicyAsync"/> means to make.
/// </summary>
[Flags]
public enum BackupPolicyChanges
{
    /// <summary>
    /// No such change: a call that would make one throws.
    /// </summary>
    None = 0,

    /// <summary>
    /// A shorter retention. Every chain drops what is older than the new retention.
    /// </summary>
    ShortenRetention = 1,

    /// <summary>
    /// The removal of a target that the new policy no longer names, whose chain gets no more backups. A target that is named with other content (see
    /// <see cref="BackupPolicyTarget.Content"/>) is a removal as well, and an addition.
    /// </summary>
    RemoveTargets = 2,
}
