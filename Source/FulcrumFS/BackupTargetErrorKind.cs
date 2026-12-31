namespace FulcrumFS;

/// <summary>
/// Specifies what went wrong at a backup target (see <see cref="BackupTargetException"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>What a kind says about whether the call was carried out.</b> A failure that came before the call had any effect keeps its own kind, and the object that
/// the call was about is as it was. After a failure at which the effect may have been there already the kind is <see cref="Unreachable"/>, whatever the failure
/// was. <see cref="LeaseLost"/> leaves it open as well. After these two the call can even still take effect: only the same call made again, or what the next one to
/// work on the chain finds, settles it. After every other kind nothing was changed.</para>
/// <para>
/// <b>A call about several objects</b> that fails as a whole, such as a flush, a deletion of many keys or the removal of a chain, can have been carried out for
/// some of them, whatever the kind is. Making it again is right in any case.</para>
/// </remarks>
public enum BackupTargetErrorKind
{
    /// <summary>
    /// The target is there, and what was asked for is not on it: the chain, or an object in it. A target that is itself missing, such as a directory that is
    /// gone or a bucket that does not exist, is <see cref="Unreachable"/> and never this, because nothing is known of its chains then. Backups to a target
    /// whose chain is missing stop until somebody has looked at it.
    /// </summary>
    NotFound,

    /// <summary>
    /// The condition of a commit did not hold, because another writer or an earlier attempt has written the object. This commit has written nothing. The caller
    /// reads the object that is there: if it is its own it goes on, if it is another's its work on the chain ends, and if there is none the commit is made
    /// again.
    /// </summary>
    Conflict,

    /// <summary>
    /// Another writer holds the chain. Nothing was changed, and the work on the chain is tried again later.
    /// </summary>
    LeaseHeld,

    /// <summary>
    /// The writer no longer holds the chain, and nothing more can be done through it. Whether the call was carried out is not known. The work on the chain ends,
    /// and what the next writer reads says how far it came.
    /// </summary>
    LeaseLost,

    /// <summary>
    /// The target could not be reached or found, did not answer in time, is overloaded or failing, or failed when the call may already have had its effect.
    /// Whether the call was carried out is not known. A target makes a call again by itself where that can help. After that the work on the chain ends, and is
    /// gone on with later.
    /// </summary>
    Unreachable,

    /// <summary>
    /// The disk or the quota of the target is full. The work on the chain ends, and is gone on with once there is space.
    /// </summary>
    OutOfSpace,

    /// <summary>
    /// The credentials for the target are wrong or lack a right. The work on the chain ends, and fails again until somebody has changed them.
    /// </summary>
    AccessDenied,

    /// <summary>
    /// A rule of the target forbids the call: something that can be written only once, a minimum retention or a lock on a bucket. The same call is refused
    /// again, so it is not repeated, and the work on the chain ends.
    /// </summary>
    Refused,

    /// <summary>
    /// The content is not what it was said to be. The call says what that means:
    /// <list type="bullet">
    /// <item>For content that is written, it arrived with another length or checksum than was given, and nothing was written. It can have been damaged on its
    /// way, so the caller sends it once more. After a second time the work on the chain ends.</item>
    /// <item>For content that is being read, it does not have the checksum that the target keeps of it. What was read is of no use. It can have been damaged on
    /// its way, so it can be read once more from the start. After a second time the object on the target is damaged.</item>
    /// <item>For a reading that is to begin at an offset, the object is shorter than that, so it is not the one of which the caller has the beginning. The same
    /// call fails again: the caller reads the object from its start.</item>
    /// </list>
    /// </summary>
    Mismatch,

    /// <summary>
    /// The target lacks something that backups require, or cannot keep an object under its key, such as one whose name is too long for the file system. The
    /// first is found when a chain is opened, or at the call that needs what is missing; the second at the call that writes the object or at the flush
    /// after it. The work on the chain ends, and fails again until the target is another one.
    /// </summary>
    Unsupported,
}
