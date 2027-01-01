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
    /// added after that run are gone with it. Nothing checks it: with a repository that is still there, use <see cref="Newest"/>, which does.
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
    /// Returns the end at the newest run of a live repository, which the restore makes sure the chain holds everything of.
    /// </summary>
    /// <param name="liveRepository">The repository that the chain belongs to. The restore opens it if it is not open, and waits for a housekeeping run that is under
    /// way. It must not be read-only.</param>
    /// <remarks>
    /// <para>
    /// <b>The restore is refused if the chain may lack something,</b> with an <see cref="InvalidOperationException"/> that says what, before anything is written. All of
    /// this is required:</para>
    /// <list type="bullet">
    /// <item>the chain is the one that a target of the repository's backup policy goes on with;</item>
    /// <item>the chain has the newest run of the repository that reported changes. Other targets are not looked at, so one that does not work is no
    /// obstacle;</item>
    /// <item>nothing has changed in the repository that no run has reported yet.</item>
    /// </list>
    /// <para>
    /// To get there, stop the application, open the repository in a new instance with <see cref="HousekeepingSchedule.Manual"/>, call
    /// <see cref="FileRepo.RunHousekeepingAsync(CancellationToken)"/> once, and wait for the target with <see cref="FileRepo.WaitForTargetsAsync"/>.</para>
    /// <para>
    /// <b>It is looked at once, when the restore begins.</b> What is added to the repository after that is not in the restored one, so nothing may use the repository
    /// until the restored one has taken its place. To restore a copy while the application goes on, use <see cref="AtRun"/>.</para>
    /// </remarks>
    public static RestoreEnd Newest(FileRepo liveRepository)
    {
        ArgumentNullException.ThrowIfNull(liveRepository);
        return new RestoreEnd { LiveRepository = liveRepository };
    }
}
