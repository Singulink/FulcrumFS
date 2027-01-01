namespace FulcrumFS;

/// <summary>
/// Describes the state of one target of a repository's backup policy at one moment, as the instance knows it.
/// </summary>
/// <remarks>
/// How far a target is (<see cref="AppliedThroughRun"/>) is kept in the repository. The rest is what the instance has seen since it was created, also when it
/// lost the repository in between and opened it again. An instance that is created later, such as after a restart of the application, starts without it: a
/// target that was <see cref="BackupTargetState.Stopped"/> or <see cref="BackupTargetState.Failed"/> is reported again once the first work on it has come to
/// the same.
/// </remarks>
public sealed class BackupTargetStatus
{
    internal BackupTargetStatus(string targetId, BackupTargetState state)
    {
        TargetId = targetId;
        State = state;
    }

    /// <summary>
    /// Gets the ID of the target.
    /// </summary>
    public string TargetId { get; }

    /// <summary>
    /// Gets the state of the target.
    /// </summary>
    public BackupTargetState State { get; }

    /// <summary>
    /// Gets the number of the last run whose changes the target has, or <see langword="null"/> if its first full backup is not complete.
    /// </summary>
    public long? AppliedThroughRun { get; internal init; }

    /// <summary>
    /// Gets when the target last received the changes of a run completely, by the system clock, or <see langword="null"/> if it has not since the instance was
    /// created.
    /// </summary>
    public DateTimeOffset? LastAppliedAt { get; internal init; }

    /// <summary>
    /// Gets the size in bytes of the chain of backups on the target, or <see langword="null"/> if the instance does not know it.
    /// </summary>
    public long? ChainBytes { get; internal init; }

    /// <summary>
    /// Gets how many files the instance has left out of the backups on the target. Either the repository had lost the file: nothing of it was there, or its main
    /// file was not. That was also reported as corruption of the kind <see cref="RepoCorruptionKind.MissingFile"/>. Or no backup can hold its main file, because
    /// of the extension. That was also reported as the kind <see cref="RepoCorruptionKind.FileNotBackedUp"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any other value than zero means that the target does not have files that it should have, or not as they were last. What an earlier backup brought of such a
    /// file stays on the target. A file that several runs report counts once for each. A file of which only a variant is damaged, or
    /// has an extension that no backup can hold, is backed up without that variant, and does not count.</para>
    /// <para>
    /// The number is kept in memory. It lasts longer than the reports, of which a limited number waits to be raised, and it is still there after the repository was
    /// lost and taken again by the same instance, once the target has been worked on. It does not survive the instance: a new one begins at zero and does not
    /// look for what an earlier one left out. It does not go down when a file is put back, which the target gets only with the next change of the file (see
    /// <see cref="RepoCorruptionKind.MissingFile"/>), and begins at zero for a new chain.</para>
    /// </remarks>
    public long FilesLeftOut { get; internal init; }

    /// <summary>
    /// Gets when the instance last removed from the chain what is older than the retention of the policy, or <see langword="null"/> if it does not know of such
    /// a trim or the target trims its chain itself.
    /// </summary>
    public DateTimeOffset? LastTrimmedAt { get; internal init; }

    /// <summary>
    /// Gets the run that the chain is trimmed through, or <see langword="null"/> if the instance does not know of a trim or the target trims its chain itself.
    /// </summary>
    public long? TrimmedThroughRun { get; internal init; }

    /// <summary>
    /// Gets a value indicating whether a trim that was due was skipped because the system clock had not been validated. Always <see langword="false"/> for a
    /// target that trims its chain itself.
    /// </summary>
    public bool TrimSkipped { get; internal init; }

    /// <summary>
    /// Gets why the target is <see cref="BackupTargetState.Stopped"/> or <see cref="BackupTargetState.Failed"/>, or what the last work on it failed with while
    /// it is being tried again; <see langword="null"/> if there was no failure since the last work that succeeded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In any other state it can also say that nothing can be started for the target: the instance cancelled earlier work on it, and a call to the target or to
    /// the target provider has not returned since. No later run does anything for the target until that call returns.</para>
    /// <para>
    /// <b>A single file of the chain can stop all backups to a target:</b> the record of an expired run, <c>backups/{run}.manifest</c>, that an interrupted removal has left
    /// and that cannot be read any more, as on a damaged part of a disk. The message names it. If it stays unreadable, delete that file from the target by hand, and the next
    /// run goes on. No file goes with it that a restore needs. But expired files that the removal had not deleted yet stay in the chain for good and look as if they had
    /// never been deleted, so a restore brings them back, and the size that the chain records can stay wrong (see <see cref="RestoreResult.SizeCheck"/>).</para>
    /// </remarks>
    public Exception? Failure { get; internal init; }

    /// <summary>
    /// Gets the chains on the target that get no more backups and that the instance has yet to close. Empty if there are none.
    /// </summary>
    /// <remarks>
    /// These are the ones of <see cref="FileRepo.BackupChainsToClose"/> that are on this target. The chain that the target gets its backups in is never among
    /// them.
    /// </remarks>
    public IReadOnlyList<BackupChainLeftOpen> ChainsToClose { get; internal init; } = [];

    /// <summary>
    /// Gets the other chains of backups of the repository that were open on the target when the instance looked there before the first full backup of the chain that
    /// the target gets its backups in now. Empty if there were none, or if this instance has not started that backup.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Such a chain gets no backups of this repository. It can be the one that the repository was restored from, or one that could not be closed before the
    /// application ended. The instance does not close it, because it does not know what the chain is for. It takes its space until it is closed with
    /// <see cref="FileRepoBackup.CloseChainAsync"/>. The chains that the instance does try to close are in <see cref="ChainsToClose"/> and not here.</para>
    /// <para>
    /// The chains are described as they were then: one that was closed since is still named.</para>
    /// </remarks>
    public IReadOnlyList<BackupChainInfo> OtherOpenChains { get; internal init; } = [];
}
