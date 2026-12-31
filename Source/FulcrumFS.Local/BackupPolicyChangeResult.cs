namespace FulcrumFS;

/// <summary>
/// Describes what a call that sets the backup policy of a repository did (see <see cref="FileRepo.SetBackupPolicyAsync"/>).
/// </summary>
public sealed class BackupPolicyChangeResult
{
    internal static readonly BackupPolicyChangeResult Unchanged = new(changed: false, attached: false, targetsAdded: [], chainsLeftOpen: []);

    // SEAM (the plan's 9.1, phase 3): the removal of a target fills TargetsRemoved, and it and the detach add to ChainsLeftOpen.
    internal BackupPolicyChangeResult(
        bool changed, bool attached, IReadOnlyList<string> targetsAdded, IReadOnlyList<BackupChainLeftOpen> chainsLeftOpen)
    {
        Changed = changed;
        Attached = attached;
        TargetsAdded = targetsAdded;
        ChainsLeftOpen = chainsLeftOpen;
    }

    /// <summary>
    /// Gets a value indicating whether the call changed the policy. It is <see langword="false"/> for a policy that is equal to the one attached.
    /// </summary>
    public bool Changed { get; }

    /// <summary>
    /// Gets a value indicating whether the call attached the policy to a repository that had none.
    /// </summary>
    public bool Attached { get; }

    /// <summary>
    /// Gets the IDs of the targets that the policy names and the one before it did not, ordered by ID. At an attach these are all its targets. Each of them
    /// starts a chain of its own.
    /// </summary>
    public IReadOnlyList<string> TargetsAdded { get; }

    /// <summary>
    /// Gets the IDs of the targets that the policy no longer names, ordered by ID. Empty if there are none.
    /// </summary>
    public IReadOnlyList<string> TargetsRemoved { get; } = [];

    /// <summary>
    /// Gets the chains that get no more backups and that the call did not close. Empty if there are none.
    /// </summary>
    /// <remarks>
    /// A call that changes a policy tries to close such chains, and the instance tries those that it could not close again at each later housekeeping run (see
    /// <see cref="FileRepo.BackupChainsToClose"/>). A call that attaches a policy closes none and only names them here, those that an attach before it found
    /// and that failed included.
    /// </remarks>
    public IReadOnlyList<BackupChainLeftOpen> ChainsLeftOpen { get; }
}
