namespace FulcrumFS;

/// <summary>
/// The settings of a <see cref="RepoHousekeeping"/>. No public option sets them: a <see cref="FileRepo"/> runs on the defaults, and tests set
/// them.
/// </summary>
internal sealed class RepoHousekeepingOptions
{
    /// <summary>
    /// Gets the longest time a run goes on removing groups, clearing the working directory, and moving and deleting waiting files and lost files on
    /// the strength of one confirmation that the instance owns the repository. Once that time has passed since the last confirmation, the run
    /// confirms again before the next. Zero means a confirmation before each. The checks of the consume step that the guarantee rests on are never
    /// answered from an earlier confirmation, whatever this says.
    /// </summary>
    /// <remarks>
    /// The default is one second, as for the first step of a run (see <see cref="JournalEngineOptions.OwnershipRecheckInterval"/>): the two are the
    /// same setting of the plan and are given the same value.
    /// </remarks>
    public TimeSpan OwnershipRecheckInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets the longest time a run waits for the lock of a file whose deletion it carries out. The default is
    /// <see cref="Timeout.InfiniteTimeSpan"/>: the run waits until it is cancelled, as the plan has it, because a file's lock is held for a short step
    /// only. Zero takes the lock only if it is free. A deletion whose lock is not had in time is carried in the run's carry.
    /// </summary>
    public TimeSpan FileLockWait { get; init; } = Timeout.InfiniteTimeSpan;

    /// <summary>
    /// Gets the longest time that a run under a backup policy goes on trying to read the files that name the last change set, and then to replace
    /// <c>backup/seq</c>, while something holds them. The default, <see langword="null"/>, is the usual access wait (see <see cref="RepoOwner.AccessWait"/>).
    /// </summary>
    public TimeSpan? SealFileWait { get; init; }

    /// <summary>
    /// Gets the number of bytes of a file of the journal that a run holds in memory at once: of a segment or a carry of its input (see
    /// <see cref="JournalReader"/>), and of a lost file or a waiting file (see <see cref="JournalRecordLineReader"/>).
    /// </summary>
    public int RecordBufferSize { get; init; } = JournalRecordLineReader.DefaultBufferSize;

    /// <summary>
    /// Gets the number of lines that a run holds in memory before it writes them out: the lines of the lost files and the waiting files that it
    /// writes, and the deletions that it has released and not carried out yet.
    /// </summary>
    public int CarriedLineBufferSize { get; init; } = 1024;

    /// <summary>
    /// Gets the bounds on what the report of a run under a backup policy holds in memory and has open at once.
    /// </summary>
    public RepoReportOptions Report { get; init; } = new();

    /// <summary>
    /// Throws if a setting is out of range.
    /// </summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(OwnershipRecheckInterval, TimeSpan.Zero);

        if (FileLockWait != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(FileLockWait, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(FileLockWait, TimeSpan.FromMilliseconds(int.MaxValue));
        }

        if (SealFileWait is { } sealFileWait)
            ArgumentOutOfRangeException.ThrowIfLessThan(sealFileWait, TimeSpan.Zero, nameof(SealFileWait));

        ArgumentOutOfRangeException.ThrowIfLessThan(RecordBufferSize, JournalRecordLineReader.MinBufferSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(CarriedLineBufferSize, 1);
        Report.Validate();
    }
}
