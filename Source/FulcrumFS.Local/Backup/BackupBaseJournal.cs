namespace FulcrumFS.Backup;

/// <summary>
/// What the base of a chain needs of the journal, read as a whole while no run is inside its steps (the plan's 10.3): the files that a run has reported as
/// indeterminate and whose outcome is still open, and the deletions that no run has reported.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why between runs.</b> A run renames and deletes lost files, consumes the input and moves groups, so a reading beside one could miss a lost file under both
/// of its names, or a deletion in both of its places. The reading holds the entry of a run, as that of an enumeration's flags does (see
/// <see cref="RepoOwner.TryReadFileFlagsAsync"/>): runs wait for it, it waits for a run, and it calls nothing of the host.</para>
/// <para>
/// <b>What it passes over.</b> A waiting file that a run has carried out, and a lost file that a run has read as a late commit or resolved, can still be there
/// because something holds it open. The run has reported what they say, or has put it in a waiting file, and nothing goes by them again as long as the session
/// goes on (see <see cref="IRepoActedOnFiles"/>).</para>
/// <para>
/// <b>Memory.</b> One entry for each file that it gives, as the map of unresolved files of a run has.</para>
/// </remarks>
internal sealed class BackupBaseJournal
{
    // How many lines of the input are read between two looks at the cancellation token.
    private const int LinesPerCancellationCheck = 4096;

    private BackupBaseJournal()
    {
    }

    /// <summary>
    /// Gets the files that are indeterminate and that a run has reported so: those that a lost file lists, under either extension, and those that a
    /// transaction adds or deletes which a run reported while it was staged and which has no outcome that a run has reported since. A later change set says what
    /// becomes of each.
    /// </summary>
    public HashSet<Guid> Unresolved { get; } = [];

    /// <summary>
    /// Gets the files whose deletion has committed, or whose add was rolled back after a run had reported it, and that no run has reported as deleted. The next
    /// change set that is sealed does, for each that has a group. A run that did not come to its seal can have moved the group already.
    /// </summary>
    public HashSet<Guid> UnreportedDeletions { get; } = [];

    /// <summary>
    /// Reads the journal, once no run is inside its steps.
    /// </summary>
    /// <exception cref="IOException">A directory or a file of the journal could not be read.</exception>
    /// <exception cref="InvalidDataException">The input of the next run is damaged, which that run deals with.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled, or the session has ended.</exception>
    public static async ValueTask<BackupBaseJournal> ReadAsync(RepoOwner owner, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = owner.TryEnterRun(out var run);

            if (run is not null)
            {
                using (run)
                {
                    owner.BaseJournalReadingHook?.Invoke();
                    var journal = new BackupBaseJournal();
                    journal.Read(owner, run.CancellationToken);

                    // A session start, which waits for the entry, can change every file of the journal.
                    run.CancellationToken.ThrowIfCancellationRequested();
                    return journal;
                }
            }

            if (entry is not RepoRunEntry.RunInProgress)
                throw new OperationCanceledException("The instance does not hold the repository any more.");

            await owner.WaitForRunAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Read(RepoOwner owner, CancellationToken cancellationToken)
    {
        var directory = owner.Layout.Journal;

        // Noted before the input is read, which then has every line of these transactions: nothing is added to a staged one.
        var reported = new HashSet<JournalTransactionId>();
        owner.Journal.GetReportedTransactions(reported);

        using var reader = new JournalReader(JournalListing.Read(directory.Directory));
        reader.ReadStates();

        if (reader.IsDamaged)
            throw new InvalidDataException("The journal of the repository is damaged. The next housekeeping run repairs what can be repaired.");

        int linesToCheck = LinesPerCancellationCheck;

        while (reader.TryReadLine(out var line, out var status))
        {
            if (--linesToCheck is 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                linesToCheck = LinesPerCancellationCheck;
            }

            bool isAdd = line.Kind is JournalSegmentLineKind.Add;
            bool isDeletion = line.Kind is JournalSegmentLineKind.Delete;

            if ((isAdd || isDeletion) && reported.Contains(line.Transaction))
                Unresolved.Add(line.FileGuid);

            // A Q line says that a run has reported the deletion.
            if (line.Kind is JournalSegmentLineKind.ReleasedDeletion || (isDeletion && status.State is JournalReadState.Committed) ||
                (isAdd && status.State is JournalReadState.RolledBackAfterReport))
            {
                UnreportedDeletions.Add(line.FileGuid);
            }
        }

        using var recordReader = new JournalRecordLineReader();
        var lostFiles = new List<JournalLostFileName>();
        directory.ListLostFiles(lostFiles);

        foreach (var name in lostFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (owner.ActedOnFiles?.IsActedOn(name) is true)
                continue;

            ReadLostFile(directory, name, recordReader, reader.Transactions);
        }

        ReadWaitingFiles(owner, recordReader, cancellationToken);
    }

    // A run reads the lost file of a transaction that has committed since as that commit. A damaged one stays a lost file, by the lines that can be read.
    private void ReadLostFile(
        JournalDirectory directory, JournalLostFileName name, JournalRecordLineReader reader,
        IReadOnlyDictionary<JournalTransactionId, JournalReadStatus> transactions)
    {
        if (!TryOpen(reader, name.GetFile(directory.LostDirectory)))
            return;

        try
        {
            bool isCommitted = !reader.IsDamaged && transactions.TryGetValue(name.Transaction, out var status) &&
                status.State is JournalReadState.Committed or JournalReadState.LateCommit;

            while (reader.TryRead(out var line))
            {
                if (!isCommitted)
                    Unresolved.Add(line.FileGuid);
                else if (line.Kind is JournalLineKind.Delete)
                    UnreportedDeletions.Add(line.FileGuid);
            }
        }
        finally
        {
            reader.Close();
        }
    }

    // The deletions that a resolution has decided. A run makes a damaged waiting file a lost one, and carries nothing of it out.
    private void ReadWaitingFiles(RepoOwner owner, JournalRecordLineReader reader, CancellationToken cancellationToken)
    {
        var directory = owner.Layout.Journal;
        var days = new List<DateTime>();
        var names = new List<JournalWaitingFileName>();
        directory.ListWaitingDays(days);

        foreach (var day in days)
        {
            names.Clear();
            directory.ListWaitingFiles(day, names);

            foreach (var name in names)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (owner.ActedOnFiles?.IsActedOn(name) is true || !TryOpen(reader, name.GetFile(directory.GetWaitingDayFolder(day))))
                    continue;

                try
                {
                    while (!reader.IsDamaged && reader.TryRead(out var line))
                    {
                        if (line.Kind is JournalLineKind.Delete)
                            UnreportedDeletions.Add(line.FileGuid);
                    }
                }
                finally
                {
                    reader.Close();
                }
            }
        }
    }

    // Returns false for the name of a file that was deleted and only waits for a handle to be closed. Nothing removes a file while runs are held off, so one that has
    // gone since it was listed is a failure, as one that cannot be read is.
    private static bool TryOpen(JournalRecordLineReader reader, IAbsoluteFilePath file)
    {
        try
        {
            reader.Open(file);
            return true;
        }
        catch (FileDeletePendingException)
        {
            return false;
        }
    }
}
