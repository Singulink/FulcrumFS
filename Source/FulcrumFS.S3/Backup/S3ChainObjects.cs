using System.Runtime.CompilerServices;

namespace FulcrumFS.Backup;

/// <summary>
/// Reads the objects of one chain, for its readers and its writer alike.
/// </summary>
/// <param name="store">The bucket.</param>
/// <param name="prefix">The key of the chain in the bucket, with a <c>/</c> at its end.</param>
/// <param name="user">On whose behalf the requests are sent.</param>
internal sealed class S3ChainObjects(S3BackupStore store, string prefix, S3ChainUser user)
{
    /// <summary>
    /// The key of the object that holds the lease of the chain. It is no key of the contract, so nothing shows it.
    /// </summary>
    public const string LeaseKey = "lease";

    /// <summary>
    /// Gets the key of an object in the bucket.
    /// </summary>
    public string GetObjectKey(string key) => prefix + key;

    /// <inheritdoc cref="BackupChainReader.TryGetInfoAsync"/>
    public async Task<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
    {
        user.ThrowIfNotUsable();

        if (!BackupChainLayout.IsKey(key))
            return null;

        var head = await store.TryGetHeadAsync(user, prefix + key, cancellationToken).ConfigureAwait(false);
        return head is null ? null : new(key, head.Length, head.Tag, head.Crc32C);
    }

    /// <inheritdoc cref="BackupChainReader.OpenReadAsync"/>
    public async Task<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        user.ThrowIfNotUsable();

        if (!BackupChainLayout.IsKey(key))
            throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"There is no object '{key}'.");

        return await store.OpenReadAsync(user, prefix + key, key, offset, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="BackupChainReader.ListAsync"/>
    /// <remarks>
    /// The service gives the order, which is that of the UTF-8 bytes of the keys. The tags are left out, since a service can give another one here than for
    /// the object itself.
    /// </remarks>
    public async IAsyncEnumerable<BackupObjectInfo> ListAsync(string keyPrefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? continuationToken = null;

        do
        {
            var page = await store.ListPageAsync(user, prefix + keyPrefix, null, continuationToken, cancellationToken).ConfigureAwait(false);

            foreach (var item in page.Objects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                user.ThrowIfNotUsable();
                string key = item.Key[prefix.Length..];

                if (BackupChainLayout.IsKey(key))
                    yield return new BackupObjectInfo(key, item.Size.GetValueOrDefault(), null, null);
            }

            continuationToken = page.ContinuationToken;
        }
        while (continuationToken is not null);
    }

    /// <summary>
    /// Deletes everything that the chain holds but <c>chain.info</c> and the lease, whether or not it has a key of the contract.
    /// </summary>
    /// <param name="noteDeleted">Called with the number of the objects that have been deleted so far, once there are any.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <exception cref="BackupTargetException">An object could not be deleted, or a request failed.</exception>
    public async Task DeleteContentAsync(Action<int> noteDeleted, CancellationToken cancellationToken)
    {
        string? continuationToken = null;
        int deletedCount = 0;

        do
        {
            var page = await store.ListPageAsync(user, prefix, null, continuationToken, cancellationToken).ConfigureAwait(false);

            string[] objectKeys = [.. page.Objects.Select(o => o.Key).Where(k => k[prefix.Length..] is not (BackupChainLayout.ChainInfoFileKey or LeaseKey))];

            if (objectKeys.Length > 0)
            {
                var failures = await store.DeleteAsync(user, objectKeys, cancellationToken).ConfigureAwait(false);
                deletedCount += objectKeys.Length - failures.Count;

                if (deletedCount > 0)
                    noteDeleted(deletedCount);

                if (failures.Count > 0)
                    throw failures[0].Exception;
            }

            continuationToken = page.ContinuationToken;
        }
        while (continuationToken is not null);
    }
}
