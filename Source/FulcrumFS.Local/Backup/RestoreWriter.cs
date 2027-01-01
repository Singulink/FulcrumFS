namespace FulcrumFS.Backup;

/// <summary>
/// Writes a new repository from a chain (the plan's section 11). One instance makes one restore.
/// </summary>
/// <remarks>
/// <para>
/// <b>The steps.</b></para>
/// <list type="number">
/// <item>The destination is looked at: it must be missing or empty, and not in a repository or a chain.</item>
/// <item>The chain's writer is opened, which takes its lease until the end. Nothing is written to the chain.</item>
/// <item><c>chain.info</c> is read, and the manifests and a pending plan are copied to local files in a working directory beside the destination.</item>
/// <item>The runs are checked against them (see <see cref="RestoreSpanCheck"/>). Up to here the destination has not been touched. A manifest or a plan that
/// cannot be used is a gap like one that is missing, unless the plan of the run is there and takes its place.</item>
/// <item>If a live repository was given, it is asked whether the chain has everything that it has (see <see cref="RepoOwner.FindWhatChainLacksAsync"/>). The
/// destination has not been touched by then either.</item>
/// <item>The destination is created, and locked as a repository is, and gets the directories of one.</item>
/// <item>The chain's groups are walked in step with the evaluation of the manifests (see <see cref="RestoreEvaluator"/>), and each group that belongs in the
/// repository is copied, its files flushed one by one and then the directories. The indeterminate files are gathered into lost files.</item>
/// <item>The groups with a file that could not be read are copied once more, since a target can come and go.</item>
/// <item>If there were files to restore and not one main file could be, or the chain has lost every group, the restore fails.</item>
/// <item><c>chain.info</c> is read again, and must still allow the restore. The bytes that the walk has come to are compared with those that it records.</item>
/// <item>The info file is written, which is what makes the directory a repository.</item>
/// </list>
/// <para>
/// <b>A failure leaves no info file,</b> so what it leaves cannot be opened, and nothing cleans it up: what is in the destination by then stays, and a restore
/// that is made again needs an empty directory. The working directory is deleted, but for a crash, which leaves it.</para>
/// <para>
/// <b>What is wrong with one file, or with the record of one run, does not fail the restore.</b> It is said in the result, and no entry that the
/// chain should not have goes to the restored repository, which could make it delete or hide a file unasked. Whatever is not about the content of one object
/// fails the restore: a target that cannot be reached, the loss of the lease, or the volume of the destination.</para>
/// </remarks>
internal sealed partial class RestoreWriter
{
    private const string WorkDirectoryPrefix = "fulcrumfs-restore-";

    private readonly BackupTarget _target;
    private readonly BackupChainAddress _address;
    private readonly long _firstRun;
    private readonly RestoreEnd _end;
    private readonly RestoreIdentity _identity;
    private readonly IAbsoluteDirectoryPath _destination;
    private readonly IAbsoluteDirectoryPath _parentDirectory;
    private readonly RepoLayout _layout;

    // The directories above the destination that were not there, the nearest first.
    private readonly List<IAbsoluteDirectoryPath> _missingParents = [];

    // The runs of the manifests and the pending plans that cannot be used.
    private readonly List<long> _damagedRuns = [];

    // The files whose groups an interrupted trim may have left. It has taken them off the bytes that chain.info records.
    private readonly HashSet<Guid> _trimmedFiles = [];

    // The files of which a manifest that an interrupted trim has left says only that they were there by a run that was trimmed, and no other manifest says anything. A run
    // up to that one can have deleted them whose manifest has gone since, and without the one that is left nothing would name them.
    private readonly HashSet<Guid> _filesOfTrimmedRuns = [];

    // The sizes of the groups of the files that a pending plan deletes and that the chain had before. A trim can have deleted them and left them among the bytes that
    // chain.info records, for the apply to take off.
    private readonly Dictionary<Guid, long> _deletedByPendingPlans = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="RestoreWriter"/> class. Nothing is looked at yet.
    /// </summary>
    /// <param name="target">The target that holds the chain.</param>
    /// <param name="address">The chain.</param>
    /// <param name="firstRun">The first run whose changes are put to the restored database.</param>
    /// <param name="end">Which run the restore ends at.</param>
    /// <param name="identity">What the restored repository is.</param>
    /// <param name="destination">The base directory of the restored repository.</param>
    /// <exception cref="ArgumentException">The destination is the root of a volume.</exception>
    public RestoreWriter(
        BackupTarget target, BackupChainAddress address, long firstRun, RestoreEnd end, RestoreIdentity identity, IAbsoluteDirectoryPath destination)
    {
        _parentDirectory = destination.ParentDirectory ??
            throw new ArgumentException("The destination of a restore cannot be the root of a volume: its working files are put beside it.", nameof(destination));

        _target = target;
        _address = address;
        _firstRun = firstRun;
        _end = end;
        _identity = identity;
        _destination = destination;
        _layout = new RepoLayout(destination);
    }

