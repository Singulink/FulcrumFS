using System.Runtime.CompilerServices;

namespace FulcrumFS.Backup;

/// <summary>
/// Reads a chain on a file-system target (see <see cref="FileSystemBackupChain"/>), without its lease. It holds nothing open but the content that is being
/// read.
/// </summary>
internal sealed class FileSystemBackupReader(FileSystemBackupChain chain) : BackupChainReader
{
    private volatile bool _isDisposed;

    /// <inheritdoc/>
    public override ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        return chain.TryGetInfoAsync(key, cancellationToken);
    }

    /// <inheritdoc/>
    public override async IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var info in chain.List(prefix))
        {
            yield return info;

            ObjectDisposedException.ThrowIf(_isDisposed, this);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <inheritdoc/>
    public override ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        return chain.OpenReadAsync(key, offset, cancellationToken);
    }

    /// <inheritdoc/>
    public override ValueTask DisposeAsync()
    {
        _isDisposed = true;
        return default;
    }
}
