using Singulink.Enums;

namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that is thrown when a backup target cannot do what is asked of it.
/// </summary>
/// <remarks>
/// <see cref="Kind"/> says what went wrong. After <see cref="BackupTargetErrorKind.Unreachable"/> it is not known whether the call was carried out.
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
    /// Gets how long to wait before the lease can be had, for the kind <see cref="BackupTargetErrorKind.LeaseHeld"/> and if the target can say;
    /// <see langword="null"/> otherwise.
    /// </summary>
    internal TimeSpan? RetryAfter { get; init; }
}
