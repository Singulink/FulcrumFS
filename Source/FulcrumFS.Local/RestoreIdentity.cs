namespace FulcrumFS;

/// <summary>
/// Specifies what a restored repository is (see <see cref="FileRepoBackup.RestoreAsync"/>). A restore has no default for it: which of the two is right depends
/// on what is done with the result.
/// </summary>
public enum RestoreIdentity
{
    /// <summary>
    /// The restored repository takes the place of the one that the chain belongs to, and keeps its ID. The two must not both be used afterwards.
    /// </summary>
    Replace,

    /// <summary>
    /// The restored repository is another one, such as for an inspection or a restore drill, and gets a new ID. Nothing that is done with it later can reach
    /// the backups of the one that the chain belongs to.
    /// </summary>
    Copy,
}
