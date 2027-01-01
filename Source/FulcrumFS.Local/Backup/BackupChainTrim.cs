using System.Runtime.ExceptionServices;
using System.Text;

namespace FulcrumFS.Backup;

/// <summary>
/// The trim of one chain through its writer: what has expired goes, and a closed chain that has aged out is removed whole (the plan's 10.5). What has expired is
/// decided by <see cref="BackupTrimDecision"/>. One instance makes one trim.
/// </summary>
/// <remarks>
/// <para>
/// <b>It goes by what the chain records,</b> so a caller that has a policy writes its values to the chain first. It is never made on a target that trims its chains
/// by itself (<see cref="BackupTarget.TrimsItself"/>).</para>
/// <para>
/// <b>The steps,</b> with the lease held all the while:</para>
/// <list type="number">
/// <item>If the chain has the mark that it is being deleted, its removal goes on, and that is all.</item>
/// <item>What an interrupted trim has left is finished: for each manifest up to the run that the chain is trimmed through, the groups that its <c>D</c> records name
/// are deleted, that is flushed, and then the manifest is deleted. It takes no look at the time, since <c>chain.info</c> says already that they have expired.</item>
/// <item>The clock is looked at, and every manifest is read whole. Without a validated time the trim ends here.</item>
/// <item>A closed chain that has aged out, and none of whose manifests is damaged, is marked as being deleted, in a commit of <c>chain.info</c>, and then removed.</item>
/// <item>For each manifest that has expired, the oldest first: the sizes of the groups that its <c>D</c> records name are added up from a listing of each;
/// <c>chain.info</c> is committed, as trimmed through the run and with its bytes less that sum; the groups are deleted, that is flushed, and the manifest is
/// deleted.</item>
/// <item><c>chain.info</c> gets the record "sealed before" and the time of a close where they are missing.</item>
/// </list>
/// <para>
/// <b>An interruption leaves one of these,</b> all of which a restore reads as they are and the next trim goes on from:</para>
/// <list type="bullet">
/// <item>before the commit for a run, a chain that is not trimmed through that run, with everything that it had;</item>
/// <item>after it, a chain that says that it is, beside the manifest of the run. Of the groups that this names any part can be gone, and none is in the bytes any
/// more. A restore leaves these groups out, by the records of that manifest, and does not count them in its comparison of the sizes;</item>
/// <item>the same without the manifest, whose groups have all gone by then: the flush between the two makes sure of that, since a target keeps no order without one.
/// Nothing else would name a group that came back, and it would stay for good and look live;</item>
/// <item>after the mark, a chain that no restore accepts, of which any part but <c>chain.info</c> can be gone.</item>
/// </list>
/// <para>
/// <b>The bytes of a group are subtracted once,</b> with the first manifest that names it, though more than one can: a run that follows an interrupted one reports its
/// deletions again. Once the group has gone the listing does not have it. What a manifest names that had to stay, because a key could not be deleted, is not counted
/// again. Entries that no backup puts are deleted with their group and were never in the bytes.</para>
/// <para>
/// <b>An apply that was interrupted</b> has noted in its plan how large the groups of its change set were, and its manifest says by how much they have changed since. So
/// the groups that its plan has a <c>D</c> record of are deleted and not subtracted: the apply does that when it goes on. Until then the chain records them, which costs
/// nothing but that its total is too high by them, for good if the apply never goes on. A plan that cannot be read does not say what it names, so nothing is trimmed
/// beside it (<see cref="BackupTrimResult.RunHeldByApply"/>); the next apply reads it or replaces it. A plan can also have counted a group that it has no record of: a
/// run can report that a variant changed of a file whose deletion an earlier run has reported. That cannot be seen here, so its bytes are subtracted, and the apply that
/// goes on by such a plan counts the chain anew.</para>
/// <para>
/// <b>An apply that finds what an interrupted trim has left</b> finishes that before it copies anything, and leaves every group alone that a manifest still names which
/// could not be finished (see <see cref="FinishInterruptedAsync"/>). It could bring a group back otherwise that the next trim, which goes by that manifest, would
/// delete again. The limit of it is a manifest that is damaged: nobody knows what it names. If a later run reports one of these deletions again, the bytes of the group
/// can be wrong from then on.</para>
/// <para>
/// <b>Known limits.</b> None of them makes anything go too early:</para>
/// <list type="bullet">
/// <item>A plan that is damaged after a trim has gone by it is replaced by one that knows nothing of the trimmed groups. The total stays too high by them for
/// good.</item>
/// <item>If three runs report the same deletion, a trim through the first comes before the apply of the third, and one through the second after it, the copy that the
/// third has brought goes with the second. A restore then gives the file as missing, although its deletion has expired. The bytes are exact.</item>
/// <item>A resumed apply tells a trimmed group from one that the chain has lost by the change sets that the repository still has. For a group that could be moved to the
/// retained directory only later its own can be gone: the copy that is made again then has no add, and looks live to a restore that ends before the run of that
/// apply.</item>
/// <item>On an S3-style target the commit of a manifest can arrive after the lease has passed on, beside a trim that took its apply for unfinished or for not begun. The
/// total can be inexact from then on.</item>
/// </list>
/// <para>
/// <b>An open chain that got nothing since its base is left as it is.</b> It has nothing that could expire, since the manifest of a base names no file. And the
/// repository may not have noted yet that the base is complete: it then makes the base again in the same chain, and an attempt that finds a <c>chain.info</c> that the
/// base has not written stops the target (see <see cref="BackupBaseFile"/>). Once the chain has a later run, or was trimmed, the repository has its cursor.</para>
/// <para>
/// <b>What cannot be used of the chain</b> does not fail the trim. From a damaged manifest on nothing expires, and a key that cannot be deleted keeps its manifest. A
/// failure of a call to the target ends the trim with its exception, also where it is only the manifest of an interrupted trim that cannot be reached. So does a
/// <see cref="BackupTargetErrorKind.Conflict"/>, which says that somebody else has written <c>chain.info</c>: nothing more may be done with the chain through this
/// writer then.</para>
/// </remarks>
internal sealed class BackupChainTrim
{
    private const string WorkDirectoryPrefix = "fulcrumfs-trim-";

