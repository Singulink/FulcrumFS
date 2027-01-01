using FulcrumFS.Backup;

namespace FulcrumFS;

// The world with the trim of the library, which nothing calls yet.
internal sealed partial class RestoreProcedureWorld
{
    public void Jump(TimeSpan time) => Advance(time);

    public async Task<BackupTrimResult> TrimAsync(Func<BackupTrimStep, bool>? canGoOn = null)
    {
        await WaitForTheReclaimAsync(Repo);
        var target = _target is FakeBackupTarget fake ? fake.AsService : _target;
        var chain = (await ChainsAsync()).Single(c => !c.IsClosed && c.RepositoryId == Repo.Owner.RepositoryId);

        var options = new BackupTrimOptions
        {
            LookAtTime = (_, _) => new(new CheckedTime(Now, 0, BackupTimeValidation.SystemClock)),
            CanGoOn = canGoOn is null ? null : (step, _) => new(canGoOn(step)),
        };

        return (await BackupChainTrim.TrimChainAsync(
            target, chain.Address, options, waitsForLease: false, TimeProvider.System, workDirectory: null, _token)).ShouldNotBeNull();
    }
}
