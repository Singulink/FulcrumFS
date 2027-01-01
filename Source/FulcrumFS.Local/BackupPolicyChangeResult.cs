namespace FulcrumFS;

/// <summary>
/// Describes what a call that sets or removes the backup policy of a repository did (see <see cref="FileRepo.SetBackupPolicyAsync"/> and
/// <see cref="FileRepo.RemoveBackupPolicyAsync"/>).
/// </summary>
public sealed class BackupPolicyChangeResult
{
    internal static readonly BackupPolicyChangeResult Unchanged = new(changed: false, attached: false, targetsAdded: [], targetsRemoved: [], chainsLeftOpen: []);

    internal BackupPolicyChangeResult(
        bool changed, bool attached, IReadOnlyList<string> targetsAdded, IReadOnlyList<string> targetsRemoved,
        IReadOnlyList<BackupChainLeftOpen> chainsLeftOpen)
    {
        Changed = changed;
        Attached = attached;
        TargetsAdded = targetsAdded;
        TargetsRemoved = targetsRemoved;
        ChainsLeftOpen = chainsLeftOpen;
    }

    /// <summary>
    /// Gets a value indicating whether the call changed the policy. It is <see langword="false"/> for a policy that is equal to the one attached, and for the
    /// removal of a policy from a repository that has none.
    /// </summary>
    public bool Changed { get; }

    /// <summary>
    /// Gets a value indicating whether the call attached the policy to a repository that had none.
    /// </summary>
    public bool Attached { get; }

    /// <summary>
    /// Gets the IDs of the targets that the policy names and the one before it did not, ordered by ID. At an attach these are all its targets. Each of them
    /// starts a chain of its own. A target whose content has changed is among these and among <see cref="TargetsRemoved"/>.
    /// </summary>
    public IReadOnlyList<string> TargetsAdded { get; }

    /// <summary>
    /// Gets the IDs of the targets that the policy no longer names, or names with other content, ordered by ID. Empty if there are none.
    /// </summary>
    /// <remarks>
    /// A call that removes the policy names all targets that the policy had. If it only finished a removal that had been interrupted, it does not know them any
    /// more and names none.
    /// </remarks>
    public IReadOnlyList<string> TargetsRemoved { get; }

    /// <summary>
    /// Gets the chains that get no more backups and that the call did not close. Empty if there are none.
    /// </summary>
    /// <remarks>
    /// A call that changes or removes a policy tries to close such chains, and the instance tries those that it could not close again at each later housekeeping
    /// run (see <see cref="FileRepo.BackupChainsToClose"/>). A call that attaches a policy closes none and only names them here, those that an attach before it found
    /// and that failed included. One whose
    /// <see cref="BackupChainLeftOpen.ChainId"/> is <see langword="null"/> is not known to the instance, which does not try it again.
    /// </remarks>
    public IReadOnlyList<BackupChainLeftOpen> ChainsLeftOpen { get; }
}
