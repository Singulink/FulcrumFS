namespace FulcrumFS;

/// <content>
/// Adding, replacing and retiring variants.
/// </content>
public sealed partial class FileRepo
{
    // The variant operations below hand their work to _variants (see RepoVariants), which checks for a disposed instance in the asynchronous part of its
    // work, makes sure of the lock before it reads the group, and raises what is queued and its own corruption at its end, on every path. So they call
    // none of ThrowIfDisposed, EnsureOpenAsync and EndOperation. A read-only instance refuses each before anything else (see RefuseIfReadOnly), through
    // a task that its token does not cancel.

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
        if (RefuseIfReadOnly() is { } refusal)
            return RefusedWithProgress<IReadOnlyList<RepoFileInfo>>(refusal);

        return Variants.AddAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken);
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
        if (RefuseIfReadOnly() is { } refusal)
            return RefusedWithProgress<IReadOnlyList<RepoFileInfo>?>(refusal);

        return Variants.TryAddAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken);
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
        // Refused even where every variant exists: a get-or-add is a write, whatever it finds.
        if (RefuseIfReadOnly() is { } refusal)
            return RefusedWithProgress<IReadOnlyList<RepoFileInfo>>(refusal);

        return Variants.GetOrAddAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken);
    }

    /// <inheritdoc cref="IFileRepo.ReplaceVariantAsync(FileId, string, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> ReplaceVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return ReplaceVariantAsync(fileId, variantId, sourceVariantId: null, pipeline, cancellationToken);
    }

    /// <inheritdoc cref="IFileRepo.ReplaceVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> ReplaceVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return RefusedWithProgress<IReadOnlyList<RepoFileInfo>>(refusal);

        return Variants.ReplaceAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<string>> DeleteVariantsAsync(
        FileId fileId, ReadOnlySpan<string> variantIds, CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return ValueTask.FromException<IReadOnlyList<string>>(refusal);

        // A span cannot cross an await, so the IDs are copied before the asynchronous part.
        return Variants.RetireAsync(fileId, variantIds.ToArray(), cancellationToken);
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

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> IFileRepo.ReplaceVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(ReplaceVariantAsync(fileId, variantId, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IReadOnlyList<IRepoFile>> IFileRepo.ReplaceVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IReadOnlyList<IRepoFile>>.Upcast(ReplaceVariantAsync(fileId, variantId, sourceVariantId, pipeline, cancellationToken));
    }
}
