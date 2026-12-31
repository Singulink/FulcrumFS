namespace FulcrumFS.Backup;

/// <summary>
/// What a service that trims the chains of its clients by itself adds to what a chain says (the plan's 10.5 and 10.10). Each value can only make a backup
/// expire later than it would without it. The time at which a run was received is given with its manifest (see <see cref="BackupTrimDecision.Add"/>).
/// </summary>
internal sealed record BackupTrimLimits
{
    /// <summary>
    /// The limits of a trim that has none.
    /// </summary>
    public static readonly BackupTrimLimits None = new();

    /// <summary>
    /// Gets or initializes the shortest retention. The longer of it and the one that the chain records is used.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan MinimumRetention
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the run that the service has trimmed the chain through by its own record, 0 if none, or <see langword="null"/> to go by the chain.
    /// The lower of the two is used: until both say that a run was trimmed, whether it has expired is decided by its age.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long? TrimmedThroughRun
    {
        get;
        init {
            if (value is { } run)
                ArgumentOutOfRangeException.ThrowIfNegative(run, nameof(value));

            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes a value indicating whether it is an error if the time is missing at which a run or the close of the chain was received. A service
    /// sets it: without that time a run expires by what the client says about its age, and nothing would tell.
    /// </summary>
    public bool RequiresTimesOfReceiving { get; init; }

    /// <summary>
    /// Gets or initializes the time that the close of the chain counts as no earlier than, in UTC, or <see langword="null"/> if there is none.
    /// </summary>
    /// <exception cref="ArgumentException">The value is not in UTC.</exception>
    public DateTime? LowestCloseTime
    {
        get;
        init {
            if (value is { Kind: not DateTimeKind.Utc })
                throw new ArgumentException("The time must be in UTC.", nameof(value));

            field = value;
        }
    }
}
