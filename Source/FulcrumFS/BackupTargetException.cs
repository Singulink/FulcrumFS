using Singulink.Enums;

namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that is thrown when a backup target cannot do what is asked of it.
/// </summary>
/// <remarks>
/// <see cref="Kind"/> says what went wrong. After <see cref="BackupTargetErrorKind.Unreachable"/> and <see cref="BackupTargetErrorKind.LeaseLost"/> it is not
/// known whether the call was carried out, and after every other kind it was not (see <see cref="BackupTargetErrorKind"/>).
/// </remarks>
public sealed class BackupTargetException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupTargetException"/> class.
    /// </summary>
    /// <param name="kind">What went wrong.</param>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The failure behind it, if there is one.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a member of the enumeration.</exception>
    internal BackupTargetException(BackupTargetErrorKind kind, string message, Exception? innerException = null) : base(message, innerException)
    {
        if (!kind.IsDefined())
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The value is not a defined kind of error.");

        Kind = kind;
    }

    /// <summary>
    /// Gets what went wrong.
    /// </summary>
    public BackupTargetErrorKind Kind { get; }

    /// <summary>
    /// Gets how long to wait until the lease can be had if whoever holds it has ended, for the kind <see cref="BackupTargetErrorKind.LeaseHeld"/> on a target
    /// whose leases run for a period; <see langword="null"/> otherwise.
    /// </summary>
    /// <remarks>
    /// It is more than zero and no longer than a lease period. A target whose leases run for a period always gives it, since a caller that has no next time
    /// waits for that long and tries once more. A lease that ends with its holder has none: one that is held then is held by a writer that is alive.
    /// </remarks>
    internal TimeSpan? RetryAfter { get; init; }
}
