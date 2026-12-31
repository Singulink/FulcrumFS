using FulcrumFS.Backup;

namespace FulcrumFS;

// What a kind of target supplies to run BackupTargetConformanceTests: a storage of its own for one test, which is empty at first, and what a test cannot do
// through the contract. A test that needs something that a kind of target does not have, or that nobody can bring about there, is inconclusive, and says why.
//
// To support a new kind of target, derive a host for it and a class of the tests, and say in GetObstacle why each thing that the host cannot do cannot be done.
internal abstract class BackupTargetTestHost : IAsyncDisposable
{
    // The length in bytes up to which the target takes content as one piece. The tests put content around it and several times as long.
    public virtual int PartLength => 64 * 1024;

    // The number of objects that the target gives in one page of a listing.
    public virtual int PageLength => 10;

    // The number of variants in a chain whose removal is stopped at each of its steps. A target that does each of many steps on its own needs fewer.
    public virtual int RemovedFileCount => 20;

    // Whether a writer can remove its chain. If not, the target answers Refused.
    public virtual bool RemovesChains => true;

    // Whether main files and manifests are written once: a writer can neither replace nor delete one, and the target answers Refused.
    public virtual bool IsWriteOnce => false;

    // Whether the target trims its chains by itself, so that a run does not (see BackupTarget.TrimsItself).
    public virtual bool TrimsItself => false;

    // For how long the lease of a writer that has ended without giving it up is still held. Zero is a lease that ends with its holder.
    public virtual TimeSpan LeasePeriod => TimeSpan.Zero;

    // Whether InterruptAsync can be called.
    public virtual bool CanInterrupt => false;

    // Whether TakeLeaseAwayAsync can be called.
    public virtual bool CanTakeLeaseAway => false;

    // Gives a target for the storage. A provider can hand out another object each time, so each call may give a new one. The host disposes what it has to.
    public abstract BackupTarget GetTarget();

    // Returns why the tests cannot do something with this kind of target, or null if they can.
    public abstract string? GetObstacle(BackupTargetTestAbility ability);

    // Returns the mark for what this kind of target does not keep of the contract yet, for the test of that name; or null.
    public virtual BackupTargetTestGap? GetKnownGap(string testName) => null;

