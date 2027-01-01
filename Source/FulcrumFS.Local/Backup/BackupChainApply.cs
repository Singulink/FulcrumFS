namespace FulcrumFS.Backup;

/// <summary>
/// One pass over a chain, through the writer that is open on it: the check of the chain, the values of the policy, and the apply of every change set after the
/// cursor up to the last one of the pass (the plan's 10.3). For a target that has no cursor yet the base of its chain is made first (see
/// <see cref="MakeBaseAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is written before the check is over.</b> It compares the chain with the cursor, with the policy, with every change set that the pass is to
/// apply, and with the manifests and plans that the chain has after the run it is as of. A chain that fails it is left as it is
/// (<see cref="BackupTargetStoppedException"/>).</para>
/// <para>
/// <b>Once a pass may have applied a run number, that number never names another change set in the same history of the repository.</b> The seal takes a number
/// again only if no change set file of that number was moved into place, so no apply can have begun for it. So a manifest or a complete plan that is not that of
/// the next change set is from a history that was given up, as that of a primary that was set back to an earlier state. What was done under it stays in the
/// chain, and no change set of this history names it: the chain differs from the repository for good, and the target is stopped. The plan stays as well, and says
/// to whoever reads the chain which files may not be settled.</para>
/// <para>
/// <b>What that does not find.</b> A plan that cannot be read says nothing of whose it was, and is replaced. A target shows a commit whole or not at all, so it was
/// complete once and was damaged later, and files can have been copied under it: they count as old ones, so a restore to an earlier run gives them as live. And a
/// repository that was set back to a state after the seal of the next change set has that change set under the same ID: its apply is gone on with, and a variant
/// that differs between that state and what was copied stays as it was copied. Nothing can tell, so whoever sets a repository back has to start new chains.
/// </para>
/// <para>
/// <b>The apply of a change set</b> commits a plan, copies the groups, puts the indeterminate markers, commits the manifest, deletes the markers that the
/// manifest ends and the plan, replaces <c>chain.info</c>, and last writes the cursor. Each step can be made again, and an apply that was interrupted is gone
/// on with by what the chain holds: its plan, its manifest, or a <c>chain.info</c> that is one change set ahead of the cursor. The files on the way are local
/// ones (see <see cref="BackupWorkFiles"/>), so nothing is held in memory for each file of a change set but the indeterminate ones and those with damage.</para>
/// <para>
/// <b>A chain of deleted files only</b> goes through the same steps. <see cref="BackupContentRules"/> says in what it differs.</para>
/// </remarks>
internal sealed partial class BackupChainApply
{
    private const int MaxCommitAttempts = 3;

    private readonly BackupTargetWork _work;
    private readonly RepoOwner _owner;
    private readonly BackupTarget _target;
    private readonly BackupTargetPass _pass;
    private readonly BackupChainWriter _writer;
    private readonly CancellationToken _cancellationToken;
    private readonly BackupContentRules _rules;

    private BackupCursorFile _cursor;
    private BackupChainInfoObject _info = null!;

    // The files whose groups a trim that was interrupted has still to delete, by a manifest that it has left. They are not in the bytes of the chain. Their deletion is older
    // than the retention, whatever a later run says of them, so the applies leave them alone: no copy, no record and no bytes.
    private IReadOnlySet<Guid> _filesOfTrim = new HashSet<Guid>();

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupChainApply"/> class.
    /// </summary>
    /// <param name="work">The work on the targets, which has the settings.</param>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="target">The target.</param>
    /// <param name="pass">The pass.</param>
    /// <param name="writer">The writer of the chain, which the caller disposes.</param>
    /// <param name="cursor">The cursor of the target, or the one that the base of its chain is to leave, for a pass that makes it.</param>
    /// <param name="cancellationToken">The token of the pass.</param>
    public BackupChainApply(
        BackupTargetWork work, RepoOwner owner, BackupTarget target, BackupTargetPass pass, BackupChainWriter writer, BackupCursorFile cursor,
        CancellationToken cancellationToken)
    {
        _work = work;
        _owner = owner;
        _target = target;
        _pass = pass;
        _writer = writer;
        _cursor = cursor;
        _cancellationToken = cancellationToken;
        _rules = new BackupContentRules(pass.Target.Content);
    }

