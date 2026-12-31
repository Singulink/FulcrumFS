namespace FulcrumFS;

/// <content>
/// The cut-off of a run (the plan's 7.4): what the removal rule of the instance gives the run, the callback of the rule for an external backup, and
/// the cut-off that a caller gives under the manual rule.
/// </content>
internal sealed partial class RepoHousekeeping
{
    private const string RemovalRuleSetting = "DeletedFileRemoval";

    // Works out the cut-off of the run that is inside its steps, after the two steps that can append lines and before the cut (the plan's 7.1 and
    // 7.4, decision 127), and takes the time of the run. A delay gives now less the delay; removal at commit gives every deletion, which compares
    // no times and under which the run files nothing; the manual rule gives what the caller gave, or none.
    //
    // The rule for an external backup gives what its callback answers, or, with a minimum age, the earlier of that and now less the minimum age;
    // no answer gives no cut-off. The callback is asked at most once in a run, here, and only if the journal holds something that a cut-off could
    // release (see NeedsCutOff). It is awaited on the run with the run's token. If it throws, or answers a time later than the time of the run,
    // the run has no cut-off, says why in its result, and makes its other steps. A cancellation of the run that it passes on is the run's.
    //
    // Under a backup policy there is no rule for whole files: every deletion is released, and the gate and the retention keep the file instead. The
    // callback is never asked, and a cut-off that the caller gave does nothing.
    private async ValueTask WorkOutCutOffAsync(JournalRunWork work)
    {
        var result = _result;
        var rule = _removalRule;
        DateTimeOffset? lastBackupStart = null;

        if (result.HasBackupPolicy)
        {
            _utcNow = _time.GetUtcNow().UtcDateTime;
            result.CutOff = _cutOff = RepoRunCutOff.Everything;

            return;
        }

        if (rule.Kind is DeletedFileRemovalKind.OnceBackedUp && NeedsCutOff(work))
        {
            result.HasAskedLastBackupStart = true;

            try
            {
                lastBackupStart = await _run.CallOutAsync(
                    static (getLastBackupStart, cancellationToken) => getLastBackupStart(cancellationToken),
                    rule.GetLastBackupStart!,
                    _cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested || _callerToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.CutOffFailure = ex;
            }
        }

        // Taken once the callback has answered, so that a time it took when it was asked is not later than the time of the run.
        var now = _time.GetUtcNow();
        _utcNow = now.UtcDateTime;

        if (rule.Kind is not DeletedFileRemovalKind.OnceBackedUp)
        {
            _cutOff = rule.GetCutOff(_utcNow, _givenCutOff);
        }
        else if (lastBackupStart is not { } start)
        {
            _cutOff = RepoRunCutOff.None;
        }
        else if (start > now)
        {
            // The round-trip form of a time is the same in every culture.
            _cutOff = RepoRunCutOff.None;
            result.CutOffFailure = new InvalidOperationException(
                $"The callback of {nameof(DeletedFileRemoval)}.{rule} answered {start:O} as the start of the last backup, which is later than the time of the run, " +
                $"{now:O}. A run releases no deletion on such an answer. The time must be on this host's clock, and no later than the moment the backup " +
                "began to read the repository.");
        }
        else
        {
            _cutOff = rule.GetBackupCutOff(start.UtcDateTime, _utcNow);
        }

        result.CutOff = _cutOff;
    }

    // Whether the journal holds something that a cut-off could release, from what it holds in memory: a line that no run has consumed, which may be
    // a committed deletion that is met for the first time, in the active segment or in a segment that a cut closed and no carry has been written
    // from; a day folder of waiting files, which holds only deletions that were not released; or a line in the carry that only a run with a
    // cut-off acts on: a deletion that was released and whose file a run without a cut-off found still readable or could not look at, and what a
    // session start carried without reading it as a run does. The other lines of the carry need no cut-off.
    private bool NeedsCutOff(JournalRunWork work)
    {
        return work.SegmentHoldsLine || work.HasClosedInput || work.CarryHoldsUnreleasedWork || _heldDays.Count > 0;
    }

    // A run can be given a cut-off only under the manual rule (the plan's 7.4), whether or not a policy is attached, so that a schedule and a
    // host's own calls can never remove by two rules.
    private void ThrowIfCutOffIsRefused(RepoRunCutOff? cutOff)
    {
        if (cutOff is not null && !_removalRule.TakesCutOff)
        {
            throw new InvalidOperationException(
                $"A housekeeping run can be given a cut-off only where {RemovalRuleSetting} is {nameof(DeletedFileRemoval.Manual)}. This instance's " +
                $"{RemovalRuleSetting} is {_removalRule}: run housekeeping without a cut-off, and the run removes by that rule.");
        }
    }
}
