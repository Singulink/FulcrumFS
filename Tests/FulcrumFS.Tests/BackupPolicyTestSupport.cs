using FulcrumFS.Backup;

namespace FulcrumFS;

// The backup services of the tests of the backup policy, with a provider that records what it was asked for, and the files that a policy has on disk.
internal static class BackupPolicyTestSupport
{
    public static readonly TimeSpan Month = TimeSpan.FromDays(30);

    // A policy that needs no time source.
    public static BackupPolicy NewPolicy(params string[] targets) => NewPolicy(Month, targets);

    public static BackupPolicy NewPolicy(TimeSpan retention, params string[] targets)
    {
        return new BackupPolicy(retention, targets[0], targets[1..]) { TimeValidation = BackupTimeValidation.SystemClock };
    }

    // The entries of the backup directory of a repository, relative to it and in order, with a slash after a directory; empty if there is none.
    public static List<string> BackupEntries(RepoLayout layout)
    {
        string directory = layout.Backup.Directory.PathExport;

        if (!Directory.Exists(directory))
            return [];

        var entries = Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(directory, p).Replace('\\', '/') + (Directory.Exists(p) ? "/" : string.Empty));

        return [.. entries.Order(StringComparer.Ordinal)];
    }

    // The policy that the repository has on disk, as a session start reads it.
    public static BackupPolicy? PolicyOnDisk(RepoLayout layout)
    {
        return layout.ReadInfoFile().IsBackupPolicyAttached ? PolicyFileOnDisk(layout).Policy : null;
    }

    public static BackupPolicyFile PolicyFileOnDisk(RepoLayout layout)
    {
        return BackupPolicyFile.Parse(File.ReadAllBytes(layout.Backup.PolicyFile.PathExport)).File.ShouldNotBeNull();
    }

    public static void WriteTargetFiles(RepoLayout layout, params string[] names)
    {
        layout.Backup.TargetsDirectory.Create();

        foreach (string name in names)
            File.WriteAllText(layout.Backup.TargetsDirectory.CombineFile(name, PathOptions.None).PathExport, "left by " + name);
    }

    // The cursor and the base file of a target, as the repository writes them for a chain that holds this.
    public static void WriteCursorAndBase(RepoLayout layout, string targetId, BackupTargetContent content)
    {
        layout.Backup.TargetsDirectory.Create();
        BackupKeyFile.Write(layout.Backup.GetCursorFile(targetId), new BackupCursorFile(Guid.NewGuid(), content, BackupTestSupport.Reference).GetContent());
        BackupKeyFile.Write(layout.Backup.GetBaseFile(targetId), new BackupBaseFile(Guid.NewGuid(), content, BackupTestSupport.Reference).GetContent());
    }

    public static List<string> TargetFiles(RepoLayout layout)
    {
        return [.. layout.Backup.TargetsDirectory.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)];
    }

    public sealed class FakeTimeSource : IReferenceTimeSource
    {
        public ValueTask<TimeSpan?> GetSystemClockOffsetAsync(CancellationToken cancellationToken) => new(TimeSpan.Zero);
    }

    // Knows the targets "local", "offsite" and "third", and records what it is asked for.
    public sealed class RecordingProvider : IBackupTargetProvider
    {
        private static readonly string[] _known = ["local", "offsite", "third"];

        private readonly Lock _sync = new();
        private readonly List<(string TargetId, Guid RepositoryId)> _requests = [];

        // What was backed up to a target is there when it is asked for again.
        private readonly Dictionary<string, FakeBackupTarget> _targets = _known.ToDictionary(id => id, _ => new FakeBackupTarget(0));

        // What the provider does before it answers.
        public Func<string, CancellationToken, Task>? Inside { get; set; }

        // A target that it does not know at the moment.
        public Func<string, bool>? IsUnknown { get; set; }

        public List<(string TargetId, Guid RepositoryId)> Requests
        {
            get {
                lock (_sync)
                    return [.. _requests];
            }
        }

        public List<string> RequestedIds => [.. Requests.Select(r => r.TargetId)];

        public FileRepoBackupServices ToServices(IReferenceTimeSource? timeSource = null) => new(this, timeSource);

        public async ValueTask<BackupTarget?> GetTargetAsync(BackupTargetRequest request, CancellationToken cancellationToken)
        {
            lock (_sync)
                _requests.Add((request.TargetId, request.RepositoryId));

            if (Inside is { } inside)
                await inside(request.TargetId, cancellationToken);

            return IsUnknown?.Invoke(request.TargetId) is not true ? _targets.GetValueOrDefault(request.TargetId) : null;
        }
    }
}
