namespace FulcrumFS.Backup;

/// <summary>
/// Says at which run and when a chain was closed. A closed chain gets no more backups, and is deleted whole once its time is a retention period old.
/// </summary>
internal readonly record struct BackupChainClosing
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupChainClosing"/> struct.
    /// </summary>
    /// <param name="run">The run the chain was as of, or <see langword="null"/> if its base had not completed.</param>
    /// <param name="time">The validated time of the close, in UTC, or <see langword="null"/> while there is none. It is kept to the second and rounded up
    /// (see <see cref="BackupTime"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="run"/> is not a run number, or <paramref name="time"/> is not in UTC.</exception>
    public BackupChainClosing(long? run, DateTime? time)
    {
        if (run is { } number)
            BackupText.ThrowIfNotRun(number, nameof(run));

        Run = run;
        Time = time is { } value ? BackupTime.RoundUp(value) : null;
    }

    /// <summary>
    /// Gets the run the chain was as of, or <see langword="null"/> if its base had not completed.
    /// </summary>
    public long? Run { get; }

    /// <summary>
    /// Gets the validated time of the close, in UTC to the second, or <see langword="null"/> if none was to be had at the close and no trim has recorded one
    /// since.
    /// </summary>
    public DateTime? Time { get; }
}
