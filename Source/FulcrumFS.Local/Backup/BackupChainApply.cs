namespace FulcrumFS.Backup;

/// <summary>
/// One pass over a chain whose base is complete, through the writer that is open on it: the check of the chain, the values of the policy, and the apply of every
/// change set after the cursor up to the last one of the pass (the plan's 10.3).
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is written before the check is over.</b> It compares the chain with the cursor, with the policy and with every change set that the pass is to
/// apply, and a chain that fails it is left as it is (<see cref="BackupTargetStoppedException"/>).</para>
/// <para>
/// <b>The apply of a change set</b> commits a plan, copies the groups, puts the indeterminate markers, commits the manifest, deletes the markers that the
/// manifest ends and the plan, replaces <c>chain.info</c>, and last writes the cursor. Each step can be made again, and an apply that was interrupted is gone
/// on with by what the chain holds: its plan, its manifest, or a <c>chain.info</c> that is one change set ahead of the cursor. The files on the way are local
/// ones (see <see cref="BackupWorkFiles"/>), so nothing is held in memory for each file of a change set but the indeterminate ones.</para>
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

    private BackupCursorFile _cursor;
    private BackupChainInfoObject _info = null!;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupChainApply"/> class.
    /// </summary>
    /// <param name="work">The work on the targets, which has the settings.</param>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="target">The target.</param>
    /// <param name="pass">The pass.</param>
    /// <param name="writer">The writer of the chain, which the caller disposes.</param>
    /// <param name="cursor">The cursor of the target.</param>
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
    }

    /// <summary>
    /// Makes the pass.
    /// </summary>
    /// <exception cref="BackupTargetStoppedException">The chain failed the check, or holds a manifest that is not this repository's.</exception>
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
        bool isCommitted = pending.Count > 0 && await HasManifestAsync(pending[0]).ConfigureAwait(false);

        using (var files = new BackupWorkFiles(_owner.Temp, _cursor.ChainId))
        {
            // An apply that was interrupted after it committed the manifest. It is looked at before anything is written, and finished before anything else is
            // done.
            var manifest = isCommitted ? await ReadManifestAsync(files, pending[0]).ConfigureAwait(false) : null;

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
        // space that the apply needs. It is left to a target for which _target.TrimsItself is set.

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

        var file = info.File;

        if (file.IsBeingDeleted)
            throw Stop($"The chain '{file.ChainId}' is being deleted.");

        if (file.Closing is not null)
            throw Stop($"The chain '{file.ChainId}' is closed, and gets no more backups.");

        if (file.Content != _pass.Target.Content)
            throw Stop($"The chain holds the content '{file.Content}', and the policy gives the target '{_pass.Target.Content}'.");

        return file.AsOf is not null ? info : throw Stop($"The chain '{file.ChainId}' has no complete base, although the repository has a cursor for it.");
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

    // Whether the manifest of the next change set is there. One of any later run comes from another history of the repository, such as that of a primary that
    // was set back to an earlier state: the chain holds what this repository knows nothing of.
    private async ValueTask<bool> HasManifestAsync(ChangeSetHeader next)
    {
        bool isFound = false;

        await foreach (long run in BackupTargetWork.ListManifestsAsync(_writer, _cancellationToken).ConfigureAwait(false))
        {
            if (run <= _info.File.AsOf!.Value.Run)
                continue;

            if (run != next.Reference.Run)
                throw Stop($"The chain has a manifest of run {run}, and the next run that it is to get is {next.Reference.Run}.");

            isFound = true;
        }

        return isFound;
    }

    private async ValueTask<IAbsoluteFilePath> ReadManifestAsync(BackupWorkFiles files, ChangeSetHeader header)
    {
        // The writer has just listed it.
        var there = await files.TryDownloadAsync(_writer, BackupChainLayout.GetManifestKey(header.Reference.Run), _cancellationToken).ConfigureAwait(false);
        return CheckManifest(header, there?.File);
    }

    private IAbsoluteFilePath CheckManifest(ChangeSetHeader header, IAbsoluteFilePath? manifest)
    {
        if (manifest is not null && IsComplete(manifest, header))
            return manifest;

        throw Stop(
            $"The chain has a manifest of run {header.Reference.Run} that is not that of the change set '{header.Reference}' for this chain, or that " +
            "cannot be read.");
    }

    // Whether a file is a plan or a manifest of this chain for the change set, and has its end.
    private bool IsComplete(IAbsoluteFilePath file, ChangeSetHeader header)
    {
        try
        {
            using var stream = BackupWorkFiles.OpenRead(file);
            using var reader = ManifestReader.Open(stream);
            reader.Verify();

            return reader.Header == GetManifestHeader(header);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private ManifestHeader GetManifestHeader(ChangeSetHeader header)
    {
        return new ManifestHeader(_cursor.ChainId, header.Reference, header.Reference.Run, header.Previous, header.Times);
    }

    private async Task ApplyAsync(ChangeSetHeader header)
    {
        using var files = new BackupWorkFiles(_owner.Temp, _cursor.ChainId);

        var plan = await GetPlanAsync(files, header).ConfigureAwait(false);
        var manifest = await CopyAsync(files, header, plan).ConfigureAwait(false);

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
            TrimmedThroughRun = _target.TrimsItself ? null : _info.File.TrimmedThrough?.Run,
        });
    }
}
