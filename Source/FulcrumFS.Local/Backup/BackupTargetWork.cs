using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace FulcrumFS.Backup;

/// <summary>
/// The work on the targets of a repository: the check of a chain and the apply of change sets to it (see <see cref="BackupChainApply"/>), the highest run that a
/// target holds, and the closing of a chain.
/// </summary>
internal sealed class BackupTargetWork : IBackupTargetWork
{
    private readonly RepoOwner _owner;
    private readonly TimeProvider _time;

    // By chain and run, for the runs that left some out.
    private readonly ConcurrentDictionary<(Guid ChainId, long Run), long> _filesLeftOut = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupTargetWork"/> class.
    /// </summary>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="timeProvider">The source of the system time.</param>
    public BackupTargetWork(RepoOwner owner, TimeProvider timeProvider)
    {
        _owner = owner;
        _time = timeProvider;
    }

    /// <summary>
    /// Gets the highest number of groups that are copied together, with a flush after each stage of their copy.
    /// </summary>
    public int MaxBatchGroups { get; init; } = 128;

    /// <summary>
    /// Gets the number of bytes to copy from which on no other group is added to those that are copied together.
    /// </summary>
    public long MaxBatchBytes { get; init; } = 256L << 20;

    /// <inheritdoc/>
    public async Task MakePassAsync(BackupTarget target, BackupTargetPass pass, CancellationToken cancellationToken)
    {
        // SEAM (the plan's 10.12, slice X1): the apply to a chain that holds deleted files only. Until it is built the pass fails before the target is asked
        // for anything, and the gate holds.
        if (pass.Target.Content is not BackupTargetContent.AllFiles)
            throw new NotSupportedException($"This version of FulcrumFS cannot make backups to a target with the content '{pass.Target.Content}' yet.");

        // SEAM (the plan's 10.3, slice T4): the base of a new chain, begun if pass.StartsBase is set and gone on with otherwise. It ends with the cursor at the
        // run of the base, and what follows here then removes the base file and applies the change sets that were sealed while the base was made. Until it is
        // built the pass fails before the target is asked for anything, and nothing is written, so a later version begins with a target that is as it was.
        if (pass.Position.Cursor is not { } cursor)
            throw new NotSupportedException("The backup target has no complete base, and this version of FulcrumFS cannot make one yet.");

        BackupChainWriter writer;

        try
        {
            writer = await target.OpenWriterAsync(new(pass.RepositoryId, cursor.ChainId), BackupChainOpenMode.Existing, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
            throw new BackupTargetStoppedException($"The chain '{cursor.ChainId}' is not on the target.", ex);
        }

        await using (writer.ConfigureAwait(false))
            await new BackupChainApply(this, _owner, target, pass, writer, cursor, cancellationToken).RunAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The newest run of a chain is the higher of its newest manifest and the run it is as of, since a trim can have removed the manifest. A <c>chain.info</c>
    /// that cannot be read does not fail the question, which is asked for a new chain beside that one: the manifests alone are counted.
    /// </remarks>
    public async Task<long> GetHighestRunAsync(BackupTarget target, BackupTargetRequest request, CancellationToken cancellationToken)
    {
        long highest = 0;

        await foreach (var chain in target.ListChainsAsync(request.RepositoryId, cancellationToken).ConfigureAwait(false))
        {
            // A chain that was deleted since it was listed looks like one that holds nothing.
            var reader = await target.OpenReaderAsync(chain, cancellationToken).ConfigureAwait(false);

            await using (reader.ConfigureAwait(false))
            {
                try
                {
                    if (await BackupChainInfoReader.TryReadAsync(reader, chain, cancellationToken).ConfigureAwait(false) is { File.AsOf: { } asOf })
                        highest = Math.Max(highest, asOf.Run);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                    // The manifests alone are counted.
                }

                await foreach (long run in ListManifestsAsync(reader, cancellationToken).ConfigureAwait(false))
                    highest = Math.Max(highest, run);
            }
        }

        return highest;
    }

    /// <inheritdoc/>
    public async Task CloseChainAsync(BackupTarget target, BackupTargetRequest request, Guid chainId, CancellationToken cancellationToken)
    {
        // One attempt: whoever asks does not wait for a lease, and a chain that is left open can be closed by itself.
        await BackupChainClose.CloseAsync(target, new(request.RepositoryId, chainId), _time, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Notes how many files the apply of a run left out because the repository had lost them, in place of what an earlier attempt at the same run noted.
    /// </summary>
    internal void SetFilesLeftOut(Guid chainId, long run, long count)
    {
        if (count > 0)
            _filesLeftOut[(chainId, run)] = count;
        else
            _filesLeftOut.TryRemove((chainId, run), out _);
    }

    /// <summary>
    /// Returns how many files the applies of this instance have left out of a chain (see <see cref="SetFilesLeftOut"/>), for the status of the target.
    /// </summary>
    internal long GetFilesLeftOut(Guid chainId) => _filesLeftOut.Where(e => e.Key.ChainId == chainId).Sum(e => e.Value);

    /// <summary>
    /// Lists the committed manifests of a chain by the last run that each covers, in ascending order.
    /// </summary>
    internal static async IAsyncEnumerable<long> ListManifestsAsync(BackupChainReader reader, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var name in ListBackupsAsync(reader, cancellationToken).ConfigureAwait(false))
        {
            if (name.Kind is BackupRunFileKind.Manifest)
                yield return name.Run;
        }
    }

    /// <summary>
    /// Lists the committed manifests and the plans of a chain, in ascending order of the last run that each covers.
    /// </summary>
    internal static async IAsyncEnumerable<BackupRunFileName> ListBackupsAsync(
        BackupChainReader reader, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const string Prefix = BackupChainLayout.BackupsDirectoryKey + "/";

        await foreach (var info in reader.ListAsync(Prefix, cancellationToken).ConfigureAwait(false))
        {
            if (BackupRunFileName.TryParse(info.Key.AsSpan(Prefix.Length), out var name) && name.Kind is not BackupRunFileKind.ChangeSet)
                yield return name;
        }
    }
}
