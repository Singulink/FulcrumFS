namespace FulcrumFS.Backup;

/// <summary>
/// Says which of the times that a chain has count: the one rule by which a trim, a merge of manifests and the choice of the runs of a restore go (the plan's
/// 10.5 and 11.1).
/// </summary>
/// <remarks>
/// <para>
/// The runs are gone through in their order. For each manifest that was not trimmed, the record of <c>chain.info</c> is asked for first
/// (<see cref="TryUseRecordBefore"/>), and then the manifest is added (<see cref="Add"/>).</para>
/// <para>
/// <b>The times of a run count if they were validated,</b> unless the run says that it finished reading before a time that counted before it. Runs do not
/// overlap, so the run then has a wrong time, or the earlier one has. A time that counts is one by which that run and every run before it had been sealed, or
/// had finished reading. So the times that count are in order, and a run whose own do not count goes by the next that do.</para>
/// <para>
/// <b><c>chain.info</c> has two more:</b> the time by which the runs that were trimmed had finished reading, which comes before all others, and the time
/// before which the runs up to one were sealed. That one stands for a later run whose times count, unless the run that it names has times that count
/// itself.</para>
/// </remarks>
/// <param name="trimmedThrough">The run that the chain is trimmed through, or 0. No manifest up to it is added.</param>
/// <param name="trimmedTime">The time by which that run had finished reading, or the default value.</param>
/// <param name="sealedBefore">The record of the chain, if it has one.</param>
/// <param name="countsSystemClock">Whether times that were validated by the system clock count. They do for the choice of the runs of a restore, whatever the
/// chain goes by now. For a trim they do not once the chain goes by a reference source.</param>
internal sealed class BackupCountedTimes(long trimmedThrough, DateTime trimmedTime, BackupRunBound? sealedBefore, bool countsSystemClock)
{
    // The record until the runs that it is about have been gone through.
    private BackupRunBound? _sealedBefore = sealedBefore;

    /// <summary>
    /// Gets the last run for which there is a time that counts, its own or a later one. The runs after it that were gone through have none yet.
    /// </summary>
    public long LastRun { get; private set; } = trimmedThrough;

    /// <summary>
    /// Gets the newest time that has counted. A run that finished reading before it does not count.
    /// </summary>
    public DateTime Newest { get; private set; } = trimmedTime;

    /// <summary>
    /// Adds the next manifest. Returns <see langword="null"/> if its times count, and otherwise why they do not.
    /// </summary>
    public RestoreStepOverReason? Add(ManifestHeader manifest)
    {
        var times = manifest.Times;

        if (times.ValidatedBy is null || (times.ValidatedBy is BackupTimeValidation.SystemClock && !countsSystemClock))
            return RestoreStepOverReason.NotValidated;

        if (times.ReadTo < Newest)
            return RestoreStepOverReason.OutOfOrder;

        LastRun = manifest.LastRun;
        Newest = times.SealedAt;
        return null;
    }

    /// <summary>
    /// Returns <see langword="true"/>, once, if the record is about runs before the given one only and its time counts. It comes after the last run that it is
    /// about and before the next one.
    /// </summary>
    public bool TryUseRecordBefore(long run, out BackupRunBound record)
    {
        record = _sealedBefore.GetValueOrDefault();

        if (_sealedBefore is null || record.Run >= run)
            return false;

        _sealedBefore = null;

        if (record.Run <= LastRun || record.Time < Newest)
            return false;

        LastRun = record.Run;
        Newest = record.Time;
        return true;
    }
}
