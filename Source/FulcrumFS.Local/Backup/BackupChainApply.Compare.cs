using System.Buffers;

namespace FulcrumFS.Backup;

/// <content>
/// The comparison of the few files on whose content the copy of a group turns (see <see cref="BackupGroupCopyPlan.FilesToCompare"/>).
/// </content>
internal sealed partial class BackupChainApply
{
    private const int CompareBufferSize = 80 * 1024;

    // Returns the names of the files that have the same content in the repository and in the chain: the lengths are the same, and so are the CRC-32C that the
    // target has of its file and that of the source file. A file of which the target has none is not among them, and is not read. Returns null if a source file
    // is not the one that was listed any more: nothing is known of it then, and the plan is of a group that has changed.
    private async ValueTask<List<string>?> FindSameFilesAsync(BackupGroupCopyPlan plan, string prefix)
    {
        var names = new List<string>();

        foreach (string name in plan.FilesToCompare)
        {
            var info = await _writer.TryGetInfoAsync(prefix + name, _cancellationToken).ConfigureAwait(false);
            var operation = plan.Operations.First(o => o.IsFromSource && o.Name == name);

            if (info?.Crc32C is not { } checksum || info.Length != operation.Length)
                continue;

            if (await ReadChecksumAsync(plan, operation).ConfigureAwait(false) is not { } sourceChecksum)
                return null;

            if (sourceChecksum == checksum)
                names.Add(name);
        }

        return names;
    }

    // Returns null for a source file that has gone since the group was listed, or that is another by now.
    private async ValueTask<uint?> ReadChecksumAsync(BackupGroupCopyPlan plan, BackupGroupOperation operation)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CompareBufferSize);

        try
        {
            var stream = await OpenSourceAsync(plan, operation, _cancellationToken).ConfigureAwait(false);
            await using var disposeStream = stream.ConfigureAwait(false);
            var found = default(Crc32C);

            while (await stream.ReadAsync(buffer, _cancellationToken).ConfigureAwait(false) is > 0 and int count)
                found.Append(buffer.AsSpan(0, count));

            return found.Value;
        }
        catch (SourceChangedException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
