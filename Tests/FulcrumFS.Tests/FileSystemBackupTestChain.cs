using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// One chain on a target in a directory of its own, for the tests of what only a file system has: its writers and readers through the contract, and its files
// behind the back of these.
internal sealed class FileSystemBackupTestChain : IAsyncDisposable
{
    public FileSystemBackupTestChain(BackupChecksum checksum = BackupChecksum.None, TimeSpan? accessWait = null)
    {
        Host = new FileSystemBackupTargetTestHost(checksum) { AccessWait = accessWait ?? TimeSpan.FromMilliseconds(200) };
        Target = Host.GetTarget();
        Directory = GetDirectory(Address);
    }

    public FileSystemBackupTargetTestHost Host { get; }

    public BackupTarget Target { get; }

    public BackupChainAddress Address { get; } = new(Guid.NewGuid(), Guid.NewGuid());

    // The directory of the chain.
    public IAbsoluteDirectoryPath Directory { get; }

    // A group for the files of a test, and the key that it begins with.
    public string GroupKey { get; } = BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid) + "/";

    // What is under temp/, which nothing of the contract shows, but the file that is always there.
    public string[] TempFiles => [.. Directory.CombineDirectory("temp").GetChildFiles().Select(f => f.Name).Where(n => n is not "replacing")];

    // Every file and directory in the chain, relative to it, but the shards and temp/replacing.
    public string[] Entries
    {
        get
        {
            var root = new DirectoryInfo(Directory.PathExport);

            return
            [
                .. root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
                    .Select(e => Path.GetRelativePath(root.FullName, e.FullName).Replace('\\', '/') + (e is DirectoryInfo ? "/" : string.Empty))
                    .Where(e => e is not "temp/replacing" && !(e.StartsWith("files/", StringComparison.Ordinal) && e.Length is 9 or 12))
                    .Order(StringComparer.Ordinal),
            ];
        }
    }

    public IAbsoluteDirectoryPath GetDirectory(BackupChainAddress chain) => Host.Directory.CombineDirectory(chain.ToString(), PathFormat.Universal);

    public IAbsoluteFilePath GetFile(string key) => Directory.CombineFile(key, PathFormat.Universal, PathOptions.None);

    public string NewVariantKey() => $"{BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid)}/thumb.jpg";

    public async Task<FileSystemBackupWriter> OpenWriterAsync(BackupChainOpenMode mode = BackupChainOpenMode.Existing)
    {
        return (FileSystemBackupWriter)await Target.OpenWriterAsync(Address, mode, default);
    }

    public async Task<BackupChainReader> OpenReaderAsync() => await Target.OpenReaderAsync(Address, default);

    // A reader each step of which is observed: it comes to one of these after it has looked for something and after it has read what is being replaced.
    public async Task<BackupChainReader> OpenObservedReaderAsync(Action<FileSystemBackupStep> observer)
    {
        var target = (FileSystemBackupTarget)Host.GetTarget();
        target.Observer = observer;

        return await target.OpenReaderAsync(Address, default);
    }

    // A writer of the chain with its first commit made.
    public async Task<FileSystemBackupWriter> CreateAsync()
    {
        var writer = await OpenWriterAsync(BackupChainOpenMode.CreateIfMissing);
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, NewChainInfo(), BackupCondition.MustNotExist, default);

        return writer;
    }

    public BackupContent NewChainInfo()
    {
        var info = new BackupChainInfoFile(
            Address.ChainId, Address.RepositoryId, BackupTargetContent.AllFiles, new BackupPolicy(TimeSpan.FromDays(90), "target"));

        return BackupContent.FromBytes(info.GetContent(Guid.NewGuid()));
    }

    public static BackupContent Content(string text) => BackupContent.FromBytes(Encoding.UTF8.GetBytes(text));

    public static async Task PutAsync(BackupChainWriter writer, params (string Key, string Text)[] puts)
    {
        foreach (var (key, text) in puts)
            await writer.PutAsync(key, Content(text), default);

        await writer.FlushAsync(default);
    }

    public static async Task<string> ReadAsync(BackupChainReader reader, string key)
    {
        await using var stream = await reader.OpenReadAsync(key, 0, default);
        using var text = new StreamReader(stream.Content);

        return await text.ReadToEndAsync();
    }

    public static async Task<string[]> ListAsync(BackupChainReader reader, string prefix = "")
    {
        return [.. (await ListInfosAsync(reader, prefix)).Select(i => i.Key)];
    }

    public static async Task<List<BackupObjectInfo>> ListInfosAsync(BackupChainReader reader, string prefix = "")
    {
        var infos = new List<BackupObjectInfo>();

        await foreach (var info in reader.ListAsync(prefix, default))
            infos.Add(info);

        return infos;
    }

    public static async Task<BackupChainAddress[]> ListChainsAsync(BackupTarget target, Guid? repositoryId = null)
    {
        var chains = new List<BackupChainAddress>();

        await foreach (var chain in target.ListChainsAsync(repositoryId, default))
            chains.Add(chain);

        return [.. chains];
    }

    public static async Task<BackupTargetException> ShouldFailAsync(BackupTargetErrorKind kind, Func<Task> action)
    {
        var exception = await Should.ThrowAsync<BackupTargetException>(action);
        exception.Kind.ShouldBe(kind, exception.Message);

        return exception;
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}