    // Ends a writer in the way that the end of its process would, whatever it is doing: nothing is flushed and its lease is not given up. A test makes no other
    // call through it afterwards than to dispose it, which does nothing then.
    public virtual ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer) => throw new NotSupportedException();

    // Returns once the lease of a writer that was interrupted has ended.
    public virtual ValueTask WaitForAbandonedLeaseAsync(CancellationToken cancellationToken) => default;

    // Ends the lease of a writer that is alive, as when it was not renewed in time and another took it over.
    public virtual ValueTask TakeLeaseAwayAsync(BackupChainAddress chain, BackupChainWriter writer) => throw new NotSupportedException();

    // Has the clock go on that the leases go by, if they run for a period.
    public virtual void Advance(TimeSpan time) => throw new NotSupportedException();

    // Whether Fail can have a call fail with a kind of error. A host can fail only those that it can bring about.
    public virtual bool CanFail(BackupTargetTestCall call, BackupTargetErrorKind kind) => false;

    // Has every such call for a key fail before it was carried out, until the result is disposed. A flush has the key of a put that it is to make visible.
    public virtual IDisposable Fail(BackupChainAddress chain, BackupTargetTestCall call, string key, BackupTargetErrorKind kind)
    {
        throw new NotSupportedException();
    }

    // Has the deletion of one key fail, whatever else is deleted with it, until the result is disposed. The key stays.
    public virtual IDisposable FailDeletionOfKey(BackupChainAddress chain, string key) => throw new NotSupportedException();

    // Has every look at one object fail that does not open it, and every listing fail that comes to it, until the result is disposed. A listing has given the
    // objects before it by then, if there are some.
    public virtual IDisposable FailLooks(BackupChainAddress chain, string key) => throw new NotSupportedException();

    // Has every listing of chains fail that comes to a chain, until the result is disposed. It has given the chains before it by then, if there are some.
    public virtual IDisposable FailListingOfChains(BackupChainAddress chain) => throw new NotSupportedException();

    // Has nothing be heard of such a call for a key, however often the target makes it again, until the result is disposed. A flush has no key.
    public virtual IDisposable LoseAnswer(BackupChainAddress chain, BackupTargetTestCall call, string? key, BackupTargetTestOutcome outcome)
    {
        throw new NotSupportedException();
    }

    // Has what is still on its way of calls whose answer was lost arrive now, whether or not the target has given it up.
    public virtual void DeliverLateRequests() => throw new NotSupportedException();

    // Waits for the end of a call of a writer. A target can have it wait until nothing is on its way any more, for which the host has the time go by and, on the
    // way, what is late arrive.
    public virtual Task WaitAsync(BackupChainWriter writer, Task call) => call;

    // Has the next such call for a key not come to its end once it was carried out, until it is cancelled. The result completes when it was carried out.
    public virtual Task HoldAnswer(BackupChainAddress chain, BackupTargetTestCall call, string key) => throw new NotSupportedException();

    // Opens an object whose content breaks off after a part of it, for this one reading.
    public virtual ValueTask<BackupObjectStream> OpenBreakingAsync(
        BackupChainAddress chain, BackupChainReader reader, string key, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    // Removes the chain through its writer and interrupts the writer after a number of steps. Returns false if the removal had come to its end before.
    public virtual Task<bool> InterruptRemovalAsync(BackupChainAddress chain, BackupChainWriter writer, int steps, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    // Removes the chain through its writer and has the lease be lost after a number of steps. Returns what the removal has thrown, or null if it had come to its
    // end before that many steps.
    public virtual Task<Exception?> RemoveAndLoseLeaseAsync(BackupChainAddress chain, BackupChainWriter writer, int steps, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    // Makes calls of a writer, and interrupts the writer as InterruptAsync does before a step of them: a change of the storage or a request to it, counted from
    // 0. Returns whether the calls came to that step. If not they have ended by themselves, and the writer is still there.
    public virtual Task<bool> InterruptAtStepAsync(BackupChainAddress chain, BackupChainWriter writer, int step, Func<Task> calls)
    {
        throw new NotSupportedException();
    }

    // Whether LosePowerAsync takes anything. A target that shows only what is durable has nothing to lose.
    public virtual bool CanLosePower => false;

    // Called by a test that calls LosePowerAsync, before it does anything else.
    public virtual void KeepWhatIsDurable()
    {
    }

    // Takes from the storage what a power loss of the machine that has it can take. No writer is open.
    public virtual ValueTask LosePowerAsync() => default;

    // Has the target itself be away: the volume of its directory, or its bucket. No writer is open.
    public virtual void RemoveTarget() => throw new NotSupportedException();

    public virtual ValueTask DisposeAsync() => default;
}

// What the tests can only do with the help of a host, and not with every kind of target.
internal enum BackupTargetTestAbility
{
    // LeasePeriod and Advance.
    MoveTheClockOfTheLease,

    // Fail, for a call for which CanFail says that no error can be brought about.
    Fail,

    FailDeletionOfKey,
    FailLooks,
    FailListingOfChains,
    LoseAnswer,
    HoldAnswer,
    OpenBreaking,
    InterruptRemoval,
    RemoveAndLoseLease,
    InterruptAtSteps,
    RemoveTarget,
}

// The calls that a host has fail.
internal enum BackupTargetTestCall
{
    Read,
    Put,
    Flush,
    Commit,
    Delete,
}

// What became of a call whose answer was lost.
internal enum BackupTargetTestOutcome
{
    NotCarriedOut,
    CarriedOut,

    // It is still on its way (see BackupTargetTestHost.DeliverLateRequests).
    Late,
}

// Ends what a host has brought about.
internal sealed class BackupTargetTestScope(Action end) : IDisposable
{
    public void Dispose() => end();
}
