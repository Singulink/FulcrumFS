namespace FulcrumFS.Backup;

/// <summary>
/// Finds what the records of a repository hold that no housekeeping run has reported to the backup, for a restore that is to end at the newest state of a live
/// repository (the plan's section 11).
/// </summary>
/// <remarks>
/// <para>
/// <b>It is read while no run is inside its steps,</b> for the reasons that <see cref="BackupBaseJournal"/> gives.</para>
/// <para>
/// <b>What can stay for long and says nothing new does not count:</b> a <c>Q</c> line, whose deletion was reported; a <c>.reported</c> lost file; a touch that
/// only asks for a tidy; a transaction that is not staged or that is being rolled back, whose files no database references, and the touches of the variants of
/// those files; one that is staged and was reported so; and a file of the journal that a run has acted on and could not delete (see
/// <see cref="IRepoActedOnFiles"/>). Nor does the line of a late commit of which no lost file is left to act on: a run reports what the lost file lists and then
/// keeps the line for one more run.</para>
/// </remarks>
internal static class UnreportedChanges
{
    // How many lines of the input are read between two looks at the cancellation token.
    private const int LinesPerCancellationCheck = 4096;

    /// <summary>
    /// Returns what was found, each as a part of a sentence, or an empty list if everything was reported. The caller is inside the entry of a run.
    /// </summary>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="cancellationToken">A token that stops the reading.</param>
    /// <exception cref="IOException">A directory or a file could not be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static List<string> Find(RepoOwner owner, CancellationToken cancellationToken)
    {
        var found = new List<string>();

        var lostFiles = new List<JournalLostFileName>();
        owner.Layout.Journal.ListLostFiles(lostFiles);
        lostFiles.RemoveAll(n => owner.ActedOnFiles?.IsActedOn(n) is true);

        FindInJournal(owner, lostFiles, found, cancellationToken);
        Add(found, lostFiles.Count(n => !n.IsReported), "records of indeterminate files");
        FindWaitingFiles(owner, found);

        var touches = new List<TouchMarker>();
        owner.Layout.Touched.List(touches);
        Add(found, touches.Count(t => t.VariantId is not null && !owner.Journal.IsBeingAddedUnreported(t.FileGuid)), "changed variants");

        return found;
    }

    private static void FindInJournal(RepoOwner owner, List<JournalLostFileName> lostFiles, List<string> found, CancellationToken cancellationToken)
    {
        // Noted before the input is read, which then has every line of these transactions. A run marks them at its cut, so the mark of one that stopped after that
        // does not say that its report was committed. What the cut closed is then still input that no run has consumed.
        var reported = new HashSet<JournalTransactionId>();

        if (!owner.Journal.GetRunWork([]).HasClosedInput)
            owner.Journal.GetReportedTransactions(reported);

        using var reader = new JournalReader(JournalListing.Read(owner.Layout.Journal.Directory));
        reader.ReadStates();

        if (reader.IsDamaged)
            found.Add("damaged records");

        var transactionsWithLostFile = lostFiles.Select(n => n.Transaction).ToHashSet();
        long finished = 0, staged = 0, lost = 0, deletions = 0;

        foreach (var (transaction, status) in reader.Transactions)
        {
            switch (status.State)
            {
                case JournalReadState.Committed or JournalReadState.RolledBackAfterReport:
                case JournalReadState.LateCommit when transactionsWithLostFile.Contains(transaction):
                    finished++;
                    break;
                case JournalReadState.Lost:
                    lost++;
                    break;
                case JournalReadState.Staged when !reported.Contains(transaction):
                    staged++;
                    break;
            }
        }

        int linesToCheck = LinesPerCancellationCheck;

        while (reader.TryReadLine(out var line, out _))
        {
            if (--linesToCheck is 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                linesToCheck = LinesPerCancellationCheck;
            }

            if (line.Kind is JournalSegmentLineKind.ReleasedDeletion)
                deletions++;
        }

        Add(found, finished, "finished transactions");
        Add(found, staged, "staged transactions");
        Add(found, lost, "transactions whose outcome is not known");
        Add(found, deletions, "deletions of files");
    }

    private static void FindWaitingFiles(RepoOwner owner, List<string> found)
    {
        var directory = owner.Layout.Journal;
        var days = new List<DateTime>();
        var names = new List<JournalWaitingFileName>();
        directory.ListWaitingDays(days);

        foreach (var day in days)
            directory.ListWaitingFiles(day, names);

        Add(found, names.Count(n => owner.ActedOnFiles?.IsActedOn(n) is not true), "records of deletions and resolutions");
    }

    private static void Add(List<string> found, long count, string what)
    {
        if (count > 0)
            found.Add($"{what} ({count})");
    }
}
