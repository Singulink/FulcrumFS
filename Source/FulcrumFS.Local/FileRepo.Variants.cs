namespace FulcrumFS;

/// <content>
/// Adding and retiring variants.
/// </content>
public sealed partial class FileRepo
{
    // SEAM (slice A4.7): the variant operations below are built over _variants (see RepoVariants), which opens the repository and raises what is queued
    // and its own corruption by itself, so they call neither EnsureOpenAsync nor EndOperation; only ThrowIfDisposed first. ReplaceVariantAsync is phase 2.

    /// <inheritdoc cref="IFileRepo.AddVariantAsync(FileId, string, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> AddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return AddVariantAsync(fileId, variantId, sourceVariantId: null, pipeline, cancellationToken);
    }

    /// <inheritdoc cref="IFileRepo.AddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> AddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc cref="IFileRepo.TryAddVariantAsync(FileId, string, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>?> TryAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return TryAddVariantAsync(fileId, variantId, sourceVariantId: null, pipeline, cancellationToken);
    }

    /// <inheritdoc cref="IFileRepo.TryAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>?> TryAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc cref="IFileRepo.GetOrAddVariantAsync(FileId, string, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return GetOrAddVariantAsync(fileId, variantId, sourceVariantId: null, pipeline, cancellationToken);
    }

    /// <inheritdoc cref="IFileRepo.GetOrAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<string>> DeleteVariantsAsync(
        FileId fileId, ReadOnlySpan<string> variantIds, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> IFileRepo.AddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(AddVariantAsync(fileId, variantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> IFileRepo.AddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(AddVariantAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>?> IFileRepo.TryAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>?>.Upcast(TryAddVariantAsync(fileId, variantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>?> IFileRepo.TryAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>?>.Upcast(TryAddVariantAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> IFileRepo.GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(GetOrAddVariantAsync(fileId, variantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> IFileRepo.GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(GetOrAddVariantAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken));
    }
}
