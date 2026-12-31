using Singulink.Enums;

namespace FulcrumFS;

/// <summary>
/// Represents one target of a backup policy, which holds one chain of backups of the repository.
/// </summary>
public sealed record BackupPolicyTarget
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupPolicyTarget"/> class.
    /// </summary>
    /// <param name="id">The ID of the target (see <see cref="Id"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty, has more than 64 characters or contains any character other than ASCII
    /// letters, digits, hyphens and underscores.</exception>
    public BackupPolicyTarget(string id)
    {
        Id = id;
    }

    /// <summary>
    /// Gets or initializes the ID of the target, by which the instance asks for it. It has 1 to 64 ASCII letters, digits, hyphens and underscores and is
    /// always in lower case: an ID in any other case is the same ID, and is lowered when it is set.
    /// </summary>
    /// <exception cref="ArgumentException">The value is empty, has more than 64 characters or contains any other character.</exception>
    public string Id
    {
        get;
        init => field = BackupTargetId.Normalize(value);
    }

    /// <summary>
    /// Gets or initializes what the chain of the target holds. Default is <see cref="BackupTargetContent.AllFiles"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined value.</exception>
    public BackupTargetContent Content
    {
        get;
        init {
            if (!value.IsDefined())
                throw new ArgumentOutOfRangeException(nameof(value), value, "The value is not a defined target content.");

            field = value;
        }
    }
}