    /// <summary>
    /// Makes the pass over a chain whose base is complete.
    /// </summary>
    /// <exception cref="BackupTargetStoppedException">The chain failed the check, or holds a manifest or a plan that is not this repository's.</exception>
    /// <exception cref="BackupTargetException">A call to the target failed. What was done is gone on with by the next pass.</exception>
    /// <exception cref="IOException">The repository could not be read, or a local file could not be written.</exception>
    /// <exception cref="OperationCanceledException">The pass was cancelled.</exception>
    public async Task RunAsync()
    {
        _info = await OpenInfoAsync().ConfigureAwait(false);

        var changeSets = ReadChangeSetHeaders();
        bool isCursorBehind = _info.File.AsOf != _cursor.AsOf;

        // An apply that was interrupted before it wrote the cursor.
        if (isCursorBehind && (changeSets.Count is 0 || _info.File.AsOf != changeSets[0].Reference))
        {
            throw Stop(
                $"The chain is as of the change set '{_info.File.AsOf}', and the repository expects '{_cursor.AsOf}'" +
                (changeSets.Count is 0 ? "." : $" or '{changeSets[0].Reference}'."));
        }

        var pending = changeSets.Skip(isCursorBehind ? 1 : 0).ToList();

        using (var files = new BackupWorkFiles(_owner.Temp, _cursor.ChainId))
        {
            // An apply that was interrupted after it committed the manifest. It is looked at before anything is written, and finished before anything else is
            // done.
            var manifest = await CheckBackupsAsync(files, pending.FirstOrDefault()).ConfigureAwait(false);

            if (isCursorBehind)
                await WriteCursorAsync(changeSets[0].Reference).ConfigureAwait(false);

            if (_pass.Position.Base?.ChainId == _cursor.ChainId)
                await _pass.RemoveBaseAsync().ConfigureAwait(false);

            Report();

            if (manifest is not null)
            {
                await FinishAsync(pending[0], manifest).ConfigureAwait(false);
                pending.RemoveAt(0);
            }
        }

        if (_info.File.WithPolicyValues(_pass.Policy) is var info && info != _info.File)
            await WriteInfoAsync(info).ConfigureAwait(false);

        // SEAM (the plan's 7.1 and 10.5, phase 5): the trim, here, after the check and the values of the policy and before the apply, so that it frees the
        // space that the apply needs. It is left to a target for which _target.TrimsItself is set. It is made by a BackupChainTrim on _writer and _info, with the look
        // at the clock of _owner.LookAtTimeForTrimAsync, and BackupTrimOptions.CanGoOn has the place of the questions whether the policy is still the one of this
        // pass and whether the instance still owns the repository.

        // Also in a pass that makes no trim, and after one that is made, for what that has left: this has to stay below it, and looks at the chain anew. An apply could copy
        // a group again that the trim has deleted, and the next trim would go by the manifest that was left and delete it once more, after its bytes were added.
        if (pending.Count > 0 && _info.File.TrimmedThrough is not null)
        {
            using var files = new BackupWorkFiles(_owner.Temp, _cursor.ChainId);
            var trim = new BackupChainTrim(_writer, _info, files, _cancellationToken);
            _filesOfTrim = await trim.FinishInterruptedAsync(canDelete: !_target.TrimsItself).ConfigureAwait(false);
        }

        foreach (var header in pending)
            await ApplyAsync(header).ConfigureAwait(false);
    }

    private static BackupTargetStoppedException Stop(string problem) => new(problem);

    // The part of the check that chain.info answers by itself.
    private async ValueTask<BackupChainInfoObject> OpenInfoAsync()
    {
        var address = new BackupChainAddress(_pass.RepositoryId, _cursor.ChainId);
        var info = await BackupChainInfoObject.TryOpenAsync(_writer, address, _cancellationToken).ConfigureAwait(false) ??
            throw Stop($"The chain '{_cursor.ChainId}' has no '{BackupChainLayout.ChainInfoFileKey}'.");

        CheckIsOpen(info.File);

        return info.File.AsOf is not null
            ? info
            : throw Stop($"The chain '{_cursor.ChainId}' has no complete base, although the repository has a cursor for it.");
    }

    private void CheckIsOpen(BackupChainInfoFile file)
    {
        if (file.IsBeingDeleted)
            throw Stop($"The chain '{file.ChainId}' is being deleted.");

        if (file.Closing is not null)
            throw Stop($"The chain '{file.ChainId}' is closed, and gets no more backups.");

        if (file.Content != _pass.Target.Content)
            throw Stop($"The chain holds the content '{file.Content}', and the policy gives the target '{_pass.Target.Content}'.");
    }

