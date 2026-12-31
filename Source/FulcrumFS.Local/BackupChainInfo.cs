namespace FulcrumFS;

/// <summary>
/// Describes a chain of backups on a backup target, as it was when it was looked at (see <see cref="FileRepoBackup.ListChainsAsync"/>).
/// </summary>
/// <remarks>
/// <b>A chain whose description cannot be read is listed as well,</b> with the reason in <see cref="Failure"/>. Only <see cref="RepositoryId"/>,
/// <see cref="ChainId"/> and <see cref="Failure"/> can be used then, and every other property throws an <see cref="InvalidOperationException"/>, so that
/// nothing is taken for something that the chain says.
/// </remarks>
public sealed class BackupChainInfo
{
    private readonly BackupChainInfoFile? _file;

    internal BackupChainInfo(BackupChainInfoFile file)
    {
        Address = new(file.RepositoryId, file.ChainId);
        _file = file;
    }

    internal BackupChainInfo(BackupChainAddress address, Exception failure)
    {
        Address = address;
        Failure = failure;
    }

    /// <summary>
    /// Gets the ID of the repository that the chain belongs to.
    /// </summary>
    public Guid RepositoryId => Address.RepositoryId;

    /// <summary>
    /// Gets the ID of the chain.
    /// </summary>
    public Guid ChainId => Address.ChainId;

    /// <summary>
    /// Gets why the description of the chain could not be read, or <see langword="null"/> if it was read: an <see cref="InvalidDataException"/> if it is
    /// damaged or is that of another chain, a <see cref="NotSupportedException"/> if a newer version of FulcrumFS wrote it, or a
    /// <see cref="BackupTargetException"/> if the target could not give it.
    /// </summary>
    public Exception? Failure { get; }

    /// <summary>
    /// Gets what the chain holds.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public BackupTargetContent Content => File.Content;

    /// <summary>
    /// Gets a value indicating whether the chain is closed: it gets no more backups, and is deleted once it has been closed for its retention.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public bool IsClosed => File.Closing is not null;

    /// <summary>
    /// Gets a value indicating whether the chain is being deleted. Some of what it held may be gone, so it cannot be restored from or opened any more. Only a
    /// closed chain is ever deleted.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public bool IsBeingDeleted => File.IsBeingDeleted;

    /// <summary>
    /// Gets the first run that a restore from the chain can begin at, or <see langword="null"/> while the first full backup has not completed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public long? FirstRestorableRun => File.FirstRestorableRun;

    /// <summary>
    /// Gets the run that the chain is as of, or <see langword="null"/> while the first full backup has not completed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public long? AsOfRun => File.AsOf?.Run;

    /// <summary>
    /// Gets the last run that the chain has been trimmed through, or <see langword="null"/> if nothing was trimmed yet. A restore can only begin after it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public long? TrimmedThroughRun => File.TrimmedThrough?.Run;

    /// <summary>
    /// Gets how long the chain keeps the files that were deleted, as the backup policy had it when it was last written to the chain.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public TimeSpan Retention => File.Retention;

    /// <summary>
    /// Gets what the times of the chain's runs are validated against, as the backup policy had it when it was last written to the chain.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public BackupTimeValidation TimeValidation => File.TimeValidation;

    /// <summary>
    /// Gets how far the system clock may be from the reference time for a time to count as validated, as the backup policy had it when it was last written to
    /// the chain.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public TimeSpan AllowedClockOffset => File.AllowedClockOffset;

    /// <summary>
    /// Gets the sum of the lengths of the files that the chain holds, in bytes.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description of the chain could not be read (see <see cref="Failure"/>).</exception>
    public long Bytes => File.Bytes;

    /// <summary>
    /// Gets which chain of its target it is.
    /// </summary>
    internal BackupChainAddress Address { get; }

    private BackupChainInfoFile File => _file ?? throw new InvalidOperationException(
        $"The description of the backup chain '{Address}' could not be read, so nothing else is known of the chain. {Failure!.Message}", Failure);
}
