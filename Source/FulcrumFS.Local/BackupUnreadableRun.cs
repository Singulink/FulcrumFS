namespace FulcrumFS;

/// <summary>
/// Names a backup run whose record in a chain cannot be used, with the reason (see <see cref="BackupChainTrimResult.UnreadableRuns"/>).
/// </summary>
public sealed class BackupUnreadableRun
{
    internal BackupUnreadableRun(long run, Exception failure)
    {
        Run = run;
        Failure = failure;
    }

    /// <summary>
    /// Gets the run. Its record is the file in the directory <c>backups</c> of the chain that has this number as its name, in ten digits, and the extension
    /// <c>.manifest</c>.
    /// </summary>
    public long Run { get; }

    /// <summary>
    /// Gets why the record cannot be used. <b>Only an <see cref="InvalidDataException"/> says that it is damaged.</b>
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>An <see cref="InvalidDataException"/>: the record is damaged, or is that of another run or chain. Make the call again first, since a read that
    /// failed for a moment can give this reason for a record that is in order. Only a record that is named with this reason each time is damaged for good.</item>
    /// <item>A <see cref="NotSupportedException"/>: a newer version of FulcrumFS wrote the record, which is in order. Update the FulcrumFS packages of the
    /// application.</item>
    /// <item>A <see cref="BackupTargetException"/>: the target could not give the record, and nothing is known of its content. With
    /// <see cref="BackupTargetErrorKind.AccessDenied"/>, check the rights that the application has on the target. With any other kind make the call again,
    /// since a target can fail for a moment. Only if <see cref="BackupTargetErrorKind.Unreachable"/> stays while the rest of the chain can be read, as with a
    /// bad sector on the disk, is the record as good as damaged.</item>
    /// </list>
    /// </remarks>
    public Exception Failure { get; }
}