    private readonly BackupChainWriter _writer;
    private readonly BackupChainInfoObject _info;
    private readonly BackupWorkFiles _files;
    private readonly CancellationToken _cancellationToken;

    // It copies an object with a check of what arrives, and tells one that is damaged from a target that cannot be read.
    private readonly RestoreSource _source;

    private readonly List<BackupUnreadableRun> _damagedRuns = [];

    // The files whose groups are not to be subtracted: a manifest of a run that the chain is trimmed through names them and had to stay, or the plan of an apply that was
    // interrupted does.
    private readonly HashSet<Guid> _uncountedFiles = [];

    // The keys that could not be deleted.
    private readonly HashSet<string> _failedKeys = new(StringComparer.Ordinal);

    private BackupDeleteFailure? _firstFailure;
    private int _trimmedManifests;
    private long _trimmedBytes;
    private long _finishedManifests;
    private long _deletedGroups;

    // Whether a manifest was deleted since the last flush.
    private bool _needsFlush;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupChainTrim"/> class for a chain whose writer is open.
    /// </summary>
    /// <param name="writer">The writer, which the caller disposes.</param>
    /// <param name="info">The <c>chain.info</c> of the chain, read through that writer. The trim replaces it, and leaves it as the chain has it.</param>
    /// <param name="files">The local files of the trim, which the caller disposes.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public BackupChainTrim(BackupChainWriter writer, BackupChainInfoObject info, BackupWorkFiles files, CancellationToken cancellationToken)
    {
        _writer = writer;
        _info = info;
        _files = files;
        _cancellationToken = cancellationToken;
        _source = new RestoreSource(writer, info.Address);
    }

