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
    /// Called when a request that puts or deletes an object ended with no answer. The service may have carried it out or not, and may still do so.
    /// </summary>
    public abstract void NoteUnansweredWrite();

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
/// One put of an object, whatever number of requests and attempts it takes.
/// </summary>
/// <param name="user">On whose behalf the object is put.</param>
/// <param name="objectKey">The key of the object in the bucket.</param>
internal sealed class S3Write(S3ChainUser user, string objectKey) : S3ChainUser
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
    /// Gets a random value that the object gets as metadata, by which a put whose answer was lost knows its own object.
    /// </summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Gets a value indicating whether a request that could have put the object was not answered.
    /// </summary>
    public bool HasUnansweredRequest { get; private set; }

    /// <inheritdoc/>
    public override void ThrowIfNotUsable() => user.ThrowIfNotUsable();

    /// <inheritdoc/>
    public override void NoteUnansweredWrite()
    {
        HasUnansweredRequest = true;
        user.NoteUnansweredWrite();
    }
}
