using System.Globalization;
using System.Text.RegularExpressions;
using FulcrumFS.Backup;

namespace FulcrumFS;

// A chain on a target of any kind, trims of it by a clock that the test sets, and what a restore gives for every span of its runs.
//
// The runs of the chain finish reading at the hour that is their number and seal a minute later, validated by a reference source. The chain goes by the system
// clock and keeps what was deleted for 90 days.
internal sealed partial class BackupTrimTestHarness : IAsyncDisposable
{
    private readonly IAbsoluteDirectoryPath _directory;

    public BackupTrimTestHarness(BackupTargetTestHost host)
    {
        Host = host;
        Chain = new BackupTestChain(host.GetTarget());
        _directory = DirectoryPath.GetAppBase().CombineDirectory($"Trim_{Guid.NewGuid():N}", PathOptions.None);
        WorkDirectory = _directory.CombineDirectory("work", PathOptions.None);
        WorkDirectory.Create();
    }

    public BackupTargetTestHost Host { get; }

    public BackupTestChain Chain { get; private set; }

    public IAbsoluteDirectoryPath WorkDirectory { get; }

    // What the next trim finds as the current time, and what validated it.
    public DateTime Now
    {
        get;
        set {
            field = value;
            Latest = value > Latest ? value : Latest;
        }
    } = RestoreTestHarness.Hour(0);

    // The latest time that a trim had.
    public DateTime Latest { get; private set; }

    public BackupTimeValidation? ValidatedBy { get; set; } = BackupTimeValidation.SystemClock;

    // How often a trim has looked at the clock.
    public int Looks { get; private set; }

    // What CheckAsync has found right, by DescribeByNames. Harnesses whose chains have the same history can share it.
    public HashSet<string> Checked { get; init; } = [];

    // How many restores were made, and how many of them gave a repository.
    public int Restores { get; private set; }

    public int AcceptedRestores { get; private set; }

