namespace FulcrumFS.Backup;

/// <summary>
/// The <c>chain.info</c> of a chain that a writer is open on: what it holds, as the writer last read or wrote it, and its replacement (the plan's 10.1 and
/// 10.2).
/// </summary>
/// <remarks>
/// It is read after the lease was taken and replaced on the condition of the tag of that reading, so nothing that somebody else has written is overwritten.
/// </remarks>
internal sealed class BackupChainInfoObject
{
    private readonly BackupChainWriter _writer;
    private readonly BackupChainAddress _address;
    private string _tag;

    private BackupChainInfoObject(BackupChainWriter writer, BackupChainAddress address, BackupChainInfoFile file, string tag)
    {
        _writer = writer;
        _address = address;
        _tag = tag;
        File = file;
    }

    /// <summary>
    /// Gets what the object holds.
    /// </summary>
    public BackupChainInfoFile File { get; private set; }

    /// <summary>
    /// Reads the object through the writer of the chain, to replace it. Returns <see langword="null"/> if it is not there.
    /// </summary>
    /// <exception cref="BackupTargetStoppedException">The object cannot be read as what it is, is that of another chain, or a newer version of the library
    /// wrote it.</exception>
    /// <exception cref="BackupTargetException">The object could not be read.</exception>
    public static async ValueTask<BackupChainInfoObject?> TryOpenAsync(BackupChainWriter writer, BackupChainAddress address, CancellationToken cancellationToken)
    {
        try
        {
            return await BackupChainInfoReader.TryReadAsync(writer, address, cancellationToken).ConfigureAwait(false) is { } read
                ? new BackupChainInfoObject(writer, address, read.File, read.Tag)
                : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            throw new BackupTargetStoppedException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Replaces the object, under a new write ID, and makes everything that the writer has put and deleted before durable first.
    /// </summary>
    /// <exception cref="BackupTargetException">The object could not be replaced. With <see cref="BackupTargetErrorKind.Conflict"/> somebody else has written it,
    /// and nothing more may be done with the chain.</exception>
    public async ValueTask CommitAsync(BackupChainInfoFile file, CancellationToken cancellationToken)
    {
        var writeId = Guid.NewGuid();
        var content = BackupContent.FromBytes(file.GetContent(writeId));

        try
        {
            _tag = await _writer.CommitOrRepeatAsync(BackupChainLayout.ChainInfoFileKey, content, BackupCondition.MustMatch(_tag), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
        {
            // The write ID says whether it was this commit, whose first answer was lost.
            if (await TryOpenAsync(_writer, _address, cancellationToken).ConfigureAwait(false) is not { } there || there.File.WriteId != writeId)
                throw;

            _tag = there._tag;
        }

        File = file with { WriteId = writeId };
    }
}
