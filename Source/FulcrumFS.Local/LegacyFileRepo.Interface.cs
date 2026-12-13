namespace FulcrumFS;

/// <content>
/// Contains the explicit implementations of the <see cref="ILegacyFileRepo"/> members whose public counterparts return the narrower local types. Each forwards to the
/// public member and returns the same object.
/// </content>
partial class LegacyFileRepo
{
    /// <inheritdoc/>
    async ValueTask<ILegacyFileRepoTransaction> ILegacyFileRepo.BeginTransactionAsync() => await BeginTransactionAsync().ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<ILegacyFileRepoStagedTransaction> ILegacyFileRepo.BeginStagedTransactionAsync() => await BeginStagedTransactionAsync().ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<IRepoFile> ILegacyFileRepo.GetAsync(FileId fileId) => await GetAsync(fileId).ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<IRepoFileGroup> ILegacyFileRepo.GetGroupAsync(FileId fileId) => await GetGroupAsync(fileId).ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<IRepoFile> ILegacyFileRepo.GetVariantAsync(FileId fileId, string variantId) => await GetVariantAsync(fileId, variantId).ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<Stream> ILegacyFileRepo.OpenAsync(FileId fileId, FileAccessPattern accessPattern) => await OpenAsync(fileId, accessPattern).ConfigureAwait(false);

    /// <inheritdoc/>
    async ValueTask<Stream> ILegacyFileRepo.OpenVariantAsync(FileId fileId, string variantId, FileAccessPattern accessPattern) =>
        await OpenVariantAsync(fileId, variantId, accessPattern).ConfigureAwait(false);

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> ILegacyFileRepo.AddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(AddVariantAsync(fileId, variantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> ILegacyFileRepo.AddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(AddVariantAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>?> ILegacyFileRepo.TryAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>?>.Upcast(TryAddVariantAsync(fileId, variantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>?> ILegacyFileRepo.TryAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>?>.Upcast(TryAddVariantAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> ILegacyFileRepo.GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(GetOrAddVariantAsync(fileId, variantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> ILegacyFileRepo.GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(GetOrAddVariantAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken));
    }
}
