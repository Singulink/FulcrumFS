namespace FulcrumFS;

/// <summary>
/// Represents a place that holds the backup chains of repositories, such as a directory on another volume or a storage service. One target can hold the
/// chains of many repositories.
/// </summary>
/// <remarks>
/// <para>
/// The targets are those that the FulcrumFS packages come with. What a repository asks of a target is internal to them, so a target cannot be implemented
/// outside FulcrumFS.</para>
/// <para>
/// A backup policy names its targets by ID, and the instance of the repository is given a provider that answers with the target for an ID.</para>
/// </remarks>
public abstract class BackupTarget
{
    // SEAM (the plan's 10.1 and decisions 187 and 207; phase 3 and the targets): the contract of a target goes here, as internal members, with the packages
    // of FulcrumFS that implement and call it as friends of this one.

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupTarget"/> class.
    /// </summary>
    private protected BackupTarget()
    {
    }
}
