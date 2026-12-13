namespace FulcrumFS;

/// <content>
/// Reading the flags of an enumeration (the plan's section 13 and decision 132): what the journal says of each file, read from the whole of its state
/// while runs are held off.
/// </content>
internal sealed partial class RepoOwner
{
    /// <summary>
    /// Gets or sets the test hook that the reading of the flags of an enumeration calls once runs are held off and before anything is read (see
    /// <see cref="TryReadFileFlagsAsync"/>). <see langword="null"/> in all production use.
    /// </summary>
    internal Action? FileFlagsReadingHook { get; set; }

    /// <summary>
    /// Reads what the journal says of each file for the flags of an enumeration while runs are held off, and starts the watch of the files that are
    /// added from then on (see <see cref="RepoFileFlags"/>).
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait for a run that is inside its steps, and stops the reading between two files and
    /// every few thousand lines of the input. The first pass over the input, which finds where each of its files ends, and the reading of one lost
    /// file or waiting file are not stopped, as they are not in a run.</param>
    /// <returns>The flags, which the caller disposes when its enumeration ends; or <see langword="null"/> if the instance does not hold the lock, or if a
    /// session start or a failed ownership check stopped the reading. The caller then makes sure of the lock and asks again.</returns>
    /// <remarks>
    /// <para>
    /// <b>Runs are held off by an entry of a run</b> (<see cref="TryEnterRun"/>), held for the reading alone. A housekeeping call and a scheduled run
    /// that come meanwhile find a run inside its steps and wait for it to return, as they wait for any run; neither is refused. A run that is inside
    /// its steps when this is called is waited for in the same way. A session start and a dispose cancel the entry as they cancel a run's, and wait for
    /// it to return, which it does at the reading's next look at the token.</para>
    /// <para>
    /// <b>What is held off is what changes the files that are read:</b> a run consumes the input, writes, renames and deletes lost files, and files and
    /// carries out waiting files. A transaction only appends to the segment that is written, which the reading reads as long as it was when it first
    /// read it, and creates and removes groups, which the reading does not look at. So every file that the reading opens is the one it listed, unless
    /// something outside the instance removes it.</para>
    /// <para>
    /// <b>The order.</b> The set of files of unfinished transactions is copied and the watch of added files started in one hold of the journal lock,
    /// before the files are read. The add of a file that was appended before that hold is in the set while its transaction has not finished, and in the
    /// files that are read once it has: a line is appended before the line that finishes its transaction. A file that is added after it is in the watch.
    /// </para>
    /// <para>
    /// Damage that the reading finds is queued, for the caller's operation to raise at its end. It decides nothing else: the next run and the next
    /// session start deal with it as they always do.</para>
    /// <para>
    /// It must never be called from inside a run's steps. A call from inside one of a run's own callbacks (see <see cref="IsInsideRunCallback"/>) throws,
    /// since the run waits for that callback and the reading would wait for the run.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The call is made from inside one of a run's own callbacks.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed, also while the reading was under way.</exception>
    /// <exception cref="IOException">A directory or a file of the journal could not be listed or read.</exception>
    /// <exception cref="UnauthorizedAccessException">A directory or a file of the journal could not be read for want of access.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async ValueTask<RepoFileFlags?> TryReadFileFlagsAsync(CancellationToken cancellationToken)
    {
        // The reading is synchronous I/O, which is not made on the caller's thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = TryEnterRun(out var run);

            if (run is not null)
                return ReadFileFlags(run, cancellationToken);

            if (entry is RepoRunEntry.Disposed)
                throw new ObjectDisposedException(DisposedObjectName);

            if (entry is RepoRunEntry.NotOwner)
                return null;

            if (IsInsideRunCallback)
            {
                throw new InvalidOperationException(
                    "The repository cannot be enumerated from inside a callback of a housekeeping run, such as the callback of the removal rule or the " +
                    "resolver: the run waits for the callback, and the enumeration would wait for the run.");
            }

            await WaitForRunAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Reads the flags inside the entry, and leaves it.
    private RepoFileFlags? ReadFileFlags(RepoRun run, CancellationToken cancellationToken)
    {
        using var reader = new JournalFileFlagsReader(Layout.Journal);
        JournalAddWatch? watch = null;

        try
        {
            // The session under which the journal is read. The flags hold for what the enumeration lists only for as long as it goes on.
            if (JournalSession is not { IsEnded: false } session)
                return null;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.CancellationToken);
            FileFlagsReadingHook?.Invoke();

            var unfinished = new Dictionary<Guid, JournalFileStatus>();
            watch = Journal.CopyFilesAndWatchAdds(unfinished);

            var flags = new Dictionary<Guid, JournalFileFlags>(unfinished.Count);
            JournalFileFlagsReader.AddUnfinished(unfinished, flags);
            reader.Read(flags, linked.Token);

            // The entry's token is cancelled at once, and the linked token only once the callbacks of the entry's have run on the thread pool: a
            // reading that was cancelled while it was under way may have finished all the same, and is not used.
            run.CancellationToken.ThrowIfCancellationRequested();

            // A session is marked as ended before the entry is cancelled for it.
            if (session.IsEnded)
                return null;

            var read = new RepoFileFlags(Journal, session, flags, watch);
            watch = null;

            return read;
        }
        catch (Exception) when (run.CancellationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // A session start, a failed ownership check or a dispose cancelled the entry, and what was read is not used: a session start can change the
            // files, and another instance can own them by now.
            if (IsDisposed)
                throw new ObjectDisposedException(DisposedObjectName);

            return null;
        }
        finally
        {
            if (watch is not null)
                Journal.StopWatchingAdds(watch);

            foreach (var name in reader.DamagedJournalFiles)
                ((IJournalHost)this).ReportDamagedJournalFile(name);

            foreach (var name in reader.DamagedLostFiles)
                ReportDamagedLostFile(name);

            foreach (var name in reader.DamagedWaitingFiles)
                ReportDamagedWaitingFile(name);

            run.Dispose();
        }
    }
}
