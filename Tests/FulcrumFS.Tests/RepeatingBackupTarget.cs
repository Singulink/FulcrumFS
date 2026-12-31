using FulcrumFS.Backup;

namespace FulcrumFS;

// A target over another one that makes every commit twice, as a target does that repeats a call by itself after its answer was lost: the second one finds the
// object of the first, and that is the answer.
internal sealed class RepeatingBackupTarget(BackupTarget inner) : BackupTarget
{
    // The keys whose commit was answered with a conflict.
    public List<string> Conflicts { get; } = [];

    internal override bool TrimsItself => inner.TrimsItself;

    internal override IAsyncEnumerable<BackupChainAddress> ListChainsAsync(Guid? repositoryId, CancellationToken cancellationToken)
    {
        return inner.ListChainsAsync(repositoryId, cancellationToken);
    }

    internal override ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken)
    {
        return inner.OpenReaderAsync(chain, cancellationToken);
    }

    internal override async ValueTask<BackupChainWriter> OpenWriterAsync(
        BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
    {
        return new Writer(this, await inner.OpenWriterAsync(chain, mode, cancellationToken));
    }

    private sealed class Writer(RepeatingBackupTarget target, BackupChainWriter inner) : BackupChainWriter
    {
        public override CancellationToken LeaseLost => inner.LeaseLost;

        public override async ValueTask<string> CommitAsync(
            string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
        {
            await inner.CommitAsync(key, content, condition, cancellationToken);

            try
            {
                return await inner.CommitAsync(key, content, condition, cancellationToken);
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
            {
                target.Conflicts.Add(key);
                throw;
            }
        }

        public override ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
        {
            return inner.TryGetInfoAsync(key, cancellationToken);
        }

        public override IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, CancellationToken cancellationToken)
        {
            return inner.ListAsync(prefix, cancellationToken);
        }

        public override ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
        {
            return inner.OpenReadAsync(key, offset, cancellationToken);
        }

        public override ValueTask PutAsync(string key, BackupContent content, CancellationToken cancellationToken)
        {
            return inner.PutAsync(key, content, cancellationToken);
        }

        public override ValueTask FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override ValueTask<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            return inner.DeleteAsync(keys, cancellationToken);
        }

        public override ValueTask DeleteChainAsync(CancellationToken cancellationToken) => inner.DeleteChainAsync(cancellationToken);

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
