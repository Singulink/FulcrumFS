namespace FulcrumFS.Backup;

/// <summary>
/// The condition of a commit: none, that the object is not there, or that it is there with a tag. The default value is <see cref="None"/>.
/// </summary>
internal readonly record struct BackupCondition
{
    private BackupCondition(BackupConditionKind kind, string? tag)
    {
        Kind = kind;
        Tag = tag;
    }

    /// <summary>
    /// Gets the condition that always holds.
    /// </summary>
    public static BackupCondition None => default;

    /// <summary>
    /// Gets the condition that there is no such object.
    /// </summary>
    public static BackupCondition MustNotExist => new(BackupConditionKind.MustNotExist, null);

    /// <summary>
    /// Gets the kind of the condition.
    /// </summary>
    public BackupConditionKind Kind { get; }

    /// <summary>
    /// Gets the tag that the object must have, for the kind <see cref="BackupConditionKind.MustMatch"/>; <see langword="null"/> otherwise.
    /// </summary>
    public string? Tag { get; }

    /// <summary>
    /// Returns the condition that the object is there and has the tag, which a commit, a reading or <see cref="BackupChainReader.TryGetInfoAsync"/> gave.
    /// </summary>
    public static BackupCondition MustMatch(string tag) => new(BackupConditionKind.MustMatch, tag);
}

/// <summary>
/// The kind of a <see cref="BackupCondition"/>.
/// </summary>
internal enum BackupConditionKind : byte
{
    /// <summary>
    /// The object is put whatever is there.
    /// </summary>
    None,

    /// <summary>
    /// There must be no such object.
    /// </summary>
    MustNotExist,

    /// <summary>
    /// The object must be there and have the tag of the condition.
    /// </summary>
    MustMatch,
}
