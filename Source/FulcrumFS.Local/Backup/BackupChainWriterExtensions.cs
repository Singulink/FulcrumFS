using System.Runtime.CompilerServices;

namespace FulcrumFS.Backup;

/// <summary>
/// The calls of a <see cref="BackupChainWriter"/> as the work on a target makes them.
/// </summary>
internal static class BackupChainWriterExtensions
{
    private const int MaxKeysPerDeletion = 1000;

    /// <summary>
    /// Puts an object, and puts it once more if it arrived with another length or checksum (<see cref="BackupTargetErrorKind.Mismatch"/>).
    /// </summary>
    public static async ValueTask PutOrRepeatAsync(this BackupChainWriter writer, string key, BackupContent content, CancellationToken cancellationToken)
    {
        try
        {
            await writer.PutAsync(key, content, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Mismatch)
        {
            await writer.PutAsync(key, content, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Commits an object, and commits it once more if it arrived with another length or checksum (<see cref="BackupTargetErrorKind.Mismatch"/>).
    /// </summary>
    /// <returns>The tag of the object.</returns>
    public static async ValueTask<string> CommitOrRepeatAsync(
        this BackupChainWriter writer, string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
    {
        try
        {
            return await writer.CommitAsync(key, content, condition, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Mismatch)
        {
            return await writer.CommitAsync(key, content, condition, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes objects, as many in one call as every target takes. A key that could not be deleted is a failure.
    /// </summary>
    /// <exception cref="BackupTargetException">A call failed, or a key could not be deleted.</exception>
    public static async ValueTask DeleteAllAsync(this BackupChainWriter writer, IEnumerable<string> keys, CancellationToken cancellationToken)
    {
        await foreach (var failures in writer.TryDeleteAllAsync(keys, cancellationToken).ConfigureAwait(false))
        {
            if (failures.Count > 0)
            {
                var first = failures[0].Exception;
                throw new BackupTargetException(first.Kind, $"'{failures[0].Key}' could not be deleted from the chain. {first.Message}", first);
            }
        }
    }

    /// <summary>
    /// Deletes objects as <see cref="DeleteAllAsync"/> does, and goes on where a key could not be deleted.
    /// </summary>
    /// <returns>The keys that failed, for each call that was made. It has to be read to its end for all keys to be deleted.</returns>
    /// <exception cref="BackupTargetException">A call failed as a whole.</exception>
    public static async IAsyncEnumerable<IReadOnlyList<BackupDeleteFailure>> TryDeleteAllAsync(
        this BackupChainWriter writer, IEnumerable<string> keys, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (string[] chunk in keys.Chunk(MaxKeysPerDeletion))
            yield return await writer.DeleteAsync(chunk, cancellationToken).ConfigureAwait(false);
    }
}
