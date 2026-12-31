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
    /// A run that seals looks twice: at its start, which asks ahead of time and whose answer is not used, and right before the commit. The times of the change set
    /// come from the second look alone (see <see cref="CheckedTime"/>).
    /// </remarks>
    /// <param name="policy">The policy that the caller goes by.</param>
    public CheckedTime LookAtTime(BackupPolicy policy)
    {
        return _referenceTime.Look(policy.TimeValidation, policy.AllowedClockOffset, BackupServices?.TimeSource);
    }

    /// <summary>
    /// Reads the system clock and says whether it is validated under a policy, for a trim, which must not go by a time that is not. If it is not validated, an
    /// answer of the reference time source is waited for, for a limited time (see <see cref="ReferenceTimeValidation.LookAsync"/>). It is called with nothing held
    /// that others wait for.
    /// </summary>
    /// <param name="policy">The policy that the caller goes by.</param>
    /// <param name="greatestAge">The greatest age of an answer that the caller accepts, with an older one of which it waits for another.</param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public ValueTask<CheckedTime> LookAtTimeAsync(BackupPolicy policy, TimeSpan greatestAge, CancellationToken cancellationToken)
    {
        return _referenceTime.LookAsync(policy.TimeValidation, policy.AllowedClockOffset, BackupServices?.TimeSource, greatestAge, cancellationToken);
    }

    // Has the reference time source asked where the instance begins to go by a policy (see ReferenceTimeValidation.Ask).
    private void AskForReferenceTime(BackupPolicy policy) => _referenceTime.Ask(policy.TimeValidation, policy.AllowedClockOffset, BackupServices?.TimeSource);
}