    // The headers of the change sets after the cursor up to the last one of the pass, each of which follows the one before it. Each is read to its end, so that
    // one that is damaged stops the target before anything is written.
    private List<ChangeSetHeader> ReadChangeSetHeaders()
    {
        var headers = new List<ChangeSetHeader>();
        var last = _cursor.AsOf;

        foreach (long run in ListChangeSets())
        {
            var header = ReadChangeSetHeader(run);

            if (header.Reference.Run != run || header.Previous != last)
            {
                throw Stop(
                    $"The change set of run {run} is '{header.Reference}' and follows '{header.Previous?.ToString() ?? "none"}', and the repository's cursor " +
                    $"or the change set before it is '{last}'.");
            }

            headers.Add(header);
            last = header.Reference;
        }

        return last == _pass.Through ? headers : throw Stop($"The repository has no change sets from '{last}' through '{_pass.Through}'.");
    }

    private List<long> ListChangeSets()
    {
        var runs = new List<long>();

        foreach (var file in _owner.Layout.Backup.ChangesDirectory.GetChildFiles())
        {
            if (BackupRunFileName.TryParse(file.Name, out var name) && name.Kind is BackupRunFileKind.ChangeSet &&
                name.Run > _cursor.AsOf.Run && name.Run <= _pass.Through.Run)
            {
                runs.Add(name.Run);
            }
        }

        runs.Sort();
        return runs;
    }

    private ChangeSetHeader ReadChangeSetHeader(long run)
    {
        try
        {
            using var stream = BackupWorkFiles.OpenRead(GetChangeSetFile(run));
            using var reader = ChangeSetReader.Open(stream);
            reader.Verify();

            return reader.Header;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            throw new BackupTargetStoppedException($"The change set of run {run} cannot be read. {ex.Message}", ex);
        }
    }

    private IAbsoluteFilePath GetChangeSetFile(long run) => _owner.Layout.Backup.GetChangeSetFile(run);

    // The part of the check that the manifests and plans of the chain answer: after the run that it is as of, there can only be those of the next change set.
    // Returns the manifest of that, or null if it is not there. Every pass makes it, with one listing, also where there is nothing to apply: the values of the
    // policy that a repository would write that was set back can shorten the retention of a chain that is ahead of it.
    private async ValueTask<IAbsoluteFilePath?> CheckBackupsAsync(BackupWorkFiles files, ChangeSetHeader? next)
    {
        bool isCommitted = false;
        var plans = new List<long>();

        await foreach (var name in BackupTargetWork.ListBackupsAsync(_writer, _cancellationToken).ConfigureAwait(false))
        {
            if (name.Run <= _info.File.AsOf!.Value.Run)
                continue;

            if (name.Kind is BackupRunFileKind.ManifestPlan)
            {
                plans.Add(name.Run);
            }
            else if (name.Kind is BackupRunFileKind.Manifest)
            {
                if (name.Run != next?.Reference.Run)
                    throw Stop($"The chain has a manifest of run {name.Run}, and {DescribeNext(next)}.");

                isCommitted = true;
            }
        }

        foreach (long run in plans)
        {
            if (await files.TryDownloadAsync(_writer, BackupChainLayout.GetPlanKey(run), _cancellationToken).ConfigureAwait(false) is { } plan)
                CheckPlan(plan.File, run, next);
        }

        if (!isCommitted)
            return null;

        var manifest = await files.TryDownloadAsync(_writer, BackupChainLayout.GetManifestKey(next!.Reference.Run), _cancellationToken).ConfigureAwait(false);
        return CheckManifest(next, manifest?.File);
    }

    private static string DescribeNext(ChangeSetHeader? next)
    {
        return next is null ? "the repository has nothing more for it" : $"the next change set that it is to get is '{next.Reference}'";
    }

    private IAbsoluteFilePath CheckManifest(ChangeSetHeader header, IAbsoluteFilePath? manifest)
    {
        if (manifest is not null && TryReadHeader(manifest, isPlan: false) == GetManifestHeader(header))
            return manifest;

        throw Stop(
            $"The chain has a manifest of run {header.Reference.Run} that is not that of the change set '{header.Reference}' for this chain, or that " +
            "cannot be read.");
    }

    // Returns whether a plan can be gone on by: true for that of the next change set, and false for one that cannot be read, which is replaced. A complete one
    // of anything else stops the target.
    private bool CheckPlan(IAbsoluteFilePath plan, long run, ChangeSetHeader? next)
    {
        if (TryReadHeader(plan, isPlan: true) is not { } header)
            return false;

        if (run == next?.Reference.Run && header == GetManifestHeader(next))
            return true;

        throw Stop(
            $"The chain has the plan of an apply of the change set '{header.Newest}' for the chain '{header.ChainId}', and {DescribeNext(next)}. " +
            "What that apply has changed in the chain is not known, so the target needs a new chain, and the repository keeps its deleted files until it has one. " +
            "The plan is to stay where it is: without it nothing shows that the chain differs from the repository.");
    }

