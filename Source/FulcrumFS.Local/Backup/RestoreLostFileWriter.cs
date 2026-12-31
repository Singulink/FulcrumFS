namespace FulcrumFS.Backup;

/// <summary>
/// Writes the lost files of a restored repository (the plan's section 11), which list its indeterminate files, so that a run of the repository puts each of
/// them to the resolver.
/// </summary>
/// <remarks>
/// The lines are all <c>D</c> lines, as in the lost files of an upgrade: the kind of a lost line does not matter to resolution. The files are named with the
/// earliest time that a name can have, so they are due at once: nothing can be in flight against the restored database.
/// </remarks>
/// <param name="journal">The journal directory of the restored repository.</param>
/// <param name="accessWait">How long the rename of a lost file is tried again, which fails on Windows while somebody has it open, such as a virus scanner.
/// </param>
internal sealed class RestoreLostFileWriter(JournalDirectory journal, TimeSpan accessWait)
{
    /// <summary>
    /// The largest number of files that one lost file lists.
    /// </summary>
    public const int MaxLinesPerFile = RepoUpgrade.MaxLinesPerFile;

    private static readonly DateTime _time = new(0, DateTimeKind.Utc);
    private static readonly TimeSpan _retryDelay = TimeSpan.FromMilliseconds(20);

    private readonly JournalLine[] _lines = new JournalLine[MaxLinesPerFile];
    private int _count;

    /// <summary>
    /// Gets or sets the test hook that is called with the name of each lost file once it is in place. <see langword="null"/> in all production use.
    /// </summary>
    public Action<string>? PlacedHook { get; set; }

    /// <summary>
    /// Lists a file. A lost file that is full is put in place.
    /// </summary>
    /// <exception cref="IOException">The lost file could not be written.</exception>
    public void Add(Guid fileGuid)
    {
        _lines[_count++] = JournalLine.Delete(fileGuid);

        if (_count is MaxLinesPerFile)
            Place();
    }

    /// <summary>
    /// Puts the last lost file in place, if there is anything to list in it.
    /// </summary>
    /// <exception cref="IOException">The lost file could not be written.</exception>
    public void Complete()
    {
        if (_count > 0)
            Place();
    }

    private void Place()
    {
        var writer = new JournalRecordFileWriter(journal.Directory);
        writer.Append(_lines.AsSpan(0, _count));
        writer.Flush();

        // A name with a new random transaction ID is not taken.
        var name = new JournalLostFileName(JournalTransactionId.Create(), _time);
        var retry = RetryTimer.Start(accessWait, _retryDelay);

        while (writer.TryMoveTo(name.GetFile(journal.LostDirectory)) is { Status: not FileMoveStatus.Moved } result)
        {
            if (result.Status is not FileMoveStatus.SourceInUse || !retry.TryWait(CancellationToken.None))
                result.ThrowIfFailed();
        }

        _count = 0;
        PlacedHook?.Invoke(name.ToString());
    }
}
