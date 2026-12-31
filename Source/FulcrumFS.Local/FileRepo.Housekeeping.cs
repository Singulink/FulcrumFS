namespace FulcrumFS;

/// <content>
/// The housekeeping call and the last run.
/// </content>
public sealed partial class FileRepo
{
    /// <summary>
    /// Gets the result of the last housekeeping run of this instance, scheduled or called, or <see langword="null"/> if it has made none.
    /// </summary>
    /// <remarks>
    /// It is set as the run ends, before <see cref="HousekeepingRunCompleted"/> is raised. Its <see cref="FileRepoRunResult.EventHandlerExceptions"/> is
    /// filled a moment later, once the events that the run found have been raised, and does not change after that. A read-only instance makes no run,
    /// and this is always <see langword="null"/> there.
    /// </remarks>
    public FileRepoRunResult? LastRun => _housekeeping?.LastRun;

    /// <summary>
    /// Runs the housekeeping of the repository by the settings of the instance, as a scheduled run does.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that ends this call's wait. The run itself is cancelled only when no caller that waits for it
    /// is left.</param>
    /// <returns>The result of the run that this call made or joined.</returns>
    /// <remarks>
    /// <para>
    /// A run consumes the records that transactions leave, removes deleted files as <see cref="FileRepoOptions.DeletedFileRemoval"/> says, and resolves
    /// indeterminate files through <see cref="FileRepoOptions.IndeterminateFileResolver"/>. Under <see cref="DeletedFileRemoval.Manual"/> it removes no
    /// deleted file: <see cref="RunHousekeepingAsync(DateTimeOffset?, CancellationToken)"/> says which.</para>
    /// <para>
    /// <b>It does not throw for the state of the repository.</b> A repository that cannot be reached, a run that was cancelled or that the dispose of the
    /// instance stopped, and every other way a run ends are outcomes, which the result reports (see <see cref="FileRepoRunResult.Outcome"/>). The call
    /// opens the repository if it is not open, as any operation does, and the run then starts.</para>
    /// <para>
    /// <b>Calls do not overlap.</b> A call made while a run is under way waits for that run and then makes its own; a call that comes while another call
    /// waits for its turn joins it. A scheduled run never starts while a run is under way. A run, called or scheduled, also waits while an enumeration
    /// reads the repository's records at its start (see <see cref="EnumerateFilesAsync"/>).</para>
    /// <para>
    /// The run raises no event while it runs. Once it is over it raises what it found, and then <see cref="HousekeepingRunCompleted"/>, and the call
    /// returns after that. What the handlers throw is listed in the run's result (see <see cref="FileRepoRunResult.EventHandlerExceptions"/>), and never
    /// comes out of the call.</para>
    /// <para>
    /// A read-only instance runs no housekeeping: the call fails with an <see cref="InvalidOperationException"/>.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The call is made from inside a callback of a housekeeping run, such as the callback of the removal
    /// rule or the resolver, or from inside the backup target provider while a run asks a new target something before its steps: the run waits for the
    /// callback, so the call would wait for itself. Or the instance is read-only.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed, also when it was disposed before the run started.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public Task<FileRepoRunResult> RunHousekeepingAsync(CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return Task.FromException<FileRepoRunResult>(refusal);

        return Housekeeping.RunAsync(cancellationToken);
    }

    /// <summary>
    /// Runs the housekeeping of a repository whose removal of deleted files is <see cref="DeletedFileRemoval.Manual"/>, and removes the files whose
    /// deletion was recorded before the specified instant. A <see langword="null"/> instant removes none, and the run does everything else. Under a backup policy
    /// the instant means nothing (see the remarks).
    /// </summary>
    /// <param name="removeDeletedBefore">The instant before which a deletion has to have been recorded for its file to be removed, or
    /// <see langword="null"/> to remove no deleted file. An instant later than now is taken as now. It is not looked at under a backup policy.</param>
    /// <param name="cancellationToken">A cancellation token that ends this call's wait. The run itself is cancelled only when no caller that waits for it
    /// is left.</param>
    /// <returns>The result of the run that this call made or joined.</returns>
    /// <remarks>
    /// <para>
    /// The time of a deletion is that of its commit, to the second, and a deletion committed at any moment of a second is taken as committed at the end
    /// of it. A file whose deletion committed while another transaction was still adding it is removed once that add has finished.</para>
    /// <para>
    /// <b>Under a backup policy the instant is not looked at,</b> whether it is given or <see langword="null"/>. A run that reports to the backup takes every
    /// file whose deletion has committed out of the repository's files, however long ago that was, and keeps it in the repository's storage until every target
    /// has what it needs of it. A run that does not get as far as its report (see <see cref="FileRepoRunOutcome.BackupNotConfigured"/> and
    /// <see cref="FileRepoRunOutcome.NotSealed"/>) removes no file from the storage either way.</para>
    /// <para>
    /// The run behaves as one of <see cref="RunHousekeepingAsync(CancellationToken)"/> does in every other way. A call that comes while another call
    /// with the same instant waits for its turn joins it.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="FileRepoOptions.DeletedFileRemoval"/> is not <see cref="DeletedFileRemoval.Manual"/>; or
    /// the call is made from inside a callback of a housekeeping run, or from inside the backup target provider while a run asks a new target something before
    /// its steps; or the instance is read-only.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed, also when it was disposed before the run started.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public Task<FileRepoRunResult> RunHousekeepingAsync(DateTimeOffset? removeDeletedBefore, CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return Task.FromException<FileRepoRunResult>(refusal);

        var cutOff = removeDeletedBefore is { } instant ? RepoRunCutOff.At(instant.UtcDateTime) : RepoRunCutOff.None;
        return Housekeeping.RunAsync(cutOff, cancellationToken);
    }
}
