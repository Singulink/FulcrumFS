using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// Restores to the newest run of the live repository at any moment, also when no run was made for it. The restore may refuse. If it does not, the copy has to have
// everything that the database references at that moment, with the newest variants, and nothing live that it does not reference.
internal sealed partial class RestoreProcedureWorld
{
    // Work that leaves the repository in any state: what WorkAsync does, runs that are interrupted anywhere, and a policy that is away for a while.
    public async Task WorkWithFaultsAsync()
    {
        switch (_random.Next(12))
        {
            case 0 or 1:
                await InterruptRunAsync();
                break;
            case 2 when _random.Next(3) is 0:
                await LeaveThePolicyForAWhileAsync();
                break;
            default:
                await WorkAsync(steps: 1);
                break;
        }
    }

    // Tries every chain of the repository. Returns how many restores were accepted and how many refused.
    public async Task<(int Accepted, int Refused)> TryRestoreNewestAsync()
    {
        await WaitForTheReclaimAsync(Repo);
        int accepted = 0, refused = 0;

        foreach (var chain in (await ChainsAsync()).Where(c => c.RepositoryId == Repo.Owner.RepositoryId && c.FirstRestorableRun is not null))
        {
            string because = $"newest of {chain.ChainId}: {string.Join(" ", Log)}";
            var copy = new RepoOwnerTestHarness(createDirectory: false) { Time = _owners.Time };

            try
            {
                var span = await FileRepoBackup.SuggestSpanAsync(_target, chain, Now, TimeSpan.Zero, _token);

                try
                {
                    await FileRepoBackup.RestoreAsync(
                        _target, chain, span.FirstRun, RestoreEnd.Newest(Repo), RestoreIdentity.Copy, copy.BaseDirectory, _token);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("does not hold everything", StringComparison.Ordinal))
                {
                    refused++;
                    continue;
                }

                accepted++;
                await using var restored = FileRepo.OpenReadOnly(copy.BaseDirectory);
                var entries = await restored.EnumerateFilesAsync(_token).ToListAsync(_token);
                Referenced.Except(entries.Select(e => e.FileId)).ShouldBeEmpty(because);
                entries.Where(e => !e.IsIndeterminate).Select(e => e.FileId).Except(Referenced).ShouldBeEmpty(because);

                foreach (var file in Referenced)
                {
                    foreach (string id in new[] { "thumb", "small" })
                        (await ReadVariantAsync(restored, file, id)).ShouldBe(_variants[file].GetValueOrDefault(id), because);
                }
            }
            finally
            {
                if (copy.Root.Exists)
                    copy.Root.Delete(recursive: true);
            }
        }

        return (accepted, refused);
    }

    private async Task InterruptRunAsync()
    {
        int steps = _random.Next(1, 40);
        RepoHousekeepingStep? stoppedAt = null;

        Repo.Housekeeping.StepHook = (step, _) =>
        {
            // A waiting file that a run cannot open can leave a file that was deleted in a new chain for good, if its deletion was reported before (see
            // Newest_DeletionStillWaitingWhenABaseIsResumed_IsNotBack). It costs space and loses nothing, so the fault comes one step later.
            if (step is RepoHousekeepingStep.WaitingFileOpening && steps is 1)
                return;

            if (--steps is 0)
            {
                stoppedAt = step;
                throw new IOException("Something holds the file.");
            }
        };

        var outcome = (await Repo.RunHousekeepingAsync(_token)).Outcome;
        Repo.Housekeeping.StepHook = null;
        Log.Add($"fault@{stoppedAt}:{outcome}");
        await Repo.WaitForTargetsAsync(cancellationToken: _token);

        if (_random.Next(3) is 0)
            await EndSessionAsync();

        Tick();
    }

    private async Task LeaveThePolicyForAWhileAsync()
    {
        Log.Add("detach");
        await Repo.RemoveBackupPolicyAsync(_token);

        for (int i = _random.Next(3); i > 0; i--)
            await CommitAsync();

        if (_random.Next(2) is 0)
            await ChangeVariantAsync();

        await Repo.RunHousekeepingAsync(_token);
        Tick();
        (await Repo.SetBackupPolicyAsync(NewPolicy(TargetId), cancellationToken: _token)).Attached.ShouldBeTrue();
        Log.Add("attach");
        Runs.Clear();
        Tick();
    }
}
