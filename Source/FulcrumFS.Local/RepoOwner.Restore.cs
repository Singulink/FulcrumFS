using FulcrumFS.Backup;

namespace FulcrumFS;

/// <content>
/// What a restore requires of a live repository that it is given (the plan's section 11).
/// </content>
internal sealed partial class RepoOwner
{
    private const string MakeARun =
        "With the application stopped, make a housekeeping run, wait for the target with FileRepo.WaitForTargetsAsync, and restore again.";

    /// <summary>
    /// Returns why a chain may lack something that the repository has and what can be done about it, in sentences, or <see langword="null"/> if the chain has
    /// everything.
    /// </summary>
    /// <param name="chain">The chain.</param>
    /// <param name="asOf">The newest change set that the chain has.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <remarks>
    /// <para>
    /// <b>Three things say together that the chain has everything.</b> The repository backs up to this chain, by the cursor of a target. The chain is as of the newest
    /// change set of the repository, by its ID. And nothing in the repository is unreported (see <see cref="UnreportedChanges"/>). What other targets have is not
    /// asked.</para>
    /// <para>
    /// <b>The first is needed beside the others</b> for a repository whose policy was removed and attached again: what changed in between was consumed by runs that
    /// reported nothing, and until the first seal after that its newest change set is still the one that the old chain is as of.</para>
    /// <para>
    /// It is asked between runs, in the entry of one, as a change of the policy is made, and waits for no target. It says nothing about what comes after it: the
    /// application that uses the repository is stopped for the whole of a restore.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The call is made from inside one of a run's own callbacks.</exception>
    /// <exception cref="NotSupportedException">As in <see cref="EnsureLockAsync"/>.</exception>
    /// <exception cref="TimeoutException">The repository lock could not be had within the usual access wait.</exception>
    /// <exception cref="IOException">The records of the repository could not be read.</exception>
    /// <exception cref="InvalidDataException">The record of the last change set is damaged.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public async Task<string?> FindWhatChainLacksAsync(BackupChainAddress chain, ChangeSetReference asOf, CancellationToken cancellationToken)
    {
        ThrowIfInsideRunCallback("The repository cannot be compared with a backup chain");

        while (true)
        {
            await EnsureLockAsync(cancellationToken).ConfigureAwait(false);

            if (RepositoryId != chain.RepositoryId)
            {
                return $"The chain belongs to another repository, and the ID of this one is '{RepositoryId}'. Choose a chain of this repository, which " +
                    "FileRepoBackup.ListChainsAsync lists by the ID.";
            }

            using var run = await EnterForPolicyAsync(cancellationToken).ConfigureAwait(false);

            if (run is null)
                continue;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.CancellationToken);

            try
            {
                string? lack = FindWhatChainLacks(chain, asOf, linked.Token);

                // Another instance can have had the repository, whatever was read. The check is made after that, and ends the session if it fails.
                if (ConfirmOwnership() && !run.CancellationToken.IsCancellationRequested)
                    return lack;
            }
            catch (Exception) when (run.CancellationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // A session start or a dispose stopped the reading, or changed what was read.
                ObjectDisposedException.ThrowIf(_isDisposed, typeof(FileRepo));
            }
        }
    }

    private string? FindWhatChainLacks(BackupChainAddress chain, ChangeSetReference asOf, CancellationToken cancellationToken)
    {
        if (BackupTargets.GetAsOf(chain.ChainId) is not { } cursor)
        {
            if (BackupTargets.IsBaseUnderWay(chain.ChainId))
                return $"The repository has not recorded yet that the first full backup of the chain is complete. {MakeARun}";

            return "No target of the repository's backup policy goes on with the chain, so the repository can have changed without the chain being told, and no " +
                "housekeeping run brings the chain up to date. Choose the chain that the repository backs up to now. To restore what this one has, and nothing that " +
                "changed since, give the run that the restore ends at with RestoreEnd.AtRun.";
        }

        var reasons = new List<string>();
        long newestRun = Math.Max(BackupTargets.NewestSealedRun, RepoBackupTargets.ReadNewestSealedRun(Layout.Backup));

        if (asOf.Run < newestRun)
            reasons.Add($"The chain has the changes up to run {asOf.Run}, and the newest run that reported changes is {newestRun}.");
        else if (cursor != asOf)
            reasons.Add($"The chain is as of a run {asOf.Run} that is not the one which the repository has recorded for it. If that stays " +
                "so after a run, the status of the target says why.");

        if (UnreportedChanges.Find(this, cancellationToken) is { Count: > 0 } found)
            reasons.Add($"No run has reported these yet: {string.Join(", ", found)}.");

        return reasons.Count is 0 ? null : $"{string.Join(" ", reasons)} {MakeARun}";
    }
}
