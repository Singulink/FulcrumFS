namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that is thrown when an add operation targets a variant ID that still has pending retirement state on disk from a prior
/// <see cref="IFileRepo.DeleteVariantsAsync(FileId, ReadOnlySpan{string}, CancellationToken)"/> call that has not yet completed physical cleanup.
/// </summary>
/// <remarks>
/// <para>
/// This exception signals a <em>state conflict</em>, not a missing file: the retired variant's data file, alias marker, or delete marker still lingers in the
/// repository directory and the slot cannot accept a new add until the residue is gone. The repository's housekeeping removes it, unless an alias of
/// another variant still resolves to the retired variant's content: the content stays for as long as such an alias names it, until that variant is
/// retired too, and the message names those variants. Once the residue is gone the same variant ID becomes addable again.</para>
/// <para>
/// In normal use callers should treat a retired variant ID as permanently gone; <see cref="IFileRepo.DeleteVariantsAsync(FileId, ReadOnlySpan{string}, CancellationToken)"/>
/// is intended for permanent retirement and downstream consumers (for example clients and caches that keep a variant's content by its ID) typically
/// depend on stable variant identity. Reusing a retired ID is supported but is an advanced scenario (for example, regenerating variants after a deployment that produced
/// corrupt output) and must be done with awareness that consumers may briefly observe missing variants and will observe different content once the new
/// variant is added. The normal way to update a variant is to add a new variant under a new ID, transition consumers to the new ID, and then retire the old
/// one.</para>
/// </remarks>
public class RepoVariantPendingCleanupException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoVariantPendingCleanupException"/> class with a specified message.
    /// </summary>
    public RepoVariantPendingCleanupException(string message) : base(message) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoVariantPendingCleanupException"/> class with a specified message and an inner exception.
    /// </summary>
    public RepoVariantPendingCleanupException(string message, Exception? innerException) : base(message, innerException) { }
}
