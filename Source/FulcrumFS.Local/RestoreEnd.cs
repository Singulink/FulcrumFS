namespace FulcrumFS;

/// <summary>
/// Says at which backup run a restore ends (see <see cref="FileRepoBackup.RestoreAsync"/>): the restored repository has the files that were added up to that
/// run.
/// </summary>
public sealed class RestoreEnd
{
    private RestoreEnd()
    {
    }

    /// <summary>
    /// Gets the end for a repository that is lost: the newest run that the chain holds. Passing it states that the live repository is gone. Files that were
    /// added after that run are gone with it.
    /// </summary>
    public static RestoreEnd LiveRepositoryIsLost { get; } = new();

    /// <summary>
    /// Gets the run that the restore ends at, or <see langword="null"/> for the newest that the chain holds.
    /// </summary>
    internal long? Run { get; private init; }

    /// <summary>
    /// Gets the live repository that the chain has to hold everything of, or <see langword="null"/> if none was given.
    /// </summary>
    internal FileRepo? LiveRepository { get; private init; }

    /// <summary>
    /// Returns the end at a run that the chain holds. Files that were added after it are not restored, whether the database references them or not.
    /// </summary>
    /// <param name="run">The number of the run.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="run"/> is not a number that a run can have.</exception>
    public static RestoreEnd AtRun(long run)
    {
        BackupText.ThrowIfNotRun(run);
        return new RestoreEnd { Run = run };
    }

    /// <summary>
    /// Returns the end at the newest run of a live repository, of which the chain has to hold everything. This version of the library cannot check that yet,
    /// and a restore with this end throws a <see cref="NotSupportedException"/>.
    /// </summary>
    /// <param name="liveRepository">The repository that the chain belongs to.</param>
    public static RestoreEnd Newest(FileRepo liveRepository)
    {
        ArgumentNullException.ThrowIfNull(liveRepository);
        return new RestoreEnd { LiveRepository = liveRepository };
    }
}
