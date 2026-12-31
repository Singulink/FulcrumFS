using Singulink.Enums;

namespace FulcrumFS.Backup;

/// <summary>
/// The three times of a run that a change set records and a manifest repeats, with whether they were validated (the plan's 9.2). They come from one reading
/// of the clock, so they are validated together, and are in order.
/// </summary>
internal sealed record BackupRunTimes
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupRunTimes"/> class. The times are kept to the second, each rounded to the side on which it stays
    /// true (see <see cref="BackupTime"/>).
    /// </summary>
    /// <param name="readFrom">When the run noted the staged transactions, in UTC. Rounded down.</param>
    /// <param name="readTo">When the run made its cut, in UTC. Rounded up.</param>
    /// <param name="sealedAt">When the change set was sealed, in UTC. Rounded up.</param>
    /// <param name="validatedBy">What the clock was validated against, or <see langword="null"/> if it was not.</param>
    /// <exception cref="ArgumentException">A time is not in UTC, or the times are not in order.</exception>
    public BackupRunTimes(DateTime readFrom, DateTime readTo, DateTime sealedAt, BackupTimeValidation? validatedBy)
    {
        if (validatedBy is { } validation && !validation.IsDefined())
            throw new ArgumentOutOfRangeException(nameof(validatedBy), validatedBy, "The value is not a defined time validation.");

        ReadFrom = BackupTime.RoundDown(readFrom);
        ReadTo = BackupTime.RoundUp(readTo);
        SealedAt = BackupTime.RoundUp(sealedAt);
        ValidatedBy = validatedBy;

        if (readFrom > readTo || readTo > sealedAt)
            throw new ArgumentException("The times of a run must be in order.");
    }

    /// <summary>
    /// Gets when the run noted the staged transactions. It is recorded for a later version, and nothing uses it yet.
    /// </summary>
    public DateTime ReadFrom { get; }

    /// <summary>
    /// Gets when the run made its cut, which is when it had finished reading. The runs of a restore are chosen by it.
    /// </summary>
    public DateTime ReadTo { get; }

    /// <summary>
    /// Gets when the change set was sealed. A trim goes by it.
    /// </summary>
    public DateTime SealedAt { get; }

    /// <summary>
    /// Gets what the clock was validated against, or <see langword="null"/> if the times are not validated.
    /// </summary>
    public BackupTimeValidation? ValidatedBy { get; }
}
