namespace FulcrumFS.Backup;

/// <summary>
/// Writes a chain on a target, and holds the lease of the chain for as long as it is open (the plan's 10.1). All work on a chain goes through its writer, and
/// one at a time holds a chain.
/// </summary>
/// <remarks>
/// <para>
/// <b>When something becomes visible, and when it is durable.</b> A put may become visible at any moment between its start and the end of the next flush, and so
/// may a deletion. What is visible is complete, and it is durable once a flush that covers it has returned, or once the next writer of the chain is open. So an
/// object that nobody has flushed can be there or not after a crash, but never in part, and one that was deleted can be back. Whatever the next writer then
/// finds stays as it is (see <see cref="BackupTarget.OpenWriterAsync"/>).</para>
/// <para>
/// <b>Order is guaranteed only across a flush.</b> Of two puts, two deletions or a put and a deletion with no flush between them either can reach the target
/// first, also if they are for the same key. A flush covers what this writer has put and deleted, and nothing else on the target.</para>
/// <para>
/// <b>Conditions apply to the commit only.</b> It puts <c>chain.info</c>, a manifest or a plan (see <see cref="BackupChainLayout.IsCommitKey"/>), each of which
/// has no other way onto a target. Every other put is unconditional.</para>
/// <para>
/// <b>What a failure says of the outcome.</b> A call that fails with <see cref="BackupTargetErrorKind.Unreachable"/> or
/// <see cref="BackupTargetErrorKind.LeaseLost"/>, that is cancelled, or whose writer is disposed while it runs may have been carried out. A call that fails with
/// any other kind has changed nothing of the object that it was about. This holds for all that the target has done for the call: if it has repeated a request
/// by itself, and an earlier one of them may have been carried out, a failure of the last one is <see cref="BackupTargetErrorKind.Unreachable"/>, whatever its
/// own kind is.</para>
/// <para>
/// <b>Every call can be made again,</b> which settles an outcome that is not known. A put replaces, a deletion of a missing key succeeds, a flush has no further
/// effect, and a commit under a condition is a <see cref="BackupTargetErrorKind.Conflict"/> if it was carried out before, after which the object that is there
/// shows whose it is. A target repeats a call that failed with <see cref="BackupTargetErrorKind.Unreachable"/> by itself where that
/// can help, before it gives up.</para>
/// <para>
/// <b>What was sent before a flush has no effect after it, as far as the target can see to that.</b> A call whose outcome is not known can still take effect
/// until a flush that began after it has returned, that of a commit included, or until the next writer of the chain is open. So whoever reads an object back and
/// does not find it knows only that nothing stands in the way now. A flush, or the commit made again, settles that nothing comes any more.</para>
/// <para>
/// <b>What remains of that.</b> A target that sends requests to a service which goes on with them after their connection is gone cannot know when the last one
/// is over. It waits for longer than any is known to take, and one can still come later, also under the next writer. A commit then finds that its condition
/// does not hold, if somebody has written the object since. A put or a deletion has no condition: a main file gets the same bytes again, or comes back after a
/// trim has deleted it, which costs space and loses nothing, and the file, the alias or the marker of a variant can be replaced by an older one or removed.
/// Whoever rests on a chain that it does not write to, such as a restore, reads <c>chain.info</c> once more before it finishes, and makes sure that it still
/// allows what was done. That finds a trim or a removal that came late, and not a variant's file that did. A trim commits <c>chain.info</c> before it deletes
/// what that commit expires, under the tag that it has read, and so is not misled by the commit of an old holder that comes late.</para>
/// <para>
/// <b>Once the lease is gone,</b> <see cref="LeaseLost"/> is signalled and every later call but <see cref="BackupChainReader.DisposeAsync"/> fails with
/// <see cref="BackupTargetErrorKind.LeaseLost"/>, those of the reader included. A call that runs meanwhile fails with it too or comes to its end. Either way
/// what it has sent can take effect until the next writer of the chain is open, and after that only as said above.</para>
/// <para>
/// <b>A call that runs when the writer is disposed</b> ends with an <see cref="ObjectDisposedException"/>, unless it has come to its end by then, and nobody can
/// flush what it did. Nothing of it becomes visible once the next writer of the chain is open, as far as the target can see to that, as above.</para>
/// <para>
/// A key of no form that a chain has (see <see cref="BackupChainLayout.IsKey"/>) is refused with an <see cref="ArgumentException"/> by every call that writes.
/// </para>
/// </remarks>
internal abstract class BackupChainWriter : BackupChainReader
{
    /// <summary>
    /// Gets a token that is signalled when the lease is gone without having been given up.
    /// </summary>
    public abstract CancellationToken LeaseLost { get; }

    /// <summary>
    /// Puts an object whole, and replaces one that is there. Several puts can run at once, on different keys.
    /// </summary>
    /// <remarks>
    /// A put that fails before its content was read to the end, or is cancelled before that, shows nothing and leaves what was there. An exception that the
    /// content throws comes out as it is, so that a caller can tell a source that cannot be read from a failure of the target. A put that fails with another
    /// kind than <see cref="BackupTargetErrorKind.Unreachable"/> or <see cref="BackupTargetErrorKind.LeaseLost"/> was not made, and leaves nothing to be flushed.
    /// After those two the object can be there or can still come, and the put is made again.
    /// </remarks>
    /// <exception cref="BackupTargetException">The content has another length or checksum than was given (<see cref="BackupTargetErrorKind.Mismatch"/>), or the
    /// call failed in another way. That the target cannot keep an object with the key (<see cref="BackupTargetErrorKind.Unsupported"/>) may also come only from
    /// the flush.</exception>
    /// <exception cref="ArgumentException">The key is none of a chain, or that of an object that only a commit puts.</exception>
    public abstract ValueTask PutAsync(string key, BackupContent content, CancellationToken cancellationToken);

