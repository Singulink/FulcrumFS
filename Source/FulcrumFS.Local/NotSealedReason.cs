namespace FulcrumFS;

/// <summary>
/// Specifies why a housekeeping run under a backup policy reported nothing to the backup although it had something to report, or could not go on with the
/// backup although a target lacks something (see <see cref="FileRepoRunResult.NotSealed"/>).
/// </summary>
/// <remarks>
/// A run that had something to report changed nothing in the repository's records, and the next run reports the same. <b>Until a run gets past what stops it,
/// the backups stand still</b>: nothing that changed since reaches any of them. <see cref="FileRepoRunResult.Failure"/> holds the failure, whatever the reason.
/// </remarks>
public enum NotSealedReason
{
    /// <summary>
    /// The run reported what it had to report, or had nothing to report, or did not get that far.
    /// </summary>
    None,

    /// <summary>
    /// A lost file of the repository's journal could not be read, so the run did not know which files are indeterminate.
    /// <see cref="FileRepoRunResult.FirstUnreadableFile"/> names it.
    /// </summary>
    LostFileUnreadable,

    /// <summary>
    /// The change set, which is the file that holds what the run reports, could not be written, or another failure of the file system stopped the run while it
    /// made the report.
    /// </summary>
    ChangeSetNotCommitted,

    /// <summary>
    /// The number of the last change set could not be read, so the run did not know which number the next one gets: the file that names it, or the last change
    /// set, holds damage or was written by a newer version of the library, or one of the files that can name it could not be read. The message of the failure
    /// says which file it is and what can be done. A run that has nothing to report ends for this reason too, if a target lacks something: it needs the number to
    /// go on with that target.
    /// </summary>
    LastChangeSetUnreadable,

    /// <summary>
    /// The directory that holds one of the files that the run had to report could not be listed, as when access to it is denied. The message of the failure
    /// names the file and the directory. The run cannot tell whether the file is there, so nothing at all is reported until the directory can be listed again.
    /// </summary>
    GroupUnreadable,

    /// <summary>
    /// The last change set has the highest number that there is, so none can follow it. Runs do not come to that number by themselves: something put a file
    /// that names it into the repository's backup directory. A run that has nothing to report ends for this reason too, if a target lacks something.
    /// </summary>
    NumbersExhausted,
}