    // The header of a manifest or a plan that has its end, or null if the file cannot be read as one.
    private static ManifestHeader? TryReadHeader(IAbsoluteFilePath file, bool isPlan)
    {
        try
        {
            using var stream = BackupWorkFiles.OpenRead(file);
            using var reader = ManifestReader.Open(stream, isPlan: isPlan);
            reader.Verify();

            return reader.Header;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (NotSupportedException ex)
        {
            // Not damage: a newer version of the library has worked on the chain.
            throw new BackupTargetStoppedException($"The chain has a manifest or a plan that cannot be read. {ex.Message}", ex);
        }
    }

    private ManifestHeader GetManifestHeader(ChangeSetHeader header)
    {
        return new ManifestHeader(_cursor.ChainId, header.Reference, header.Reference.Run, header.Previous, header.Times);
    }

    private async Task ApplyAsync(ChangeSetHeader header)
    {
        using var files = new BackupWorkFiles(_owner.Temp, _cursor.ChainId);

        var (plan, isResumed) = await GetPlanAsync(files, header).ConfigureAwait(false);
        var manifest = await CopyAsync(files, header, plan, isResumed).ConfigureAwait(false);

        // Makes everything that the manifest refers to durable first.
        string key = BackupChainLayout.GetManifestKey(header.Reference.Run);

        if (await CommitAsync(files, key, manifest, BackupCondition.MustNotExist).ConfigureAwait(false) is { } there)
            manifest = CheckManifest(header, there);

        await FinishAsync(header, manifest).ConfigureAwait(false);
    }

    // Commits a plan or a manifest. Returns null, or the object that is there instead, which can be this one from an attempt whose answer was lost.
    private async ValueTask<IAbsoluteFilePath?> CommitAsync(BackupWorkFiles files, string key, IAbsoluteFilePath file, BackupCondition condition)
    {
        var content = BackupWorkFiles.GetContent(file);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await _writer.CommitOrRepeatAsync(key, content, condition, _cancellationToken).ConfigureAwait(false);
                return null;
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
            {
                if (await files.TryDownloadAsync(_writer, key, _cancellationToken).ConfigureAwait(false) is { } there)
                    return there.File;

                // Nothing stands in the way any more.
                if (attempt is MaxCommitAttempts)
                    throw;

                condition = BackupCondition.MustNotExist;
            }
        }
    }

    // What is left of an apply once its manifest is committed, by that manifest alone.
    private async Task FinishAsync(ChangeSetHeader header, IAbsoluteFilePath manifest)
    {
        long bytesChange = 0;

        // The markers go only now, so that an interruption leaves a file marked that need not be, and never the reverse.
        await _writer.DeleteAllAsync(GetKeys(), _cancellationToken).ConfigureAwait(false);

        // Makes the deletions durable first.
        var info = _info.File;
        await WriteInfoAsync(info with { AsOf = header.Reference, Bytes = Math.Max(0, info.Bytes + bytesChange) }).ConfigureAwait(false);
        await WriteCursorAsync(header.Reference).ConfigureAwait(false);

        IEnumerable<string> GetKeys()
        {
            using var stream = BackupWorkFiles.OpenRead(manifest);
            using var reader = ManifestReader.Open(stream);

            while (reader.TryRead(out var line))
            {
                if (line.Kind is ManifestLineKind.Resolved)
                    yield return BackupChainLayout.GetIndeterminateKey(line.FileGuid);
            }

            bytesChange = reader.BytesChange;
            yield return BackupChainLayout.GetPlanKey(header.Reference.Run);
        }
    }

    private async ValueTask WriteInfoAsync(BackupChainInfoFile file)
    {
        await _info.CommitAsync(file, _cancellationToken).ConfigureAwait(false);
        Report();
    }

    private async ValueTask WriteCursorAsync(ChangeSetReference asOf)
    {
        var cursor = _cursor with { AsOf = asOf };

        await _pass.WriteCursorAsync(cursor).ConfigureAwait(false);
        _cursor = cursor;
    }

    private void Report()
    {
        // A target that trims itself changes the chain at times that the instance does not see.
        _pass.ReportChain(new BackupChainReport
        {
            ChainBytes = _info.File.Bytes,
            FilesLeftOut = _work.GetFilesLeftOut(_cursor.ChainId),
            TrimmedThroughRun = _target.TrimsItself ? null : _info.File.TrimmedThrough?.Run,
        });
    }
}
