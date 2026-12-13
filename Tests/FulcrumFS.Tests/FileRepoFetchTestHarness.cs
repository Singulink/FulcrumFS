using System.Runtime.CompilerServices;
using System.Text;
using FulcrumFS.Journal;

namespace FulcrumFS;

// What the tests of the fetches and of the variant operations of the public class do again and again: add a file, put entries into its group as an
// earlier owner or format version 2 left them, read content, count the listings of the reader, and collect the corruption that the public event
// reports. Files are added and committed through the internal transactions of the instance: the public transaction is built by another slice.
internal static class FileRepoFetchTestHarness
{
    // The content of the main file of a file that CreateFile makes.
    public static string MainContent(FileId fileId) => "content of " + fileId.Guid.ToString("D");

    // A file whose group has its main file, "$main.txt", made by hand: the fetches read only the group, so it is a file like any other to them.
    public static FileId CreateFile(FileRepo repo)
    {
        var fileId = FileId.CreateSequential();
        RepoOwnerTestHarness.CreateGroup(repo.Owner.Layout, fileId.Guid);

        return fileId;
    }

    // A file added and committed by a transaction of the instance, with what its pipeline declares.
    public static async Task<RepoFileGroupInfo> AddFileAsync(
        FileRepo repo, byte[] content, string extension = ".bin", IFileProcessingPipelineSelector? pipeline = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = repo.Transactions.Begin();
        RepoFileGroupInfo added;

        await using (var source = new MemoryStream(content))
            added = await transaction.AddAsync(source, extension, leaveOpen: true, pipeline ?? FileProcessingPipeline.Empty, cancellationToken);

        (await transaction.CommitWithoutDatabaseAsync(cancellationToken)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        return added;
    }

    // Adds a file and commits it through the public transaction of the interface, as an application does.
    public static async Task<IRepoFileGroup> AddFileThroughTheInterfaceAsync(
        IFileRepo repo, byte[] content, string extension = ".bin", CancellationToken cancellationToken = default)
    {
        await using var transaction = await repo.BeginTransactionAsync();
        IRepoFileGroup added;

        await using (var source = new MemoryStream(content))
            added = await transaction.AddAsync(source, extension, leaveOpen: true, FileProcessingPipeline.Empty, cancellationToken);

        await transaction.CommitWithoutDatabaseAsync(cancellationToken);
        return added;
    }

    public static IAbsoluteDirectoryPath Group(FileRepo repo, FileId fileId) => repo.Owner.Layout.GetGroupDirectory(fileId.Guid);

    public static IAbsoluteFilePath Entry(FileRepo repo, FileId fileId, string name) => Group(repo, fileId).CombineFile(name, PathOptions.None);

    public static void WriteEntry(FileRepo repo, FileId fileId, string name, string content = "") =>
        File.WriteAllText(Entry(repo, fileId, name).PathExport, content);

    public static void DeleteEntry(FileRepo repo, FileId fileId, string name) => Entry(repo, fileId, name).Delete();

    // The names of the files in a group, in ordinal order; none if the group is not there.
    public static List<string> Entries(FileRepo repo, FileId fileId)
    {
        var group = Group(repo, fileId);
        return group.Exists ? [.. group.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)] : [];
    }

    // The whole-file delete marker, as a run writes it into a group that it could not move out (the plan's 7.3).
    public static void MarkDeleted(FileRepo repo, FileId fileId) => repo.Owner.Groups.TryWriteDeletedMarker(fileId.Guid).ShouldBeTrue();

    public static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    public static async Task<string> ReadTextAsync(Stream stream, CancellationToken cancellationToken = default) =>
        Encoding.UTF8.GetString(await ReadAllAsync(stream, cancellationToken));

    public static async Task<byte[]> ReadAllAsync(IRepoFile file, CancellationToken cancellationToken = default)
    {
        await using var stream = await file.OpenReadAsync(FileAccessPattern.Sequential, cancellationToken);
        return await ReadAllAsync(stream, cancellationToken);
    }

    public static async Task<string> ReadTextAsync(IRepoFile file, CancellationToken cancellationToken = default) =>
        Encoding.UTF8.GetString(await ReadAllAsync(file, cancellationToken));

    // Counts the listings that the reader of the instance makes, and runs an action after each with its number, from 1, so that a test can change the
    // group between the listings of a read, or between a read and the open of what it found, as an operation that is under way would.
    public static StrongBox<int> OnListed(FileRepo repo, Action<int>? action = null)
    {
        var listings = new StrongBox<int>();

        repo.Reader.ListedHook = _ =>
        {
            listings.Value++;
            action?.Invoke(listings.Value);
        };

        return listings;
    }

    // Collects what the public corruption event reports, with its sender.
    public static List<(IReadOnlyFileRepo Sender, RepoCorruptionInfo Info)> TrackCorruption(FileRepo repo)
    {
        var raised = new List<(IReadOnlyFileRepo Sender, RepoCorruptionInfo Info)>();

        repo.CorruptionDetected += (sender, info) =>
        {
            lock (raised)
                raised.Add((sender, info));
        };

        return raised;
    }

    // What a handler is told of the damage, for a comparison with what the damage itself says.
    public static (RepoCorruptionKind Kind, FileId? FileId, string? VariantId, string? JournalFilePath, string Message) Describe(RepoCorruptionInfo info)
    {
        return (info.Kind, info.FileId, info.VariantId, info.JournalFilePath, info.Message);
    }

    public static (RepoCorruptionKind Kind, FileId? FileId, string? VariantId, string? JournalFilePath, string Message) Describe(RepoGroupDamage damage)
    {
        return Describe(damage.ToCorruptionInfo());
    }

    // A corruption that the owner queues, as a run that met a damaged lost file does: the next operation raises it, and it is not that operation's own.
    public static void QueueCorruption(FileRepo repo, ManualTimeProvider time)
    {
        repo.Owner.ReportDamagedLostFile(new JournalLostFileName(JournalTransactionId.Create(), time.GetUtcNow().UtcDateTime));
    }
}
