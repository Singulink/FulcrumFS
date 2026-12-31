namespace FulcrumFS;

/// <content>
/// What the seals of the runs and the work on the targets have to know of each other, beside the change sets themselves (see <see cref="NoteSealed"/>).
/// </content>
internal sealed partial class RepoBackupTargets
{
    private long _sequenceFileRun;

    /// <summary>
    /// Gets a value indicating whether the instance knows of a chain on any target. It knows of all that there are, since a session start reads them, and it
    /// goes on with them if their files are lost afterwards.
    /// </summary>
    public bool KnowsAnyChain
    {
        get {
            lock (_sync)
                return _workers.Exists(w => w.Position.Cursor is not null || w.Position.Base is not null);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if <c>backup/seq</c>, as it is on disk and flushed, names the change set of the specified run or a later one. It can
    /// be behind: a seal is made all the same if something keeps the file from being replaced. It does no I/O, and says no as long as no run of the session has
    /// read or written the file, which each run has that starts a pass.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Whatever deletes a change set asks this first, and leaves the change set where the answer is no.</b> Without the change set and with a
    /// <c>backup/seq</c> that names a lower number, only the cursors of the targets still name the number. If they are lost or damaged, the next session gives it
    /// out again.</para>
    /// <para>
    /// <b><see cref="IsWorkDue"/> has to stay true while a change set is kept because of that.</b> The file is written by a later run, and a run that has nothing
    /// to report starts the work that would delete the change set only if there is work due.</para>
    /// <para>
    /// The answer is what the instance last read or wrote. A file that something else changes, replaces or deletes during the session is not noticed until a run
    /// reads or writes it again.</para>
    /// </remarks>
    public bool IsSequenceFileUpTo(long run) => Interlocked.Read(ref _sequenceFileRun) >= run;

    /// <summary>
    /// Notes which run <c>backup/seq</c> names on disk, or zero if it is not known or there is no such file.
    /// </summary>
    public void NoteSequenceFile(long run) => Interlocked.Exchange(ref _sequenceFileRun, run);
}