    public static BackupTargetTestHost NewHost(string kind) => kind switch
    {
        "fake" => new FakeBackupTargetTestHost(new FakeBackupTarget(Random.Shared.Next()), null),
        "file system" => new FileSystemBackupTargetTestHost(BackupChecksum.None) { AccessWait = RepoOwnerTestHarness.Timeout },
        "file system with checksums" => new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout },
        _ => new S3BackupTargetTestHost(new FakeS3Service()),
    };

    [GeneratedRegex("[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}")]
    private static partial Regex IdPattern { get; }

    [GeneratedRegex("files/[0-9a-f]{2}/[0-9a-f]{2}/")]
    private static partial Regex ShardPattern { get; }

    // The first moment at which a run has expired.
    public static DateTime DueOf(long run) => RestoreTestHarness.Times(run).SealedAt.AddDays(90).AddHours(1);

    // Another chain on the same target.
    public void UseNewChain()
    {
        Chain = new BackupTestChain(Host.GetTarget());
    }

    public async Task<BackupTrimResult?> TryTrimAsync(BackupTarget? target = null, Func<BackupTrimOptions, BackupTrimOptions>? change = null)
    {
        var options = new BackupTrimOptions
        {
            LookAtTime = (chain, _) =>
            {
                chain.ChainId.ShouldBe(Chain.Address.ChainId);
                Looks++;

                return new(ValidatedBy is null
                    ? new CheckedTime(ClockReading.Read(new ManualTimeProvider(Now)), new TimeNotValidated(TimeNotValidatedReason.Failed))
                    : new CheckedTime(Now, 0, ValidatedBy));
            },
        };

        try
        {
            return await BackupChainTrim.TrimChainAsync(
                target ?? Host.GetTarget(), Chain.Address, change?.Invoke(options) ?? options, waitsForLease: false, TimeProvider.System, WorkDirectory, default);
        }
        finally
        {
            WorkDirectory.GetChildEntries().ShouldBeEmpty();
        }
    }

    public async Task<BackupTrimResult> TrimAsync(DateTime? now = null, Func<BackupTrimOptions, BackupTrimOptions>? change = null)
    {
        Now = now ?? Now;
        return (await TryTrimAsync(null, change)).ShouldNotBeNull();
    }

    public Task<SortedDictionary<string, string>> ReadAsync() => BackupApplyTestHarness.ReadChainAsync(Host.GetTarget(), Chain.Address);

    public async Task<BackupChainInfoFile> ReadInfoAsync() => BackupApplyTestHarness.ParseInfo((await ReadAsync())[BackupChainLayout.ChainInfoFileKey]);

    // The names of the files that have a group in the chain, and the runs of its manifests.
    public async Task<(string Groups, string Manifests)> ShowAsync()
    {
        var chain = await ReadAsync();
        return (string.Join(' ', NamesOfGroups(chain)), string.Join(' ', ManifestRuns(chain)));
    }

    public string[] NamesOfGroups(SortedDictionary<string, string> chain)
    {
        return [.. BackupApplyTestHarness.GroupsOf(chain).Keys.Select(Chain.NameOf).Order(StringComparer.Ordinal)];
    }

    public static long[] ManifestRuns(SortedDictionary<string, string> chain)
    {
        return
        [
            .. BackupApplyTestHarness.BackupsOf(chain).Where(b => b.EndsWith(".manifest", StringComparison.Ordinal))
                .Select(b => long.Parse(b.Split('.')[0], CultureInfo.InvariantCulture)),
        ];
    }

    // Everything of a chain but what is another each time that the same history is made: the write ID and the checksums, and with the names of the files in the place
    // of their IDs. The order goes by the IDs, so it is not kept.
    public string DescribeByNames(SortedDictionary<string, string> chain)
    {
        var lines = chain.SelectMany(o => $"[{o.Key}] {o.Value}".Split('\n'))
            .Where(l => !l.StartsWith("write-id=", StringComparison.Ordinal) && !l.StartsWith("crc32c=", StringComparison.Ordinal))
            .Select(l => l.StartsWith("END ", StringComparison.Ordinal) ? "END" : ShardPattern.Replace(l, "files/"))
            .Select(l => IdPattern.Replace(l, m => Chain.TryGetName(Guid.Parse(m.Value)) ?? "id"));

        return string.Join('\n', lines.Order(StringComparer.Ordinal));
    }

    public async Task<string> DescribeByNamesAsync() => DescribeByNames(await ReadAsync());

    // What a restore gives for every span of the runs up to the newest: the files that are live and those that are indeterminate. A span that the chain refuses is
    // not among them. The chain has to hold exactly what it records, but for what the test says.
    public async Task<Dictionary<(long First, long Last), string>> RestoreAllAsync(long newestRun, string? because = null)
    {
        var results = new Dictionary<(long, long), string>();

        for (long first = 1; first <= newestRun + 1; first++)
        {
            for (long last = first - 1; last <= newestRun; last++)
            {
                if (last > 0 && await TryRestoreAsync(first, last, because) is { } result)
                    results.Add((first, last), result);
            }
        }

        return results;
    }

    // What a restore gives for one span, or null if the chain refuses it.
    public async Task<string?> TryRestoreAsync(long first, long last, string? because)
    {
        var destination = _directory.CombineDirectory("restored", PathOptions.None);
        string at = $"runs {first} to {last}; {because}";
        Restores++;

        try
        {
            RestoreResult result;

            try
            {
                result = await new RestoreWriter(Host.GetTarget(), Chain.Address, first, RestoreEnd.AtRun(last), RestoreIdentity.Replace, destination).RunAsync(default);
            }
            catch (InvalidOperationException)
            {
                return null;
            }

            AcceptedRestores++;
            result.MissingFiles.ShouldBeEmpty(at);
            result.FileProblems.ShouldBeEmpty(at);
            result.Gaps.ShouldBeEmpty(at);
            result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed, $"{at}: {result.MissingBytes} bytes are missing");

            var layout = new RepoLayout(destination);

            var all = Directory.EnumerateDirectories(layout.FilesDirectory.PathExport, "*", SearchOption.AllDirectories).Select(d => Path.GetFileName(d)!)
                .Where(n => n.Length is BackupText.IdLength).Select(n => Chain.NameOf(Guid.Parse(n))).ToHashSet();

            var indeterminate = layout.Journal.LostDirectory.GetChildFiles().SelectMany(RestoreWriterTestHarness.ReadLostFile).Select(Chain.NameOf).ToHashSet();
            indeterminate.IsSubsetOf(all).ShouldBeTrue(at);

            return ShowOutcome(all.Except(indeterminate), indeterminate);
        }
        finally
        {
            if (destination.Exists)
                destination.Delete(recursive: true);
        }
    }

    public static string ShowOutcome(IEnumerable<string> live, IEnumerable<string> indeterminate)
    {
        return $"live {string.Join(' ', live.Order(StringComparer.Ordinal))}; indeterminate {string.Join(' ', indeterminate.Order(StringComparer.Ordinal))}";
    }

    // What has to be true of a chain wherever a trim ends: it accepts every span that lies after what it is trimmed through and that it accepted before, and gives for
    // it what it gave before. And everything in it is live, or is named by a manifest that is still there.
    public async Task CheckAsync(IReadOnlyDictionary<(long First, long Last), string> before, long newestRun, string[] live, string because)
    {
        var chain = await ReadAsync();

        if (chain.Count is 0 || !Checked.Add(DescribeByNames(chain)))
            return;

        var info = BackupApplyTestHarness.ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]);

        if (info.IsBeingDeleted)
        {
            (await RestoreAllAsync(newestRun, because)).ShouldBeEmpty(because);
            return;
        }

        var named = ManifestRuns(chain).SelectMany(r => BackupApplyTestHarness.ManifestOf(chain, r).Lines)
            .Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => Chain.NameOf(l.FileGuid));

        NamesOfGroups(chain).Except(live).Except(named).ShouldBeEmpty(because);
        live.Except(NamesOfGroups(chain)).ShouldBeEmpty(because);

        long trimmedThrough = info.TrimmedThrough?.Run ?? 0;
        var expected = before.Where(s => s.Key.First > trimmedThrough).ToDictionary(s => s.Key, s => s.Value);
        (await RestoreAllAsync(newestRun, because)).ShouldBe(expected, ignoreOrder: true, because);
    }

    public async ValueTask DisposeAsync()
    {
        _directory.Delete(recursive: true);
        await Host.DisposeAsync();
    }
}
