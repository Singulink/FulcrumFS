namespace FulcrumFS;

/// <summary>
/// Specifies what went wrong at a backup target (see <see cref="BackupTargetException"/>).
/// </summary>
public enum BackupTargetErrorKind
{
    /// <summary>
    /// What was asked for is not on the target: the chain, or an object in it.
    /// </summary>
    NotFound,

    /// <summary>
    /// The condition of a commit did not hold, because another writer or an earlier attempt has written the object. Nothing was written.
    /// </summary>
    Conflict,

    /// <summary>
    /// Another writer holds the chain.
    /// </summary>
    LeaseHeld,

    /// <summary>
    /// The writer no longer holds the chain. Nothing more can be done through it.
    /// </summary>
    LeaseLost,

    /// <summary>
    /// The target could not be reached, did not answer in time, or is overloaded or failing. Whether the call was carried out is not known.
    /// </summary>
    Unreachable,

    /// <summary>
    /// The disk or the quota of the target is full.
    /// </summary>
    OutOfSpace,

    /// <summary>
    /// The credentials for the target are wrong or lack a right.
    /// </summary>
    AccessDenied,

    /// <summary>
    /// A rule of the target forbids the call: something that can be written only once, a minimum retention or a lock on a bucket.
    /// </summary>
    Refused,

    /// <summary>
    /// The length or the checksum of the content is not what it was said to be.
    /// </summary>
    Mismatch,

    /// <summary>
    /// The target lacks something that backups require.
    /// </summary>
    Unsupported,
}
