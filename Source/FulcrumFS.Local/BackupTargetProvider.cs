namespace FulcrumFS;

/// <summary>
/// Provides providers of backup targets that are made from a delegate or from a fixed set of targets.
/// </summary>
public static class BackupTargetProvider
{
    /// <summary>
    /// Creates a provider that asks the specified delegate.
    /// </summary>
    /// <param name="getTarget">The delegate, which returns the target with the requested ID, or <see langword="null"/> for an ID it does not know, and
    /// observes the cancellation token (see <see cref="IBackupTargetProvider.GetTargetAsync"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="getTarget"/> is <see langword="null"/>.</exception>
    public static IBackupTargetProvider Create(Func<BackupTargetRequest, CancellationToken, ValueTask<BackupTarget?>> getTarget)
    {
        ArgumentNullException.ThrowIfNull(getTarget);
        return new DelegateProvider(getTarget);
    }

    /// <summary>
    /// Creates a provider of a fixed set of targets, which gives the same targets to every repository that asks.
    /// </summary>
    /// <param name="targets">The targets by their IDs. An ID is valid in any case, as in a <see cref="BackupPolicyTarget"/>. The provider keeps a copy of the
    /// set.</param>
    /// <exception cref="ArgumentNullException"><paramref name="targets"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An ID is not valid, two are the same without regard to case, or a target is <see langword="null"/>.</exception>
    public static IBackupTargetProvider Fixed(IReadOnlyDictionary<string, BackupTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var byId = new Dictionary<string, BackupTarget>(targets.Count, StringComparer.Ordinal);

        foreach (var (givenId, target) in targets)
        {
            string id = BackupTargetId.Normalize(givenId);

            if (target is null)
                throw new ArgumentException($"The backup target with the ID '{id}' is null.", nameof(targets));

            if (!byId.TryAdd(id, target))
                throw new ArgumentException($"Two backup targets have the ID '{id}'.", nameof(targets));
        }

        return new FixedProvider(byId);
    }

    private sealed class DelegateProvider(Func<BackupTargetRequest, CancellationToken, ValueTask<BackupTarget?>> getTarget) : IBackupTargetProvider
    {
        public ValueTask<BackupTarget?> GetTargetAsync(BackupTargetRequest request, CancellationToken cancellationToken)
        {
            return getTarget(request, cancellationToken);
        }
    }

    private sealed class FixedProvider(Dictionary<string, BackupTarget> targets) : IBackupTargetProvider
    {
        public ValueTask<BackupTarget?> GetTargetAsync(BackupTargetRequest request, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(targets.GetValueOrDefault(request.TargetId));
        }
    }
}
