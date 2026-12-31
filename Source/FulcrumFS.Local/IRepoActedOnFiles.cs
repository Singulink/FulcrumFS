namespace FulcrumFS;

/// <summary>
/// Says which files of the journal a run of this session has acted on and could not delete, as when something holds them open. They are still on disk and have
/// nothing left to say: a run has reported each of their lines, or has carried it on.
/// </summary>
/// <remarks>
/// It is what the runs remember, so it is asked only inside the entry of a run (see <see cref="RepoOwner.TryEnterRun"/>), by whoever reads the journal there.
/// </remarks>
internal interface IRepoActedOnFiles
{
    /// <summary>
    /// Returns <see langword="true"/> if a run has carried the waiting file out.
    /// </summary>
    bool IsActedOn(JournalWaitingFileName name);

    /// <summary>
    /// Returns <see langword="true"/> if a run has acted on the lost file as on a transaction that has committed late, or has resolved its files, whose deletions are
    /// in a waiting file then.
    /// </summary>
    bool IsActedOn(JournalLostFileName name);
}
