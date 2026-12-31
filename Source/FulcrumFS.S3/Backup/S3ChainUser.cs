namespace FulcrumFS.Backup;

/// <summary>
/// On whose behalf an <see cref="S3BackupStore"/> sends its requests: whether it may still send one, and who has to know that one was not answered.
/// </summary>
internal abstract class S3ChainUser
{
    /// <summary>
    /// Gets the user that can always send requests and does not have to know anything about them.
    /// </summary>
    public static S3ChainUser Anyone { get; } = new AnyUser();

    /// <summary>
    /// Throws if no request may be sent any more. It is called before each attempt, so a writer whose lease has ended sends nothing.
    /// </summary>
    public abstract void ThrowIfNotUsable();

    /// <summary>
    /// Called right before each request that deletes objects. It returns once the service has confirmed that the lease is still held, and throws if it is not or
    /// if that could not be found out.
    /// </summary>
    public virtual Task ConfirmAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Called when a request that puts or deletes an object ended with no answer. The service may have carried it out or not, and may still do so.
    /// </summary>
    public abstract void NoteUnansweredWrite();

    /// <summary>
    /// Called when an upload whose completion was not answered could not be aborted, so that the service may still complete it, however long after that.
    /// </summary>
    public virtual void NoteOpenUpload()
    {
    }

    private sealed class AnyUser : S3ChainUser
    {
        public override void ThrowIfNotUsable()
        {
        }

        public override void NoteUnansweredWrite()
        {
        }
    }
}

/// <summary>
/// One call that writes or deletes, whatever number of requests and attempts it takes. It knows whether one of them was not answered, since the failure of a later
/// one does not say then that nothing was changed.
/// </summary>
/// <param name="user">On whose behalf the call is made.</param>
internal class S3Call(S3ChainUser user) : S3ChainUser
{
    /// <summary>
    /// Gets a value indicating whether a request that could have changed something was not answered.
    /// </summary>
    public bool HasUnansweredRequest { get; private set; }

    /// <inheritdoc/>
    public override void ThrowIfNotUsable() => user.ThrowIfNotUsable();

    /// <inheritdoc/>
    public override Task ConfirmAsync(CancellationToken cancellationToken) => user.ConfirmAsync(cancellationToken);

    /// <inheritdoc/>
    public override void NoteUnansweredWrite()
    {
        HasUnansweredRequest = true;
        user.NoteUnansweredWrite();
    }

    /// <inheritdoc/>
    public override void NoteOpenUpload() => user.NoteOpenUpload();
}

/// <summary>
/// One put of an object.
/// </summary>
/// <param name="user">On whose behalf the object is put.</param>
/// <param name="objectKey">The key of the object in the bucket.</param>
internal sealed class S3Write(S3ChainUser user, string objectKey) : S3Call(user)
{
    /// <summary>
    /// Gets the key of the object in the bucket.
    /// </summary>
    public string ObjectKey => objectKey;

    /// <summary>
    /// Gets the condition under which the object is put.
    /// </summary>
    public BackupCondition Condition { get; init; }

    /// <summary>
    /// Gets a value indicating whether the write waits for its turn (see <see cref="S3WritePacer"/>).
    /// </summary>
    public bool IsPaced { get; init; }

    /// <summary>
    /// Gets a value indicating whether the object is put with a multipart upload even if one request would do.
    /// </summary>
    public bool IsInParts { get; init; }

    /// <summary>
    /// Gets how long each request may take, or <see langword="null"/> for the time that a request of its kind has.
    /// </summary>
    public TimeSpan? RequestTimeout { get; init; }

    /// <summary>
    /// Gets a random value that the object gets as metadata, by which a put whose answer was lost knows its own object.
    /// </summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");
}
