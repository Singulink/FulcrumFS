namespace FulcrumFS;

/// <content>
/// Fetching files and variants, and opening their content.
/// </content>
public sealed partial class FileRepo
{
    // SEAM (slice A4.7): each fetch below reads through _reader (see RepoGroupReader) in the pattern that EndOperation shows: ThrowIfDisposed, then
    // EnsureOpenAsync, then the read, and EndOperation with the damage that the read found, in a catch with isFailing set and after the read otherwise.

    /// <inheritdoc cref="IReadOnlyFileRepo.GetAsync(FileId, CancellationToken)"/>
    public ValueTask<RepoFileInfo> GetAsync(FileId fileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc cref="IReadOnlyFileRepo.GetGroupAsync(FileId, CancellationToken)"/>
    public ValueTask<RepoFileGroupInfo> GetGroupAsync(FileId fileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc cref="IReadOnlyFileRepo.GetVariantAsync(FileId, string, CancellationToken)"/>
    public ValueTask<RepoFileInfo> GetVariantAsync(FileId fileId, string variantId, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc cref="IReadOnlyFileRepo.OpenAsync(FileId, FileAccessPattern, CancellationToken)"/>
    public ValueTask<FileStream> OpenAsync(FileId fileId, FileAccessPattern accessPattern, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc cref="IReadOnlyFileRepo.OpenVariantAsync(FileId, string, FileAccessPattern, CancellationToken)"/>
    public ValueTask<FileStream> OpenVariantAsync(
        FileId fileId, string variantId, FileAccessPattern accessPattern, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc/>
    async ValueTask<IRepoFile> IReadOnlyFileRepo.GetAsync(FileId fileId, CancellationToken cancellationToken) =>
        await GetAsync(fileId, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<IRepoFileGroup> IReadOnlyFileRepo.GetGroupAsync(FileId fileId, CancellationToken cancellationToken) =>
        await GetGroupAsync(fileId, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<IRepoFile> IReadOnlyFileRepo.GetVariantAsync(FileId fileId, string variantId, CancellationToken cancellationToken) =>
        await GetVariantAsync(fileId, variantId, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<Stream> IReadOnlyFileRepo.OpenAsync(FileId fileId, FileAccessPattern accessPattern, CancellationToken cancellationToken) =>
        await OpenAsync(fileId, accessPattern, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<Stream> IReadOnlyFileRepo.OpenVariantAsync(
        FileId fileId, string variantId, FileAccessPattern accessPattern, CancellationToken cancellationToken)
    {
        return await OpenVariantAsync(fileId, variantId, accessPattern, cancellationToken).ConfigureAwait(false);
    }
}