    /// <summary>
    /// Trims a chain that nobody has open: for a chain-level call, and for the closed chains of a repository.
    /// </summary>
    /// <param name="target">The target. It is not one that trims its chains by itself.</param>
    /// <param name="address">The chain.</param>
    /// <param name="options">What the caller adds.</param>
    /// <param name="waitsForLease">Whether a lease that is held is waited for and tried once more (see <see cref="BackupChainLease"/>), for a caller that has no next
    /// time.</param>
    /// <param name="timeProvider">The clock of that wait.</param>
    /// <param name="workDirectory">An existing directory for the local files, or <see langword="null"/> for that of the system. They are in a directory of their
    /// own there, which is deleted at the end.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>What was done, or <see langword="null"/> if the target has no such chain.</returns>
    /// <exception cref="NotSupportedException">The target trims its chains by itself, or a newer version of the library wrote the <c>chain.info</c>. Nothing was
    /// changed, unless that was written over the one that the trim had read.</exception>
    /// <exception cref="InvalidDataException">The <c>chain.info</c> is damaged or is that of another chain. As above.</exception>
    /// <exception cref="BackupTargetException">Another writer holds the chain (<see cref="BackupTargetErrorKind.LeaseHeld"/>), and nothing was changed; or the
    /// target failed in another way. The next trim goes on.</exception>
    /// <exception cref="IOException">A local file could not be written.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. The next trim goes on.</exception>
    public static async Task<BackupTrimResult?> TrimChainAsync(
        BackupTarget target, BackupChainAddress address, BackupTrimOptions options, bool waitsForLease, TimeProvider timeProvider,
        IAbsoluteDirectoryPath? workDirectory, CancellationToken cancellationToken)
    {
        if (target.TrimsItself)
            throw new NotSupportedException("The backup target trims its chains by itself.");

        BackupChainWriter writer;

        try
        {
            writer = waitsForLease
                ? await BackupChainLease.OpenWriterWaitingAsync(target, address, timeProvider, cancellationToken).ConfigureAwait(false)
                : await target.OpenWriterAsync(address, BackupChainOpenMode.Existing, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
            return null;
        }

        await using (writer.ConfigureAwait(false))
        {
            if (await BackupChainInfoObject.TryReadAsync(writer, address, cancellationToken).ConfigureAwait(false) is not { } info)
                return null;

            using var files = new BackupWorkFiles(workDirectory, WorkDirectoryPrefix);

            try
            {
                return await new BackupChainTrim(writer, info, files, cancellationToken).RunAsync(options).ConfigureAwait(false);
            }
            catch (BackupTargetStoppedException ex) when (ex.InnerException is InvalidDataException or NotSupportedException)
            {
                // Nobody has a target to stop here. Somebody else has written a chain.info over the one that was read, and it is none.
                ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
        }
    }

    /// <summary>
    /// Finishes what an interrupted trim has left, and nothing else, for an apply that is about to begin. It is called on a chain that is not being deleted.
    /// </summary>
    /// <param name="canDelete">Whether anything may be deleted. On a target that trims its chains by itself it may not, and is only looked at.</param>
    /// <returns>The files that are still named by a manifest of a run that the chain is trimmed through. Their groups are not in the bytes of the chain, and the next trim
    /// deletes what is there of them, so the apply leaves them alone.</returns>
    /// <exception cref="BackupTargetException">A call to the target failed, or such a manifest cannot be reached: what it names is not known.</exception>
    /// <exception cref="IOException">A local file could not be written.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<IReadOnlySet<Guid>> FinishInterruptedAsync(bool canDelete)
    {
        var (manifests, _) = await ListRunFilesAsync().ConfigureAwait(false);

        await FinishAsync(manifests, _info.File.TrimmedThrough?.Run ?? 0, canDelete).ConfigureAwait(false);
        await FlushIfNeededAsync().ConfigureAwait(false);

        return _uncountedFiles;
    }

    /// <summary>
    /// Makes the trim.
    /// </summary>
    /// <param name="options">What the caller adds.</param>
    /// <returns>What was done. The trim has come to its end, whatever kept it from doing more.</returns>
    /// <exception cref="BackupTargetStoppedException">Somebody else has written a <c>chain.info</c> that cannot be read as that of the chain.</exception>
    /// <exception cref="BackupTargetException">A call to the target failed. The next trim goes on.</exception>
    /// <exception cref="IOException">A local file could not be written.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. The next trim goes on.</exception>
    public async Task<BackupTrimResult> RunAsync(BackupTrimOptions options)
    {
        if (_info.File.IsBeingDeleted)
            return await RemoveChainAsync().ConfigureAwait(false);

        long leftThrough = Math.Min(_info.File.TrimmedThrough?.Run ?? 0, options.Limits.TrimmedThroughRun ?? long.MaxValue);
        var (manifests, plans) = await ListRunFilesAsync().ConfigureAwait(false);

        await FinishAsync(manifests, leftThrough, canDelete: true).ConfigureAwait(false);

        var result = await RunAsync(options, manifests.FindAll(r => r > leftThrough), plans).ConfigureAwait(false);

        // SEAM (the plan's 10.4, slice C8): the merge of manifests comes here, whatever the trim came to but for a removal and an end by the caller. The commits and
        // deletions of the trim are its own, and _info has the chain.info to go by.
        await FlushIfNeededAsync().ConfigureAwait(false);
        return result;
    }

    private async Task<BackupTrimResult> RunAsync(BackupTrimOptions options, List<long> manifests, List<long> plans)
    {
        // An open chain that got nothing since its base (see the remarks of the type).
        if (_info.File is { Closing: null, TrimmedThrough: null } && (_info.File.AsOf is not { } asOf || manifests.TrueForAll(r => r == asOf.Run)))
            return GetResult();

        var now = await options.LookAtTime(_info.File, _cancellationToken).ConfigureAwait(false);
        var decision = new BackupTrimDecision(_info.File, now.UtcNow, now.ValidatedBy, options.Limits);

        if (!decision.IsTimeValidated)
            return GetResult() with { IsSkipped = true, NotValidated = now.NotValidated };

        var (expired, end) = await DecideAsync(decision, manifests, options.GetTimeReceived).ConfigureAwait(false);

        if (end.IsChainExpired)
        {
            if (!await CanGoOnAsync(options, BackupTrimStepKind.RemoveChain).ConfigureAwait(false))
                return GetResult() with { IsEndedByCaller = true };

            await _info.CommitAsync(_info.File with { IsBeingDeleted = true }, _cancellationToken).ConfigureAwait(false);
            return await RemoveChainAsync().ConfigureAwait(false);
        }

        long? heldRun = null;

        if (expired.Count > 0 && !await TryReadPendingPlansAsync(plans, manifests).ConfigureAwait(false))
            heldRun = expired[0].Time.Run;

        foreach (var manifest in heldRun is null ? expired : [])
        {
            if (!await TrimAsync(manifest, options).ConfigureAwait(false))
                return GetResult() with { IsEndedByCaller = true };
        }

        bool isEnded = !await RecordTimesAsync(options, end, isAllTrimmed: heldRun is null).ConfigureAwait(false);

        return GetResult() with
        {
            IsEndedByCaller = isEnded,
            RunHeldByApply = heldRun ?? end.UnfinishedRun,
            TimeThatKeepsChain = end.TimeThatKeepsChain,
            IsTimeBeforeNewestRun = end.IsTimeBeforeNewestRun,
        };
    }

    // The runs of the manifests and of the plans, each in ascending order.
    private async ValueTask<(List<long> Manifests, List<long> Plans)> ListRunFilesAsync()
    {
        var manifests = new List<long>();
        var plans = new List<long>();

        await foreach (var name in BackupTargetWork.ListBackupsAsync(_writer, _cancellationToken).ConfigureAwait(false))
            (name.Kind is BackupRunFileKind.Manifest ? manifests : plans).Add(name.Run);

        return (manifests, plans);
    }

    private async ValueTask FinishAsync(List<long> manifests, long throughRun, bool canDelete)
    {
        foreach (long run in manifests.TakeWhile(r => r <= throughRun))
        {
            // One that cannot be reached ends this. Nobody could say which groups are not in the bytes, and it is there again in the next moment.
            if (await TryReadAsync(BackupChainLayout.GetManifestKey(run), run, isPlan: false, isRequired: true).ConfigureAwait(false) is not { } manifest)
            {
                // It stays: without it nothing would tell that there can be groups which are not in the bytes.
                continue;
            }

            if (canDelete)
            {
                var (keys, groups, _) = await ListDeletedGroupsAsync(manifest.File).ConfigureAwait(false);

                if (await DeleteGroupsAsync(run, manifest.File, keys, groups).ConfigureAwait(false))
                    _finishedManifests++;
            }
            else
            {
                _uncountedFiles.UnionWith(ReadDeletedFiles(manifest.File));
            }

            _files.Delete(manifest.File);
        }
    }

    // Goes through the manifests and returns those that have expired, as local files, in the order of their runs, each with the time to record with it.
    private async ValueTask<(List<ExpiredManifest> Expired, BackupTrimEnd End)> DecideAsync(
        BackupTrimDecision decision, List<long> manifests, Func<ManifestHeader, DateTime?>? getTimeReceived)
    {
        var expired = new List<ExpiredManifest>();
        var waiting = new Queue<(long Run, IAbsoluteFilePath File)>();

        foreach (long run in manifests)
        {
            if (await TryReadAsync(BackupChainLayout.GetManifestKey(run), run, isPlan: false).ConfigureAwait(false) is { } manifest)
            {
                waiting.Enqueue((run, manifest.File));
                Expire(decision.Add(manifest.Header, getTimeReceived?.Invoke(manifest.Header)));
            }
            else
            {
                Expire(decision.AddDamaged(run));
            }

            // Their headers are all that still matters.
            while (decision.IsDecided && waiting.TryDequeue(out var other))
                _files.Delete(other.File);
        }

        var end = decision.Complete();
        Expire(end.Expired);

        return (expired, end);

        void Expire(BackupRunBound? through)
        {
            while (waiting.TryPeek(out var next) && next.Run <= through?.Run)
                expired.Add(new ExpiredManifest(new BackupRunBound(next.Run, through.Value.Time), waiting.Dequeue().File));
        }
    }

    // Notes the files that were deleted by the plans of applies that were interrupted. A plan at or below the newest run of the chain means nothing. Returns false if one
    // cannot be read, for whatever reason: the next apply can be able to, and then goes on by it.
    private async ValueTask<bool> TryReadPendingPlansAsync(List<long> plans, List<long> manifests)
    {
        long newestRun = Math.Max(_info.File.AsOf?.Run ?? 0, manifests.LastOrDefault());

        foreach (long run in plans.Where(r => r > newestRun))
        {
            if (await TryReadAsync(BackupChainLayout.GetPlanKey(run), run, isPlan: true).ConfigureAwait(false) is not { } plan)
                return false;

            _uncountedFiles.UnionWith(ReadDeletedFiles(plan.File, isPlan: true));
            _files.Delete(plan.File);
        }

        return true;
    }

    // Returns false if the caller has ended the trim.
    private async ValueTask<bool> TrimAsync(ExpiredManifest manifest, BackupTrimOptions options)
    {
        var (keys, groups, bytes) = await ListDeletedGroupsAsync(manifest.File).ConfigureAwait(false);

        if (!await CanGoOnAsync(options, BackupTrimStepKind.TrimRun, manifest.Time).ConfigureAwait(false))
            return false;

        var info = _info.File;

        // A service that goes by a lower run of its own comes to runs that the chain is trimmed through already, and whose bytes have been subtracted.
        if (!(manifest.Time.Run <= info.TrimmedThrough?.Run))
        {
            // Nothing is deleted before the chain says that it is trimmed: it would still accept a restore that needs what is gone.
            await _info.CommitAsync(info with { TrimmedThrough = manifest.Time, Bytes = Math.Max(0, info.Bytes - bytes) }, _cancellationToken)
                .ConfigureAwait(false);

            _needsFlush = false;
            _trimmedBytes += info.Bytes - _info.File.Bytes;
        }

        _trimmedManifests++;
        await DeleteGroupsAsync(manifest.Time.Run, manifest.File, keys, groups).ConfigureAwait(false);
        _files.Delete(manifest.File);

        return true;
    }

    // Lists the groups of the files that were deleted by the records of a manifest. Returns a local file of their keys, the number of groups that are there, and the sum
    // of the lengths that are among the bytes of the chain.
    private async ValueTask<(IAbsoluteFilePath Keys, long Groups, long Bytes)> ListDeletedGroupsAsync(IAbsoluteFilePath manifest)
    {
        long groups = 0;
        long bytes = 0;
        var stream = _files.Create(out var keys);

        await using (stream.ConfigureAwait(false))
        {
            using var writer = new BinaryWriter(new BufferedStream(stream), Encoding.UTF8, leaveOpen: false);

            foreach (var fileGuid in ReadDeletedFiles(manifest))
            {
                bool isThere = false;

                await foreach (var info in _writer.ListAsync(BackupChainLayout.GetGroupKey(fileGuid) + "/", _cancellationToken).ConfigureAwait(false))
                {
                    isThere = true;
                    writer.Write(info.Key);

                    if (BackupChainBytes.Counts(info) && !_uncountedFiles.Contains(fileGuid))
                        bytes += info.Length;
                }

                if (isThere)
                    groups++;
            }
        }

        return (keys, groups, bytes);
    }

    // Deletes the groups of a run that the chain is trimmed through, and its manifest once they have gone for good. Returns false if something had to stay.
    private async ValueTask<bool> DeleteGroupsAsync(long run, IAbsoluteFilePath manifest, IAbsoluteFilePath keys, long groups)
    {
        bool isComplete = true;
        var groupsLeft = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var failures in _writer.TryDeleteAllAsync(ReadKeys(keys), _cancellationToken).ConfigureAwait(false))
        {
            isComplete &= failures.Count is 0;
            groupsLeft.UnionWith(failures.Select(f => f.Key[..f.Key.LastIndexOf('/')]));
            NoteFailures(failures);
        }

        _deletedGroups += groups - groupsLeft.Count;
        _files.Delete(keys);

        // Also where nothing was there to be deleted: that can be what a flush that failed was to make durable.
        await _writer.FlushAsync(_cancellationToken).ConfigureAwait(false);
        _needsFlush = false;

        if (isComplete)
        {
            _needsFlush = true;
            var failures = await _writer.DeleteAsync([BackupChainLayout.GetManifestKey(run)], _cancellationToken).ConfigureAwait(false);
            isComplete = failures.Count is 0;
            NoteFailures(failures);
        }

        if (!isComplete)
            _uncountedFiles.UnionWith(ReadDeletedFiles(manifest));

        return isComplete;
    }

    // Writes what the trim records of the current time, here alone: the record "sealed before", by which runs expire, and the time of a close, by which the chain is removed
    // whole. The time can be too early though it was validated: a machine that was paused goes on with the clock that it had, and nothing shows that before the clock is
    // set or the source is asked again. By the length of the pause, those runs or that chain then go too early. What to do about it is not decided; it would be done here, and
    // where the trim takes the current time.
    //
    // Returns false if the caller has ended the trim.
    private async ValueTask<bool> RecordTimesAsync(BackupTrimOptions options, BackupTrimEnd end, bool isAllTrimmed)
    {
        var info = _info.File;

        // Runs that have expired and are still there go by the record that the chain has. With a new one they would look new.
        if (isAllTrimmed && end.NewSealedBefore is { } sealedBefore)
            info = info with { SealedBefore = sealedBefore };

        if (end.NewCloseTime is { } closeTime)
            info = info with { Closing = new BackupChainClosing(info.Closing?.Run, closeTime) };

        if (info == _info.File)
            return true;

        if (!await CanGoOnAsync(options, BackupTrimStepKind.RecordTimes).ConfigureAwait(false))
            return false;

        await _info.CommitAsync(info, _cancellationToken).ConfigureAwait(false);
        _needsFlush = false;

        return true;
    }

    private async Task<BackupTrimResult> RemoveChainAsync()
    {
        await _writer.DeleteChainAsync(_cancellationToken).ConfigureAwait(false);
        _needsFlush = false;

        return GetResult() with { IsChainRemoved = true };
    }

    private async ValueTask FlushIfNeededAsync()
    {
        if (!_needsFlush)
            return;

        await _writer.FlushAsync(_cancellationToken).ConfigureAwait(false);
        _needsFlush = false;
    }

    private async ValueTask<bool> CanGoOnAsync(BackupTrimOptions options, BackupTrimStepKind kind, BackupRunBound? expired = null)
    {
        return options.CanGoOn is not { } canGoOn || await canGoOn(new BackupTrimStep(kind, expired), _cancellationToken).ConfigureAwait(false);
    }

    private void NoteFailures(IReadOnlyList<BackupDeleteFailure> failures)
    {
        foreach (var failure in failures)
        {
            _firstFailure ??= failure;
            _failedKeys.Add(failure.Key);
        }
    }

    private BackupTrimResult GetResult() => new()
    {
        Chain = _info.File,
        TrimmedManifests = _trimmedManifests,
        TrimmedBytes = _trimmedBytes,
        FinishedManifests = _finishedManifests,
        DeletedGroups = _deletedGroups,
        DamagedRuns = [.. _damagedRuns],
        FailedDeletions = _failedKeys.Count,
        FirstFailedDeletion = _firstFailure,
    };

    // Copies a manifest or a plan to a local file and reads it to its end. Returns null if it cannot be used: it is damaged, or is that of another run or chain
    // or of a newer version, or it alone cannot be read. For a manifest that is noted with the reason. If it is required, one that cannot be reached is a
    // failure of the target.
    private async ValueTask<(IAbsoluteFilePath File, ManifestHeader Header)?> TryReadAsync(string key, long run, bool isPlan, bool isRequired = false)
    {
        var stream = _files.Create(out var file);
        RestoreCopy copy;

        await using (stream.ConfigureAwait(false))
            copy = await _source.CopyAsync(key, stream, isRetry: false, _cancellationToken).ConfigureAwait(false);

        if (isRequired && copy.Failure is { Kind: BackupTargetErrorKind.Unreachable } failure)
        {
            string message =
                $"'{key}' of the backup chain '{_info.Address}' cannot be read. It says which expired files an interrupted trim has still to delete, so nothing is backed " +
                $"up to the chain or trimmed in it before it can be read. If that lasts, as on a damaged part of a disk, delete this file from the target. {failure.Message}";

            throw new BackupTargetException(failure.Kind, message, failure);
        }

        // Content that is not what the target says it is, twice, is damage like any other.
        Exception? problem = copy.Failure is { Kind: BackupTargetErrorKind.Mismatch } mismatch
            ? new InvalidDataException(mismatch.Message, mismatch)
            : copy.Failure;

        if (problem is null)
        {
            try
            {
                return (file, ReadHeader(file, key, run, isPlan));
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                problem = ex;
            }
        }

        _files.Delete(file);

        if (!isPlan)
            _damagedRuns.Add(new BackupUnreadableRun(run, problem));

        return null;
    }

    private ManifestHeader ReadHeader(IAbsoluteFilePath file, string key, long run, bool isPlan)
    {
        using var stream = BackupWorkFiles.OpenRead(file);
        using var reader = ManifestReader.Open(stream, isPlan: isPlan);
        reader.Verify();

        return reader.Header.LastRun == run && reader.Header.ChainId == _info.File.ChainId
            ? reader.Header
            : throw new InvalidDataException($"'{key}' of the backup chain '{_info.Address}' is the record of another run or of another chain.");
    }

    // The files that a manifest or a plan has a D record of, each once, in their order.
    private static IEnumerable<Guid> ReadDeletedFiles(IAbsoluteFilePath file, bool isPlan = false)
    {
        using var stream = BackupWorkFiles.OpenRead(file);
        using var reader = ManifestReader.Open(stream, isPlan: isPlan);
        Guid? last = null;

        while (reader.TryRead(out var line))
        {
            if (line.Kind is not ManifestLineKind.Deleted || line.FileGuid == last)
                continue;

            last = line.FileGuid;
            yield return line.FileGuid;
        }
    }

    private static IEnumerable<string> ReadKeys(IAbsoluteFilePath keys)
    {
        using var stream = BackupWorkFiles.OpenRead(keys);
        using var reader = new BinaryReader(new BufferedStream(stream), Encoding.UTF8, leaveOpen: false);

        for (long length = stream.Length; reader.BaseStream.Position < length;)
            yield return reader.ReadString();
    }

    // A manifest that has expired, as a local file, with its last run and the time to record with it.
    private sealed record ExpiredManifest(BackupRunBound Time, IAbsoluteFilePath File);
}
