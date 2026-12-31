namespace FulcrumFS.Backup;

/// <summary>
/// The content of an object that is being read, with what is known of the object. Disposing it closes the content.
/// </summary>
internal sealed class BackupObjectStream : IAsyncDisposable
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupObjectStream"/> class.
    /// </summary>
    /// <param name="info">The object whose content is read.</param>
    /// <param name="content">The content from the offset that was asked for to the end of the object. A reading that fails because of the target throws a
    /// <see cref="BackupTargetException"/>, and one that ends before the end of the object is such a failure.</param>
    public BackupObjectStream(BackupObjectInfo info, Stream content)
    {
        Info = info;
        Content = content;
    }

    /// <summary>
    /// Gets the object whose content is read. Its length is that of the whole object, whatever the offset.
    /// </summary>
    public BackupObjectInfo Info { get; }

    /// <summary>
    /// Gets the content from the offset that was asked for to the end of the object. It need not be able to seek.
    /// </summary>
    public Stream Content { get; }

    /// <summary>
    /// Closes the content.
    /// </summary>
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}
