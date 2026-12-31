namespace FulcrumFS.Backup;

/// <summary>
/// What the work for a target knows of its chain, for the status of the target (see <see cref="BackupTargetPass.ReportChain"/>).
/// </summary>
internal sealed record BackupChainReport
{
    /// <summary>
    /// Gets the size of the chain, or <see langword="null"/> if it is not known.
    /// </summary>
    public long? ChainBytes { get; init; }

    /// <summary>
    /// Gets the number of files that the passes of this instance left out of the chain because the repository had lost them (see
    /// <see cref="BackupTargetStatus.FilesLeftOut"/>).
    /// </summary>
    public long FilesLeftOut { get; init; }

    /// <summary>
    /// Gets when the chain was last trimmed, or <see langword="null"/> if it never was or the target trims itself.
    /// </summary>
    public DateTimeOffset? LastTrimmedAt { get; init; }

    /// <summary>
    /// Gets the run that the chain is trimmed through, or <see langword="null"/> if it was never trimmed or the target trims itself.
    /// </summary>
    public long? TrimmedThroughRun { get; init; }

    /// <summary>
    /// Gets a value indicating whether a trim that was due was skipped for want of a validated time.
    /// </summary>
    public bool TrimSkipped { get; init; }
}
