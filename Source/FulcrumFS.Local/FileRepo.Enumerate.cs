namespace FulcrumFS;

/// <content>
/// Enumerating the repository.
/// </content>
public sealed partial class FileRepo
{
    /// <inheritdoc/>
    public IAsyncEnumerable<RepoFileEntry> EnumerateFilesAsync(CancellationToken cancellationToken = default)
    {
        // SEAM (slice A4.8): the flags of each entry come from the journal and the groups (the plan's section 13), read while runs are held off.
        throw new NotImplementedException();
    }
}
