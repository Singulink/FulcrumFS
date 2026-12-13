namespace FulcrumFS;

/// <content>
/// Fetching files and variants, and opening their content.
/// </content>
public sealed partial class FileRepo
{
    // Each fetch below is the pattern that EndOperation shows: the disposed check, the implicit open, the read through the reader of the groups (see
    // RepoFileFetch, which needs no lock), and the end of the operation with the damage that the read found, each once: in the catch with isFailing set,
    // and after the try otherwise, never inside it, where a handler's exception would make it run twice. A variant ID is checked before the open, so that
    // an argument that is not valid takes no lock. An open that has opened its stream and then throws a handler's exception disposes the stream first.

    /// <inheritdoc cref="IReadOnlyFileRepo.GetAsync(FileId, CancellationToken)"/>
    public async ValueTask<RepoFileInfo> GetAsync(FileId fileId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var found = new List<RepoGroupDamage>();
        RepoFileInfo file;

        try
        {
            await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            file = RepoFileFetch.GetMain(_reader, fileId, found);
        }
        catch (Exception ex)
        {
            EndOperation(found, isFailing: true);
            ThrowIfReadOnlyRepositoryGone(ex);
            throw;
        }

        EndOperation(found);
        return file;
    }

    /// <inheritdoc cref="IReadOnlyFileRepo.GetGroupAsync(FileId, CancellationToken)"/>
    public async ValueTask<RepoFileGroupInfo> GetGroupAsync(FileId fileId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var found = new List<RepoGroupDamage>();
        RepoFileGroupInfo group;

        try
        {
            await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            group = RepoFileFetch.GetGroup(_reader, fileId, found);
        }
        catch (Exception ex)
        {
            EndOperation(found, isFailing: true);
            ThrowIfReadOnlyRepositoryGone(ex);
            throw;
        }

        EndOperation(found);
        return group;
    }

    /// <inheritdoc cref="IReadOnlyFileRepo.GetVariantAsync(FileId, string, CancellationToken)"/>
    public async ValueTask<RepoFileInfo> GetVariantAsync(FileId fileId, string variantId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        variantId = Utilities.VariantId.Normalize(variantId);

        var found = new List<RepoGroupDamage>();
        RepoFileInfo file;

        try
        {
            await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            file = RepoFileFetch.GetVariant(_reader, fileId, variantId, found);
        }
        catch (Exception ex)
        {
            EndOperation(found, isFailing: true);
            ThrowIfReadOnlyRepositoryGone(ex);
            throw;
        }

        EndOperation(found);
        return file;
    }

    /// <inheritdoc cref="IReadOnlyFileRepo.OpenAsync(FileId, FileAccessPattern, CancellationToken)"/>
    public async ValueTask<FileStream> OpenAsync(FileId fileId, FileAccessPattern accessPattern, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var found = new List<RepoGroupDamage>();
        FileStream stream;

        try
        {
            await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            stream = RepoFileFetch.OpenMain(_reader, fileId, accessPattern, found);
        }
        catch (Exception ex)
        {
            EndOperation(found, isFailing: true);
            ThrowIfReadOnlyRepositoryGone(ex);
            throw;
        }

        await EndOpenAsync(stream, found).ConfigureAwait(false);
        return stream;
    }

    /// <inheritdoc cref="IReadOnlyFileRepo.OpenVariantAsync(FileId, string, FileAccessPattern, CancellationToken)"/>
    public async ValueTask<FileStream> OpenVariantAsync(
        FileId fileId, string variantId, FileAccessPattern accessPattern, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        variantId = Utilities.VariantId.Normalize(variantId);

        var found = new List<RepoGroupDamage>();
        FileStream stream;

        try
        {
            await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            stream = RepoFileFetch.OpenVariant(_reader, fileId, variantId, accessPattern, found);
        }
        catch (Exception ex)
        {
            EndOperation(found, isFailing: true);
            ThrowIfReadOnlyRepositoryGone(ex);
            throw;
        }

        await EndOpenAsync(stream, found).ConfigureAwait(false);
        return stream;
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

    // The end of an open that has opened its stream. A handler's exception that comes out of it comes out of the open, and the stream is disposed first:
    // the caller never gets it.
    private async ValueTask EndOpenAsync(FileStream stream, List<RepoGroupDamage> found)
    {
        try
        {
            EndOperation(found);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
