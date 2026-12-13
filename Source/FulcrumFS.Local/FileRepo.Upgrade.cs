namespace FulcrumFS;

/// <content>
/// The public side of the upgrade of a repository of format version 1 or 2. The upgrade itself is made by the open (see
/// <see cref="RepoOwner.OpenAsync"/>), whichever operation makes it, because <see cref="FileRepoOptions.ToRepoOwnerOptions"/> allows it.
/// </content>
public sealed partial class FileRepo
{
    // SEAM (slice A4.9): the static DryRunUpgrade(baseDirectory), and the event that reports an upgrade, RepositoryUpgraded, a
    // RepoEventHandler<FileRepo, RepoUpgradeResult>, with an internal getter of its subscribers as the other events have in FileRepo.Events.cs. The
    // owner's events raise it beside their handler property of the same name (see RepoEvents.RepositoryUpgraded and RepoEvents.Repository).
}