    /// <summary>
    /// Gets the clock that the wait for a lease and the creation time of the repository are taken from.
    /// </summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets how long a file of the restored repository that somebody has open for a moment is tried again.
    /// </summary>
    public TimeSpan AccessWait { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Gets the bounds on the evaluation of the manifests.
    /// </summary>
    public RestoreEvaluatorOptions EvaluatorOptions { get; init; } = new();

    /// <summary>
    /// Gets the test hook that is called at the points of a restore, with the text that <see cref="RestoreStep"/> says goes with each.
    /// <see langword="null"/> in all production use.
    /// </summary>
    internal Action<RestoreStep, string?>? StepHook { get; init; }

    /// <summary>
    /// Makes the restore. See <see cref="FileRepoBackup.RestoreAsync"/> for what it throws.
    /// </summary>
    public async Task<RestoreResult> RunAsync(CancellationToken cancellationToken)
    {
        ThrowIfDestinationIsInRepository();
        ThrowIfDestinationIsUsed(isLocked: false);

        var chain = await OpenChainAsync(cancellationToken).ConfigureAwait(false);

        await using (chain.ConfigureAwait(false))
        {
            using var restoring = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, chain.LeaseLost);
            var workDirectory = _parentDirectory.CombineDirectory($"{WorkDirectoryPrefix}{Guid.NewGuid():N}", PathOptions.None);

            for (var parent = _parentDirectory; parent is { Exists: false }; parent = parent.ParentDirectory)
                _missingParents.Add(parent);

            try
            {
                StepHook?.Invoke(RestoreStep.ChainOpened, null);
                return await RestoreAsync(new RestoreSource(chain, _address), workDirectory, restoring.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (chain.LeaseLost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new BackupTargetException(
                    BackupTargetErrorKind.LeaseLost, $"The lease of the backup chain '{_address}' was lost during the restore, which has to be made again.", ex);
            }
            finally
            {
                TryDeleteWorkDirectory(workDirectory);
                TryDeleteMissingParents();
            }
        }
    }

    private static void TryDeleteWorkDirectory(IAbsoluteDirectoryPath workDirectory)
    {
        try
        {
            if (workDirectory.Exists)
                workDirectory.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // A restore that did not get to its destination leaves nothing of the way there.
    private void TryDeleteMissingParents()
    {
        if (_destination.Exists)
            return;

        try
        {
            foreach (var parent in _missingParents.Where(p => p.Exists))
                parent.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Somebody else has put something there.
        }
    }

    /// <summary>
    /// Returns what a problem of the runs means, as the end of a sentence about the chain. It has an answer for every problem, those included that only
    /// <see cref="RestoreSpanFinder"/> gives.
    /// </summary>
    internal static string GetMessage(RestoreSpanProblem problem) => problem switch
    {
        RestoreSpanProblem.BaseNotCompleted => "its first full backup has not completed",
        RestoreSpanProblem.BeforeFirstRestorableRun => "the first run is before the first one that a restore from the chain can begin at",
        RestoreSpanProblem.Trimmed => "the chain has been trimmed through the first run or a later one",
        RestoreSpanProblem.FirstRunAfterLast =>
            "the first run is after the last. It can only be one above the last if the last is the newest run of the chain",
        RestoreSpanProblem.LastRunAfterNewest => "the last run is after the newest run of the chain",
        RestoreSpanProblem.LastRunNotInChain => "the chain does not hold the last run",
        RestoreSpanProblem.BeingDeleted => "the chain is being deleted",
        RestoreSpanProblem.RestorePointTooEarly => "the point in time to restore to, less the margin for the clocks, is before every time that a backup run can have",
        RestoreSpanProblem.ManifestOfAnotherChain =>
            "it holds manifests of another chain, which have to be taken out. Where the chain's own manifest of the run is elsewhere, it has to be put back",
        _ => throw new ArgumentOutOfRangeException(nameof(problem), problem, "The value does not say why a chain cannot be restored."),
    };

    /// <summary>
    /// Refuses a chain that no repository can be restored from by itself, whatever the runs.
    /// </summary>
    /// <exception cref="NotSupportedException">The chain holds deleted files only.</exception>
    internal static void ThrowIfDeletedFilesOnly(BackupChainInfoFile chain, BackupChainAddress address)
    {
        // SEAM (the plan's 10.12, slice X2): a restore from such a chain takes the files that are not deleted from a base. A result that is not left out and
        // has no group is then a loss only with RestoreFileResult.HasDeletion, and only a possible one if there is a hole in the manifests.
        if (chain.Content is BackupTargetContent.DeletedFilesOnly)
        {
            throw new NotSupportedException(
                $"The backup chain '{address}' holds deleted files only. This version of the library cannot restore from such a chain, because the files " +
                "that are not deleted have to come from elsewhere.");
        }
    }

    // A restore waits once for as long as the target says that the lease can still be held, which is what a writer that crashed leaves behind.
    private async Task<BackupChainWriter> OpenChainAsync(CancellationToken cancellationToken)
    {
        return await BackupChainLease.OpenWriterWaitingAsync(_target, _address, Time, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RestoreResult> RestoreAsync(RestoreSource source, IAbsoluteDirectoryPath workDirectory, CancellationToken cancellationToken)
    {
        var chain = await source.ReadChainInfoAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfBeingDeleted(chain);

        ThrowIfDeletedFilesOnly(chain, _address);

        workDirectory.Create();

        var runFiles = await source.ListRunFilesAsync(cancellationToken).ConfigureAwait(false);
        var manifests = await CopyManifestsAsync(source, chain, runFiles, workDirectory, cancellationToken).ConfigureAwait(false);
        var headers = manifests.ConvertAll(m => m.Header);

        // The newest manifest is one ahead of chain.info after an interruption, and is gone once it was trimmed.
        long newestRun = headers.Aggregate(chain.AsOf?.Run ?? 0, (run, header) => Math.Max(run, header.LastRun));
        long lastRun = _end.Run ?? newestRun;

        if (RestoreSpanCheck.Check(chain, headers, _firstRun, lastRun) is not RestoreSpanProblem.None and var problem)
        {
            string foreignManifests = string.Join(", ", manifests.Where(m => m.Header.ChainId != chain.ChainId).Select(m => $"'{m.Name}'"));

            throw new InvalidOperationException(
                $"The backup chain '{_address}' cannot be restored from run {_firstRun} through run {lastRun}: {GetMessage(problem)}." +
                (problem is RestoreSpanProblem.ManifestOfAnotherChain ? $" These are of another chain: {foreignManifests}." : null));
        }

        if (_end.LiveRepository is { } liveRepository)
        {
            // The check of the runs has seen that there is one.
            var asOf = chain.AsOf!.Value;
            var newest = headers.Where(h => h.LastRun > asOf.Run).MaxBy(h => h.LastRun)?.Newest ?? asOf;
            await ThrowIfChainLacksPartOfAsync(liveRepository, newest, cancellationToken).ConfigureAwait(false);
        }

        // The run of a manifest has committed, also if the manifest is damaged by now.
        long newestCommittedRun = runFiles.Where(f => f.Kind is BackupRunFileKind.Manifest).Select(f => f.Run).Append(newestRun).Max();
        var pendingPlans = runFiles.FindAll(f => f.Kind is BackupRunFileKind.ManifestPlan && f.Run > newestCommittedRun);
        var addedFiles = await CopyPendingPlansAsync(source, pendingPlans, workDirectory, cancellationToken).ConfigureAwait(false);

        var markers = await source.ListMarkersAsync(cancellationToken).ConfigureAwait(false);
        StepHook?.Invoke(RestoreStep.ManifestsCopied, null);

        using var evaluator = new RestoreEvaluator(
            _address.ChainId, new RestoreSpan(_firstRun, lastRun), chain.TrimmedThrough?.Run, markers, workDirectory, EvaluatorOptions, cancellationToken);

        ReadTrimmedFiles(manifests, chain.TrimmedThrough?.Run ?? 0);

        foreach (var (name, file) in manifests.Select(m => (m.Name, m.File)).Concat(addedFiles))
            evaluator.AddManifest(name, OpenRecord(file));

        using var lockFile = CreateDestination();
        StepHook?.Invoke(RestoreStep.DirectoriesCreated, null);

        var result = new RestoreResult(_identity is RestoreIdentity.Replace ? chain.RepositoryId : Guid.NewGuid(), _firstRun, lastRun) {
            MissingFiles = _missingFiles,
            PossiblyMissingFiles = _possiblyMissingFiles,
            FileProblems = _fileProblems,
            Gaps =
            [
                .. RestoreHoleFinder.Find(chain, headers, _damagedRuns)
                    .Select(BackupChainGap.Create),
            ],
        };

        var (hasGroups, heldBytes) = await CopyGroupsAsync(source, evaluator, result, cancellationToken).ConfigureAwait(false);

        if (!hasGroups && chain.Bytes > GetLeftOutBytes(chain, manifests, lastRun))
        {
            throw new BackupTargetException(
                BackupTargetErrorKind.NotFound,
                $"The backup chain '{_address}' has lost all of its files: it records {chain.Bytes} bytes of them and holds none.");
        }

        StepHook?.Invoke(RestoreStep.FilesCompleted, null);

        chain = await CheckChainAgainAsync(source, cancellationToken).ConfigureAwait(false);
        CheckSize(chain, manifests, pendingPlans.Count > 0, heldBytes, result);
        StepHook?.Invoke(RestoreStep.ChainInfoReadAgain, null);

        WriteInfoFile(result.RepositoryId, cancellationToken);
        return result;
    }

    // The span ends at the newest run of the chain, so what the chain lacks of the repository would be missing from the restored one.
    private async ValueTask ThrowIfChainLacksPartOfAsync(FileRepo liveRepository, ChangeSetReference asOf, CancellationToken cancellationToken)
    {
        if (await liveRepository.FindWhatChainLacksAsync(_address, asOf, cancellationToken).ConfigureAwait(false) is not { } lack)
            return;

        throw new InvalidOperationException(
            $"The backup chain '{_address}' does not hold everything that the repository at '{liveRepository.BaseDirectory.PathDisplay}' does, so a restore from " +
            $"it could lose files that the database references. {lack}");
    }

    // Copies every committed manifest that can be used, and notes the runs of the others. An apply that ended between the commit of its manifest and the
    // deletion of its plan has left both, and the plan has the same records, so it takes the place of a manifest that is damaged. The chain is then as of the
    // change set before that of the two. In any other state the plan is one that was left behind and can be that of another change set.
    private async Task<List<RunRecord>> CopyManifestsAsync(
        RestoreSource source, BackupChainInfoFile chain, List<BackupRunFileName> runFiles, IAbsoluteDirectoryPath workDirectory,
        CancellationToken cancellationToken)
    {
        var manifests = new List<RunRecord>();
        var planRuns = runFiles.Where(f => f.Kind is BackupRunFileKind.ManifestPlan).Select(f => f.Run).ToHashSet();

        foreach (var runFile in runFiles.Where(f => f.Kind is BackupRunFileKind.Manifest))
        {
            string key = BackupChainLayout.GetManifestKey(runFile.Run);
            var file = workDirectory.CombineFile(runFile.ToString(), PathOptions.None);
            var manifest = await TryCopyRecordAsync(source, key, runFile.Run, isPlan: false, file, cancellationToken).ConfigureAwait(false);

            if (manifest is null && planRuns.Contains(runFile.Run) && CanPlanTakePlaceOfManifest(chain, runFile.Run))
            {
                manifest = await TryCopyPlanAsync(source, runFile.Run, isPending: false, workDirectory, cancellationToken).ConfigureAwait(false);

                if (manifest is not null && !IsPlanOfManifest(chain, manifest.Header))
                    manifest = null;
            }

            if (manifest is not null)
                manifests.Add(manifest);
            else
                _damagedRuns.Add(runFile.Run);
        }

        return manifests;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the plan of a run, if there is one, can take the place of its manifest that is damaged: the run is ahead of the chain's
    /// <c>chain.info</c>. The plan then has to be the right one (see <see cref="IsPlanOfManifest"/>).
    /// </summary>
    internal static bool CanPlanTakePlaceOfManifest(BackupChainInfoFile chain, long run) => run > chain.AsOf?.Run;

    /// <summary>
    /// Returns <see langword="true"/> if a plan is that of the run that is ahead of the chain's <c>chain.info</c>, and not one of another chain or history.
    /// </summary>
    internal static bool IsPlanOfManifest(BackupChainInfoFile chain, ManifestHeader plan) => plan.ChainId == chain.ChainId && plan.Previous == chain.AsOf;

    // Copies each pending plan, which is one of a run above every run that has committed: what an apply that did not finish has copied belongs to no run that the
    // chain can be restored to. A plan at or below them was left beside its manifest by an interruption.
    private async Task<List<(string Name, IAbsoluteFilePath File)>> CopyPendingPlansAsync(
        RestoreSource source, List<BackupRunFileName> pendingPlans, IAbsoluteDirectoryPath workDirectory, CancellationToken cancellationToken)
    {
        var addedFiles = new List<(string Name, IAbsoluteFilePath File)>();

        foreach (var runFile in pendingPlans)
        {
            if (await TryCopyPlanAsync(source, runFile.Run, isPending: true, workDirectory, cancellationToken).ConfigureAwait(false) is { } plan)
                addedFiles.Add((plan.Name, plan.File));
            else
                _damagedRuns.Add(runFile.Run);
        }

        return addedFiles;
    }

    // Copies a plan and makes a manifest of its records, which is what the evaluator reads: of all of them, or of the added groups alone for a pending one, since
    // what else it says has not happened. Returns null if it is damaged, or is that of another run or chain. Nobody has to take that out, as they have to with a
    // manifest: an apply puts its own in its place.
    private async Task<RunRecord?> TryCopyPlanAsync(
        RestoreSource source, long run, bool isPending, IAbsoluteDirectoryPath workDirectory, CancellationToken cancellationToken)
    {
        string key = BackupChainLayout.GetPlanKey(run);
        string name = new BackupRunFileName(BackupRunFileKind.ManifestPlan, run).ToString();
        var planFile = workDirectory.CombineFile($"{name}.copy", PathOptions.None);

        if (await TryCopyRecordAsync(source, key, run, isPlan: true, planFile, cancellationToken).ConfigureAwait(false) is not { } plan ||
            plan.Header.ChainId != _address.ChainId)
        {
            return null;
        }

        var file = workDirectory.CombineFile(name, PathOptions.None);

        using var stream = OpenRecord(planFile);
        using var reader = ManifestReader.Open(stream, isPlan: true);
        using var manifestStream = file.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
        using var writer = new ManifestWriter(manifestStream, reader.Header);

        Guid? added = null;

        while (reader.TryRead(out var line))
        {
            if (!isPending || line.Kind is ManifestLineKind.Added)
                writer.Write(line);

            // The line of an add comes before that of a deletion.
            if (line.Kind is ManifestLineKind.Added)
                added = line.FileGuid;
            else if (isPending && line.Kind is ManifestLineKind.Deleted && line.FileGuid != added)
                _deletedByPendingPlans[line.FileGuid] = line.Bytes;
        }

        // Nothing reads the byte change of this one.
        writer.Complete(0);
        return plan with { File = file };
    }

    // Copies a manifest or a plan and reads it to its end. Returns null if it is damaged, cannot be read or is that of another run. A manifest of another
    // chain is not damage: it is there by a mistake that can be put right, and the check of the runs refuses every span with it, as the finder of a span does.
    private static async Task<RunRecord?> TryCopyRecordAsync(
        RestoreSource source, string key, long run, bool isPlan, IAbsoluteFilePath file, CancellationToken cancellationToken)
    {
        var stream = file.OpenAsyncStream(FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);

        await using (stream.ConfigureAwait(false))
        {
            return await TryCopyRecordAsync(source, key, run, isPlan, stream, cancellationToken).ConfigureAwait(false) is var (header, bytesChange)
                ? new RunRecord(key, file, header, bytesChange)
                : null;
        }
    }

    /// <summary>
    /// Copies a manifest or a plan to an empty stream and reads it to its end, which is what shows damage. The chain that it names is not looked at.
    /// </summary>
    /// <returns>The header, and by how much the run changed the size of the chain if it is a manifest; or <see langword="null"/> if the file is damaged, cannot be
    /// read or is that of another run.</returns>
    /// <exception cref="BackupTargetException">The target could not be read, or the lease was lost.</exception>
    /// <exception cref="NotSupportedException">A newer version of the library wrote the file.</exception>
    /// <exception cref="IOException">The stream could not be written or read.</exception>
    private static async Task<(ManifestHeader Header, long? BytesChange)?> TryCopyRecordAsync(
        RestoreSource source, string key, long run, bool isPlan, Stream stream, CancellationToken cancellationToken)
    {
        if ((await source.CopyAsync(key, stream, isRetry: false, cancellationToken).ConfigureAwait(false)).Info is null)
            return null;

        return TryReadRecord(run, isPlan, stream);
    }

    /// <summary>
    /// Reads the copy of a manifest or a plan from its start to its end. See <see cref="TryCopyRecordAsync(RestoreSource, string, long, bool, Stream, CancellationToken)"/>.
    /// </summary>
    internal static (ManifestHeader Header, long? BytesChange)? TryReadRecord(long run, bool isPlan, Stream stream)
    {
        stream.Position = 0;

        try
        {
            using var reader = ManifestReader.Open(stream, isPlan: isPlan);

            while (reader.TryRead(out _))
            {
            }

            return reader.Header.LastRun == run ? (reader.Header, isPlan ? null : reader.BytesChange) : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static Stream OpenRecord(IAbsoluteFilePath file)
    {
        return file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);
    }

    // A trim takes the groups of a manifest off the recorded bytes before it deletes them, and deletes the manifest after them. So the manifest of a run that was
    // trimmed, which only an interruption leaves, names the groups that can still be there and are not in the bytes. There is hardly ever more than one.
    private void ReadTrimmedFiles(List<RunRecord> manifests, long trimmedThrough)
    {
        foreach (var manifest in manifests.Where(m => m.Header.LastRun <= trimmedThrough))
        {
            using var stream = OpenRecord(manifest.File);
            using var reader = ManifestReader.Open(stream);

            while (reader.TryRead(out var line))
                (line.Kind is ManifestLineKind.Deleted ? _trimmedFiles : _filesOfTrimmedRuns).Add(line.FileGuid);
        }

        _filesOfTrimmedRuns.ExceptWith(_trimmedFiles);

        foreach (var manifest in manifests.Where(m => m.Header.LastRun > trimmedThrough && _filesOfTrimmedRuns.Count > 0))
        {
            using var stream = OpenRecord(manifest.File);
            using var reader = ManifestReader.Open(stream);

            while (reader.TryRead(out var line))
                _filesOfTrimmedRuns.Remove(line.FileGuid);
        }
    }

    // How many of the bytes that the chain records are of groups that are left out of the restore, by what the manifests say of them. That the chain has lost one
    // of them is no loss to the restore. A group that was added after the run that the chain is as of is not among the bytes yet.
    private long GetLeftOutBytes(BackupChainInfoFile chain, List<RunRecord> manifests, long lastRun)
    {
        var bytes = new Dictionary<Guid, long>();

        foreach (var manifest in manifests)
        {
            using var stream = OpenRecord(manifest.File);
            using var reader = ManifestReader.Open(stream);

            while (reader.TryRead(out var line))
            {
                bool isLeftOut = line.Kind switch {
                    ManifestLineKind.Deleted => line.Run < _firstRun,
                    ManifestLineKind.Added => line.Run > lastRun && line.Run <= chain.AsOf?.Run,
                    _ => false,
                };

                if (isLeftOut && !_trimmedFiles.Contains(line.FileGuid))
                    bytes[line.FileGuid] = line.Bytes;
            }
        }

        foreach (var (fileGuid, size) in _deletedByPendingPlans)
            bytes[fileGuid] = size;

        return bytes.Values.Sum();
    }

    private void ThrowIfBeingDeleted(BackupChainInfoFile chain)
    {
        if (chain.IsBeingDeleted)
            throw new InvalidOperationException($"The backup chain '{_address}' is being deleted, so it cannot be restored from.");
    }

    // What is in a chain goes with it once it has aged out, and what is in a repository is not its own.
    private void ThrowIfDestinationIsInRepository()
    {
        for (var parent = _parentDirectory; parent is not null; parent = parent.ParentDirectory)
        {
            if (new RepoLayout(parent) is { IsRepository: true } or { HasChainInfo: true })
            {
                throw new InvalidOperationException(
                    $"A backup chain cannot be restored to '{_destination.PathDisplay}', which is inside the repository or backup chain '{parent.PathDisplay}'.");
            }
        }
    }

    // The destination has to be empty, but for the lock file once the restore holds it.
    private void ThrowIfDestinationIsUsed(bool isLocked)
    {
        if (!_destination.Exists)
        {
            if (_destination.ParentDirectory!.CombineFile(_destination.Name, PathOptions.None).Exists)
                throw new InvalidOperationException($"A backup chain cannot be restored to '{_destination.PathDisplay}', which is a file.");

            return;
        }

        if (_destination.GetChildEntries().Any(e => !isLocked || e.Name is not FileRepoPaths.RepoLockFileName))
        {
            throw new InvalidOperationException(
                $"A backup chain can only be restored to a directory that is empty or missing, and '{_destination.PathDisplay}' has something in it. If an " +
                "earlier restore was interrupted there, delete what it left first.");
        }
    }

    // The lock keeps a second restore, and an instance that would create a repository there, out of the directory. The empty directory is looked at again
    // under it.
    private RepoLockFile CreateDestination()
    {
        if (!_destination.Exists)
        {
            _destination.Create();
            DurableIO.FlushDirectory(_parentDirectory);

            foreach (var parent in _missingParents)
                DurableIO.FlushDirectory(parent.ParentDirectory!);
        }

        var lockFile = RepoLockFile.Open(_layout.LockFilePath);

        try
        {
            ThrowIfDestinationIsUsed(isLocked: true);
            _layout.CreateDirectories();

            return lockFile;
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    // The lease alone does not keep the chain as it was on a target where a trimmer that stalled can still commit.
    private async Task<BackupChainInfoFile> CheckChainAgainAsync(RestoreSource source, CancellationToken cancellationToken)
    {
        var chain = await source.ReadChainInfoAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfBeingDeleted(chain);

        if (chain.TrimmedThrough?.Run >= _firstRun)
        {
            throw new InvalidOperationException(
                $"The backup chain '{_address}' was trimmed through run {chain.TrimmedThrough.Value.Run} while it was being restored from run {_firstRun}.");
        }

        return chain;
    }

    // Compares what the chain holds, the groups that were left out included but for those that were trimmed, with what it records. That is the only sign of
    // the loss of a file that no manifest names.
    private void CheckSize(BackupChainInfoFile chain, List<RunRecord> manifests, bool hasPendingPlan, long heldBytes, RestoreResult result)
    {
        // The newest manifest is one ahead of chain.info after an interruption.
        long asOf = chain.AsOf!.Value.Run;
        var ahead = manifests.FindAll(m => m.Header.LastRun > asOf);

        if (hasPendingPlan)
        {
            // How many of its groups the apply has copied is not recorded.
            result.SizeCheck = RestoreSizeCheck.NotCheckedUnfinishedBackup;
            return;
        }

        // A plan that was read in the place of its manifest does not have the change.
        if (_damagedRuns.Exists(run => run > asOf) || ahead.Exists(m => m.BytesChange is null))
        {
            result.SizeCheck = RestoreSizeCheck.NotCheckedDamagedRecord;
            return;
        }

        long recordedBytes = chain.Bytes + ahead.Sum(m => m.BytesChange!.Value);
        result.MissingBytes = Math.Max(0, recordedBytes - heldBytes);

        if (result.MissingBytes > 0)
        {
            result.SizeCheck = RestoreSizeCheck.BytesMissing;
        }
        else if (_damagedRuns.Exists(run => run <= chain.TrimmedThrough?.Run))
        {
            // It named the groups that a trim has left, which are among the bytes that are held and can stand for others that are lost.
            result.SizeCheck = RestoreSizeCheck.NotCheckedDamagedRecord;
        }
        else
        {
            result.SizeCheck = heldBytes == recordedBytes ? RestoreSizeCheck.Passed : RestoreSizeCheck.MoreThanRecorded;
        }
    }

    // Once the file has its name the directory is a repository, so a failure after that takes it away again.
    private void WriteInfoFile(Guid repositoryId, CancellationToken cancellationToken)
    {
        InfoFile.CreateNewForRestore(repositoryId, Time.GetUtcNow().UtcDateTime).WriteTemporary(_destination);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            InfoFile.MoveIntoPlace(_destination, StepHook is { } hook ? () => hook(RestoreStep.InfoFileMoved, null) : null, AccessWait);
        }
        catch
        {
            _layout.InfoFilePath.TryDelete(out _);
            throw;
        }
    }

    // A manifest or a plan as a local file that was read to its end. By how much the run changed the size of the chain is only known from a manifest.
    private sealed record RunRecord(string Name, IAbsoluteFilePath File, ManifestHeader Header, long? BytesChange);
}
