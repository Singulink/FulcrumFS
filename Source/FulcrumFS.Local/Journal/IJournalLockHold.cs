namespace FulcrumFS.Journal;

/// <summary>
/// One hold of the repository lock, as the journal sees it: the hold that a session of the journal was started under. The repository implements it; the
/// journal's tests use a fake.
/// </summary>
/// <remarks>
/// <para>
/// An instance gets a new hold each time it takes the repository lock, and each take starts a new session. A session keeps the hold it was started
/// under for as long as it lives, and asks everything of that hold and never of the instance, so that nothing a session does is ever answered by a
/// later take of the same instance.</para>
/// <para>
/// The journal never calls a member while it holds the journal lock, which is a leaf, so an implementation is free to take its own locks.</para>
/// </remarks>
internal interface IJournalLockHold
{
    /// <summary>
    /// Confirms that the instance still owns the repository by this hold: that the lock handle of this hold still works, and that the session ID that
    /// the path of the session file leads to is the one that was written when this hold was taken.
    /// </summary>
    /// <returns><see langword="true"/> if the instance is the owner by this hold; <see langword="false"/> if it is not, if that could not be
    /// established, or if the hold has been given up.</returns>
    /// <remarks>
    /// <para>
    /// The check begins when it is called, and an earlier confirmation never answers it. A check that fails gives the hold up, which ends the
    /// session that was started under it (see <see cref="GiveUp"/>).</para>
    /// <para>
    /// <b>What may be thrown.</b> A failure of the file system, and a hold whose handles are closed, are a check that failed: an implementation
    /// returns <see langword="false"/> for them and does not throw. Nothing else is expected to come out of the call. The journal does not rely
    /// on that: whatever an implementation does throw, the journal takes for a check that failed, and ends the session and gives the hold up
    /// itself.</para>
    /// </remarks>
    bool ConfirmOwnership();

    /// <summary>
    /// Gives the hold up: the instance no longer holds the repository lock by it, and takes the lock again at the next operation of its application,
    /// which starts a new session. Does nothing if the hold has been given up already. It never throws and never waits for a check that is under way
    /// on another thread.
    /// </summary>
    /// <remarks>
    /// The session calls this once it has ended itself, after a failed append or a failed flush. Whoever else gives the hold up tells the session that
    /// was started under it first (see <see cref="JournalSession.NoteLockGivenUp"/>).
    /// </remarks>
    void GiveUp();
}
