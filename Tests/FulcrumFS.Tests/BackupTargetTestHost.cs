using FulcrumFS.Backup;

namespace FulcrumFS;

// What a kind of target supplies to run BackupTargetConformanceTests: a storage of its own for one test, which is empty at first, and what a test cannot do
// through the contract. A test that needs something that a kind of target does not have, or that nobody can bring about there, is inconclusive.
internal abstract class BackupTargetTestHost : IAsyncDisposable
{
    // The length in bytes up to which the target takes content as one piece. The tests put content around it and several times as long.
    public virtual int PartLength => 64 * 1024;

    // The number of objects that the target gives in one page of a listing.
    public virtual int PageLength => 10;

    // Whether a writer can remove its chain. If not, the target answers Refused.
    public virtual bool RemovesChains => true;

    // Whether InterruptAsync can be called.
    public virtual bool CanInterrupt => false;

    // Whether TakeLeaseAwayAsync can be called.
    public virtual bool CanTakeLeaseAway => false;

    // Gives a target for the storage. A provider can hand out another object each time, so each call may give a new one. The host disposes what it has to.
    public abstract BackupTarget GetTarget();

    // Ends a writer in the way that the end of its process would, whatever it is doing: nothing is flushed and its lease is not given up. A test makes no other
    // call through it afterwards than to dispose it, which does nothing then.
    public virtual ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer) => throw new NotSupportedException();

    // Returns once the lease of a writer that was interrupted has ended.
    public virtual ValueTask WaitForAbandonedLeaseAsync(CancellationToken cancellationToken) => default;

    // Ends the lease of a writer that is alive, as when it was not renewed in time and another took it over.
    public virtual ValueTask TakeLeaseAwayAsync(BackupChainAddress chain, BackupChainWriter writer) => throw new NotSupportedException();

    public virtual ValueTask DisposeAsync() => default;
}
