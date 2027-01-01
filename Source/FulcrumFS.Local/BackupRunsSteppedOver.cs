namespace FulcrumFS;

/// <summary>
/// Names backup runs whose recorded times did not count when the runs of a restore were looked for (see <see cref="SuggestedRestoreSpan.RunsSteppedOver"/>).
/// </summary>
public sealed class BackupRunsSteppedOver
{
    internal BackupRunsSteppedOver(long firstRun, long lastRun, RestoreStepOverReason reason)
    {
        FirstRun = firstRun;
        LastRun = lastRun;
        Reason = reason;
    }

    /// <summary>
    /// Gets the first of the runs.
    /// </summary>
    public long FirstRun { get; }

    /// <summary>
    /// Gets the last of the runs, which is the same as <see cref="FirstRun"/> unless the chain keeps one record for several runs.
    /// </summary>
    public long LastRun { get; }

    /// <summary>
    /// Gets why the times did not count.
    /// </summary>
    public RestoreStepOverReason Reason { get; }
}