    /// <summary>
    /// Makes every put and every deletion that this writer has completed visible and durable. Nothing that the writer sent before takes effect after it, as far as
    /// the target can see to that (see the remarks of <see cref="BackupChainWriter"/>).
    /// </summary>
    /// <remarks>
    /// <b>After a flush that failed,</b> with any kind, nothing that it was to cover counts as durable for this writer, although any of it may be visible. So its
    /// caller relies on none of it, whatever it reads. It may flush again: either that flush covers the same puts and deletions, or the writer has ended with the
    /// failure, and every later call but <see cref="BackupChainReader.DisposeAsync"/> fails with the same kind. A target ends the writer where another flush could
    /// succeed without having made anything durable. The next writer then begins with what is there, all of which its opening has made durable (see
    /// <see cref="BackupTarget.OpenWriterAsync"/>).
    /// </remarks>
    /// <exception cref="BackupTargetException">The call failed. With <see cref="BackupTargetErrorKind.Unsupported"/> the target cannot keep one of the objects,
    /// such as one whose name is too long for it, and no later flush of this writer succeeds.</exception>
    public abstract ValueTask FlushAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Flushes, and then puts one object under a condition. When it returns, the object is visible and durable. The flush has also been made if the call fails
    /// with a <see cref="BackupTargetErrorKind.Conflict"/>.
    /// </summary>
    /// <returns>The tag of the object.</returns>
    /// <remarks>
    /// After a <see cref="BackupTargetErrorKind.Conflict"/> the caller reads the object that is there. It can be its own, from an attempt whose answer was
    /// lost. If there is none, nothing stands in the way and the commit is made again. After <see cref="BackupTargetErrorKind.Unreachable"/> the same commit made
    /// again settles whether it was carried out, since it flushes first: it succeeds, or it is a conflict with the caller's own object. A reading alone settles it
    /// only if it finds that object. One that does not find it says nothing, because the commit can still arrive until a flush has returned. After
    /// <see cref="BackupTargetErrorKind.LeaseLost"/> the next writer reads what is there. After any other kind the object is as it was, so a failure
    /// that comes once the object can be seen is never one of them. A target that lets a manifest be written only once refuses the commit of one with any
    /// condition but <see cref="BackupCondition.MustNotExist"/> (<see cref="BackupTargetErrorKind.Refused"/>).
    /// </remarks>
    /// <exception cref="BackupTargetException">The condition did not hold (<see cref="BackupTargetErrorKind.Conflict"/>), or the call failed in another way.
    /// For <see cref="BackupCondition.MustMatch"/> and a key that is missing a target may say <see cref="BackupTargetErrorKind.Unreachable"/>
    /// instead.</exception>
    /// <exception cref="ArgumentException">The key is not that of an object that a commit puts.</exception>
    public abstract ValueTask<string> CommitAsync(string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes objects. A key that is missing counts as deleted. A deletion is durable at the next flush.
    /// </summary>
    /// <remarks>
    /// The failure of one key is in the result, and its kind says of that key what the kind of an exception says of a call: after
    /// <see cref="BackupTargetErrorKind.Unreachable"/> the object may be gone all the same, and after any other kind it is there. The other keys are deleted. A
    /// target that trims itself gives <see cref="BackupTargetErrorKind.Refused"/> for the key of a main file or a manifest, whether or not it is there. If the
    /// call fails as a whole, any of the keys may have been deleted, whatever the kind. Either way it is made again with the same keys.
    /// </remarks>
    /// <returns>The keys that failed, and only those.</returns>
    /// <exception cref="InvalidOperationException">A put of this writer is running or was not flushed. One whose outcome is not known counts as
    /// well.</exception>
    /// <exception cref="BackupTargetException">The call failed as a whole.</exception>
    /// <exception cref="ArgumentException">A key is none of a chain, or is <c>chain.info</c>, which only <see cref="DeleteChainAsync"/> removes.</exception>
    public abstract ValueTask<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the whole chain: every key but <c>chain.info</c>, a flush, <c>chain.info</c>, and then what the target keeps there for itself. The caller has
    /// marked the chain as being deleted before (the plan's 10.5).
    /// </summary>
    /// <remarks>
    /// Wherever it ends, <c>chain.info</c> is still there or nothing else is. A call that fails, with any kind, may have removed a part. Made again after an
    /// interruption it goes on, through this writer or through another one, and on a chain that is gone it succeeds. Once it has returned the writer has no other
    /// use than to be disposed.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A put of this writer is running or was not flushed.</exception>
    /// <exception cref="BackupTargetException">The call failed. A target that removes its chains by itself answers <see cref="BackupTargetErrorKind.Refused"/>.
    /// </exception>
    public abstract ValueTask DeleteChainAsync(CancellationToken cancellationToken);
}
