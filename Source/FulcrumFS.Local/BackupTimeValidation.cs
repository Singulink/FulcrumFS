namespace FulcrumFS;

/// <summary>
/// Specifies what the times of a repository's backup runs are validated against.
/// </summary>
public enum BackupTimeValidation
{
    /// <summary>
    /// A time counts as validated only when the reference time source of the instance agrees with the system clock to within the allowed clock offset of
    /// the policy.
    /// </summary>
    ReferenceSource,

    /// <summary>
    /// The system clock is accepted as it is. No reference time source is needed, and the allowed clock offset is not used.
    /// </summary>
    SystemClock,
}
