using System.Runtime.CompilerServices;
using FulcrumFS.Backup;

namespace FulcrumFS;

// How a call ends through which an EndingBackupTarget ends.
internal enum BackupCallEnd
{
    // It is not carried out.
    Before,

    // It is carried out, and its answer is lost.
    After,

    // The process ends before it.
    Process,
}

// A target over any other, whose writer ends at one of its calls.
internal sealed class EndingBackupTarget(BackupTargetTestHost host) : BackupTarget
{
    // The calls through a writer so far.
    public int Calls { get; set; }

    // The number of the call that ends it, or 0 for none.
    public int EndAt { get; set; }

    public BackupCallEnd How { get; set; }

    internal override bool TrimsItself => false;

    internal override IAsyncEnumerable<BackupChainAddress> ListChainsAsync(Guid? repositoryId, CancellationToken cancellationToken)
    {
        return host.GetTarget().ListChainsAsync(repositoryId, cancellationToken);
    }

    internal override ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken)
    {
        return host.GetTarget().OpenReaderAsync(chain, cancellationToken);
    }

    internal override async ValueTask<BackupChainWriter> OpenWriterAsync(
        BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
    {
        return new Writer(this, chain, await host.GetTarget().OpenWriterAsync(chain, mode, cancellationToken));
    }

    private sealed class Writer(EndingBackupTarget target, BackupChainAddress chain, BackupChainWriter inner) : BackupChainWriter
    {
        private bool _hasProcessEnded;

        public override CancellationToken LeaseLost => inner.LeaseLost;

        private async ValueTask<T> CallAsync<T>(Func<ValueTask<T>> call)
        {
            if (_hasProcessEnded)
                throw Gone();

            bool ends = ++target.Calls == target.EndAt;

            if (ends && target.How is BackupCallEnd.Before)
                throw Gone();

            if (ends && target.How is BackupCallEnd.Process)
            {
                _hasProcessEnded = true;
                await target.InterruptAsync(chain, inner);
                throw Gone();
            }

            var result = await call();

            if (!ends)
                return result;

            // Nobody gets the stream that was opened.
            if (result is IAsyncDisposable disposable)
                await disposable.DisposeAsync();

            throw Gone();
        }

        private static BackupTargetException Gone() => new(BackupTargetErrorKind.Unreachable, "The connection is gone.");

        public override ValueTask<string> CommitAsync(
            string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
        {
            return CallAsync(() => inner.CommitAsync(key, content, condition, cancellationToken));
        }

        public override ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
        {
            return CallAsync(() => inner.TryGetInfoAsync(key, cancellationToken));
        }

        public override async IAsyncEnumerable<BackupObjectInfo> ListAsync(
            string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await CallAsync(() => new ValueTask<bool>(true));

            await foreach (var info in inner.ListAsync(prefix, cancellationToken))
                yield return info;
        }

        public override ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
        {
            return CallAsync(() => inner.OpenReadAsync(key, offset, cancellationToken));
        }

        public override async ValueTask PutAsync(string key, BackupContent content, CancellationToken cancellationToken)
        {
            await CallAsync(async () =>
            {
                await inner.PutAsync(key, content, cancellationToken);
                return true;
            });
        }

        public override async ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            await CallAsync(async () =>
            {
                await inner.FlushAsync(cancellationToken);
                return true;
            });
        }

        public override ValueTask<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            return CallAsync(() => inner.DeleteAsync(keys, cancellationToken));
        }

        public override async ValueTask DeleteChainAsync(CancellationToken cancellationToken)
        {
            await CallAsync(async () =>
            {
                await inner.DeleteChainAsync(cancellationToken);
                return true;
            });
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer) => host.InterruptAsync(chain, writer);
}
