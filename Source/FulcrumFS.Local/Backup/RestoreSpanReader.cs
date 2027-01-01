namespace FulcrumFS.Backup;

/// <summary>
/// Reads from a chain what <see cref="RestoreSpanFinder"/> needs, without holding the chain.
/// </summary>
/// <remarks>
/// <para>
/// <b>Backups and trims go on meanwhile,</b> so <c>chain.info</c> is read before the manifests and once more after them, and everything is read again if it was
/// replaced. Without that, a trim in between could take manifests away that the <c>chain.info</c> from before it says nothing of, and the span would begin after
/// runs whose deletions have to be put to the database.</para>
/// <para>
/// <b>A manifest that has gone since it was listed</b> is one that was not listed, and no damage. A trim deletes manifests after its last write of
/// <c>chain.info</c>, so that can happen with no change to see.</para>
/// <para>
/// <b>Each manifest is read to its end,</b> since damage shows only there, and the times are in its header. <b>What the restore takes in the place of a damaged
/// one</b> is taken here as well: the plan of the run that is ahead of <c>chain.info</c>, which has the same header. So both go by the same newest run.</para>
/// </remarks>
internal static class RestoreSpanReader
{
    /// <summary>
    /// Finds the span for a restore through the newest run of a chain. See <see cref="FileRepoBackup.SuggestSpanAsync"/> for what it throws.
    /// </summary>
    /// <param name="target">The target that holds the chain.</param>
    /// <param name="address">The chain.</param>
    /// <param name="restorePoint">The point in time that the database is restored to, in UTC.</param>
    /// <param name="margin">The most that the clocks of the database server and of the repository's host differ by.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public static async Task<RestoreSpanSuggestion> FindAsync(
        BackupTarget target, BackupChainAddress address, DateTime restorePoint, TimeSpan margin, CancellationToken cancellationToken)
    {
        var chain = await target.OpenReaderAsync(address, cancellationToken).ConfigureAwait(false);

        await using (chain.ConfigureAwait(false))
        {
            var (info, tag) = await ReadInfoAsync(chain, address, cancellationToken).ConfigureAwait(false);

            while (true)
            {
                RestoreWriter.ThrowIfDeletedFilesOnly(info, address);

                var (manifests, damagedRuns) = await ReadManifestsAsync(new RestoreSource(chain, address), info, cancellationToken).ConfigureAwait(false);
                var (infoAfter, tagAfter) = await ReadInfoAsync(chain, address, cancellationToken).ConfigureAwait(false);

                if (tagAfter == tag)
                    return RestoreSpanFinder.Find(info, manifests, restorePoint, margin, damagedRuns);

                (info, tag) = (infoAfter, tagAfter);
            }
        }
    }

    private static async Task<(BackupChainInfoFile File, string Tag)> ReadInfoAsync(
        BackupChainReader chain, BackupChainAddress address, CancellationToken cancellationToken)
    {
        return await BackupChainInfoReader.TryReadAsync(chain, address, cancellationToken).ConfigureAwait(false) ??
            throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"The backup target has no chain '{address}'.");
    }

    private static async Task<(List<ManifestHeader> Headers, List<long> DamagedRuns)> ReadManifestsAsync(
        RestoreSource source, BackupChainInfoFile info, CancellationToken cancellationToken)
    {
        var headers = new List<ManifestHeader>();
        var damagedRuns = new List<long>();

        // One file for all of them, one after the other. A manifest can have millions of lines.
        var copy = DirectoryPath.GetTemp().CombineFile($"fulcrumfs-span-{Guid.NewGuid():N}.tmp", PathOptions.None).OpenAsyncStream(
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 0, FileOptions.DeleteOnClose);

        await using (copy.ConfigureAwait(false))
        {
            foreach (var runFile in await source.ListRunFilesAsync(cancellationToken).ConfigureAwait(false))
            {
                if (runFile.Kind is not BackupRunFileKind.Manifest)
                    continue;

                var (header, isGone) = await TryReadAsync(BackupChainLayout.GetManifestKey(runFile.Run), runFile.Run, isPlan: false).ConfigureAwait(false);

                if (isGone)
                    continue;

                if (header is null && RestoreWriter.CanPlanTakePlaceOfManifest(info, runFile.Run))
                {
                    (header, _) = await TryReadAsync(BackupChainLayout.GetPlanKey(runFile.Run), runFile.Run, isPlan: true).ConfigureAwait(false);

                    if (header is not null && !RestoreWriter.IsPlanOfManifest(info, header))
                        header = null;
                }

                if (header is not null)
                    headers.Add(header);
                else
                    damagedRuns.Add(runFile.Run);
            }
        }

        return (headers, damagedRuns);

        async Task<(ManifestHeader? Header, bool IsGone)> TryReadAsync(string key, long run, bool isPlan)
        {
            copy.SetLength(0);
            var result = await source.CopyAsync(key, copy, isRetry: false, cancellationToken).ConfigureAwait(false);

            return result.Failure is { } failure
                ? (null, failure.Kind is BackupTargetErrorKind.NotFound)
                : (RestoreWriter.TryReadRecord(run, isPlan, copy)?.Header, false);
        }
    }
}
