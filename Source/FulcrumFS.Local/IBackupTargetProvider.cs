namespace FulcrumFS;

/// <summary>
/// Provides the backup targets that the backup policies of repositories name.
/// </summary>
/// <remarks>
/// <para>
/// A repository stores the IDs of its targets, and never where a target is or what opens it. An instance asks its provider for a target each time it needs
/// one, so a location or a credential can change without reopening the repository.</para>
/// <para>
/// The calls are made in the background as well as from the calls of the application, and several can be under way at the same time. The provider must
/// observe the cancellation token it is given. No lock of the repository is held while it is called.</para>
/// <para>
/// A call that sets the backup policy does not wait for a request that it has cancelled. An application that makes the call again while an earlier request
/// still hangs gets a second request beside the first, though one call never makes two at the same time. A provider that blocks its thread holds one thread
/// of the thread pool for each.</para>
/// <para>
/// <see cref="BackupTargetProvider"/> creates providers from a delegate or from a fixed set of targets.</para>
/// </remarks>
public interface IBackupTargetProvider
{
    /// <summary>
    /// Gets the target with the requested ID for the repository that asks.
    /// </summary>
    /// <param name="request">The ID of the target and that of the repository.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The target, or <see langword="null"/> for an ID that the provider does not know. The caller does not dispose the target, and the provider can
    /// return the same one again.</returns>
    /// <remarks>
    /// The provider does not have to look whether the target can be reached. A target that it knows and cannot create at the moment is a failure, for which it
    /// throws, and not an ID that it does not know.
    /// </remarks>
    ValueTask<BackupTarget?> GetTargetAsync(BackupTargetRequest request, CancellationToken cancellationToken);
}
