using System.Diagnostics;

namespace FulcrumFS;

/// <summary>
/// Describes the backup runs that a restore to a point in time should go through, or why the chain cannot serve that point (see
/// <see cref="FileRepoBackup.SuggestSpanAsync"/>).
/// </summary>
public sealed class SuggestedRestoreSpan
{
    private readonly BackupChainAddress _chain;
    private readonly RestoreSpanSuggestion _suggestion;

    internal SuggestedRestoreSpan(BackupChainAddress chain, RestoreSpanSuggestion suggestion)
    {
        _chain = chain;
        _suggestion = suggestion;

        Refusal = suggestion.Problem switch {
            RestoreSpanProblem.None => null,
            RestoreSpanProblem.BaseNotCompleted => RestoreSpanRefusal.FirstBackupNotCompleted,
            RestoreSpanProblem.BeforeFirstRestorableRun => RestoreSpanRefusal.BeforeFirstRestorableRun,
            RestoreSpanProblem.Trimmed => RestoreSpanRefusal.Trimmed,
            RestoreSpanProblem.BeingDeleted => RestoreSpanRefusal.BeingDeleted,
            RestoreSpanProblem.ManifestOfAnotherChain => RestoreSpanRefusal.RecordOfAnotherChain,
            RestoreSpanProblem.RestorePointTooEarly => RestoreSpanRefusal.PointTooEarly,
            var other => throw new UnreachableException($"The finder of a span does not give '{other}'."),
        };

        RunsSteppedOver = [.. suggestion.SteppedOver.Select(r => new BackupRunsSteppedOver(r.FirstRun, r.LastRun, r.Reason))];
        Gaps = [.. suggestion.Holes.Select(BackupChainGap.Create)];
    }

    /// <summary>
    /// Gets why the chain cannot serve the point, or <see langword="null"/> if it can. <see cref="FirstRun"/> and <see cref="LastRun"/> throw if there is a
    /// reason.
    /// </summary>
    /// <remarks>
    /// Do not go around a refusal by giving the restore the first run that the chain does accept: files that the restored database references could then be
    /// missing from the restored repository, and nothing would say so.
    /// </remarks>
    public RestoreSpanRefusal? Refusal { get; }

    /// <summary>
    /// Gets the run that the restore should begin at, for <see cref="FileRepoBackup.RestoreAsync"/>. It is one more than <see cref="LastRun"/> if every run of
    /// the chain is early enough, and the restore then has nothing to put to the database but what was unresolved already.
    /// </summary>
    /// <exception cref="InvalidOperationException">The chain cannot serve the point (see <see cref="Refusal"/>).</exception>
    public long FirstRun => Span.FirstRun;

    /// <summary>
    /// Gets the newest run that the chain had when it was looked at, which is the one that <see cref="RestoreEnd.Newest"/> and
    /// <see cref="RestoreEnd.LiveRepositoryIsLost"/> end a restore at unless a backup is made in between.
    /// </summary>
    /// <exception cref="InvalidOperationException">The chain cannot serve the point (see <see cref="Refusal"/>).</exception>
    public long LastRun => Span.LastRun;

    /// <summary>
    /// Gets the runs whose own times did not count, and for which the restore begins earlier than it might have to, or the chain cannot serve the point, in
    /// their order. Empty if there are none.
    /// </summary>
    /// <remarks>
    /// Nothing has to be done about them: an earlier first run is safe, and only puts more files to the database. Many of them with the reason
    /// <see cref="RestoreStepOverReason.NotValidated"/> say that the reference time source of the repository's machine does not work.
    /// </remarks>
    public IReadOnlyList<BackupRunsSteppedOver> RunsSteppedOver { get; }

    /// <summary>
    /// Gets the backup runs whose record is missing from the chain or damaged, in their order, wherever they are. Empty if there are none, as in every chain that
    /// is not damaged. <see cref="RestoreResult.Gaps"/> says what a gap does to a restore.
    /// </summary>
    /// <remarks>
    /// They are given with a suggestion, and with <see cref="RestoreSpanRefusal.BeforeFirstRestorableRun"/>. Any other refusal comes before they are looked for.
    /// </remarks>
    public IReadOnlyList<BackupChainGap> Gaps { get; }

    private RestoreSpan Span => _suggestion.Span ?? throw new InvalidOperationException(
        $"The backup chain '{_chain}' cannot serve a restore to the point in time: {RestoreWriter.GetMessage(_suggestion.Problem)}.");
}
