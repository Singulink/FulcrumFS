using FulcrumFS.Backup;

namespace FulcrumFS;

/// <content>
/// The looks at the system clock and at whether it is validated (the plan's 10.5), as the runs and the work on the targets make them.
/// </content>
internal sealed partial class RepoOwner
{
    private readonly ReferenceTimeValidation _referenceTime;

    /// <summary>
    /// Gets a value indicating whether the caller is inside a call that asks the reference time source of the instance, for whichever repository. A wait for the
    /// backup targets could wait for itself from there, since a trim waits for the answer.
    /// </summary>
    public bool IsInsideTimeSourceCall => BackupServices?.TimeSource is { } source && _referenceTime.IsInsideQuestion(source);

    /// <summary>
    /// Reads the system clock and says whether it is validated under a policy, for a seal. It never waits and never throws, whatever the reference time source
    /// does. It starts a question to the source if one is due (see <see cref="ReferenceTimeValidation.Look"/>).
    /// </summary>
    /// <remarks>
    /// A run that seals looks twice: at its start, which asks ahead of time and whose answer is not used, and at the seal, right before it writes the change set.
    /// The times of the change set come from the second look alone (see <see cref="CheckedTime"/>).
    /// </remarks>
    /// <param name="policy">The policy that the caller goes by.</param>
    public CheckedTime LookAtTime(BackupPolicy policy)
    {
        return _referenceTime.Look(policy.TimeValidation, policy.AllowedClockOffset, BackupServices?.TimeSource);
    }

    /// <summary>
    /// Reads the system clock and says whether it is validated, for the trim of a chain, which must not go by a time that is not. If it is not validated, an answer of
    /// the reference time source is waited for, for a limited time (see <see cref="ReferenceTimeValidation.LookAsync"/>).
    /// </summary>
    /// <param name="validation">What the times of the chain are validated against, as its <c>chain.info</c> records it. Not that of the policy, which the chain may
    /// not have yet: what is trimmed is decided by the values of the chain.</param>
    /// <param name="allowedClockOffset">The allowed clock offset that <c>chain.info</c> records.</param>
    /// <param name="greatestAge">The greatest age of an answer that the caller accepts, with an older one of which it waits for another.</param>
    /// <param name="cancellationToken">A token that ends the wait: that of the pass.</param>
    /// <remarks>
    /// <para>
    /// <b>It is called with nothing held that others wait for.</b></para>
    /// <para>
    /// <b>If the time is not validated,</b> nothing is trimmed, and that does not count as the trim of the day: the trim stays due, and is tried again by the first pass
    /// after <see cref="TimeNotValidated.NextTryAt"/>, or by the next pass if there is no such time.</para>
    /// <para>
    /// <b>If it is,</b> the trim takes <see cref="CheckedTime.UtcNow"/> as the current time, and no reading of its own. However long the trim takes,
    /// it needs no second look: a time that has passed expires less, and the lease keeps every later run out of the chain.</para>
    /// <para>
    /// <b>If the token is cancelled,</b> the pass has ended. The trim has not failed, and nothing is reported of it.</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public ValueTask<CheckedTime> LookAtTimeAsync(
        BackupTimeValidation validation, TimeSpan allowedClockOffset, TimeSpan greatestAge, CancellationToken cancellationToken)
    {
        return _referenceTime.LookAsync(validation, allowedClockOffset, BackupServices?.TimeSource, greatestAge, cancellationToken);
    }

    /// <summary>
    /// Reads the system clock and says whether it is validated as a chain asks for, for the trim of that chain, by an answer that is no older than an hour. See
    /// <see cref="LookAtTimeAsync"/> for what the caller has to know.
    /// </summary>
    /// <param name="chain">The content of the <c>chain.info</c>, whose values the time is validated by.</param>
    /// <param name="cancellationToken">A token that ends the wait: that of the pass.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public ValueTask<CheckedTime> LookAtTimeForTrimAsync(BackupChainInfoFile chain, CancellationToken cancellationToken)
    {
        return _referenceTime.LookForTrimAsync(chain, BackupServices?.TimeSource, cancellationToken);
    }

    // Has the reference time source asked where the instance begins to go by a policy (see ReferenceTimeValidation.Ask).
    private void AskForReferenceTime(BackupPolicy policy) => _referenceTime.Ask(policy.TimeValidation, policy.AllowedClockOffset, BackupServices?.TimeSource);
}
