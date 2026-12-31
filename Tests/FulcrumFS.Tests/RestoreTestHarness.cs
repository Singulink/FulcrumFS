using FulcrumFS.Backup;

namespace FulcrumFS;

// A chain that exists as its manifests, its markers and the list of its groups, a directory of its own for the temporary files of an evaluation, and the results
// that a restore comes to.
internal sealed class RestoreTestHarness
{
    // Two manifests are open at once, and the buffer of each is as small as it can be.
    public static readonly RestoreEvaluatorOptions Smallest = new() { MaxOpenManifests = 2, BufferSize = BackupLineFormat.MinBufferSize };

    // The chain that every manifest is of.
    public static readonly Guid ChainId = new("2f6a1d08-94c7-4b3e-8a15-c0d7e95b6f21");

    private static readonly DateTime _start = new(2026, 11, 11, 0, 0, 0, DateTimeKind.Utc);

    public RestoreTestHarness()
    {
        Directory = DirectoryPath.GetAppBase().CombineDirectory($"Restore_{Guid.NewGuid():N}", PathOptions.None);
        Directory.Create();
    }

    public IAbsoluteDirectoryPath Directory { get; }

    public List<byte[]> Manifests { get; } = [];

    public List<Guid> Groups { get; } = [];

    public List<Guid> Markers { get; } = [];

    // The run that the chain is trimmed through, whose manifest and those before it the test leaves out.
    public long? TrimmedThrough { get; set; }

    public static DateTime Hour(double hours) => _start.AddHours(hours);

    // The times of a run that finished reading at an hour and sealed a minute later.
    public static BackupRunTimes Times(double readTo, BackupTimeValidation? validatedBy = BackupTimeValidation.ReferenceSource)
    {
        return new BackupRunTimes(Hour(readTo).AddMinutes(-1), Hour(readTo), Hour(readTo).AddMinutes(1), validatedBy);
    }

    // The header of the manifest of some runs. The last of them finished reading at the hour that is its number unless another time is given.
    public static ManifestHeader Header(long firstRun, long lastRun, BackupRunTimes? times = null)
    {
        var previous = firstRun > 1 ? Reference(firstRun - 1) : (ChangeSetReference?)null;
        return new ManifestHeader(ChainId, Reference(lastRun), firstRun, previous, times ?? Times(lastRun));
    }

    public static ManifestHeader Header(long run) => Header(run, run);

    public static ChangeSetReference Reference(long run) => new(run, new Guid((int)run, 1, 1, new byte[8]));

    // A chain whose base was made at run 1.
    public static BackupChainInfoFile Chain(long asOf, long firstRestorableRun = 2, BackupTimeValidation validation = BackupTimeValidation.ReferenceSource)
    {
        var policy = new BackupPolicy(TimeSpan.FromDays(90), "local") { TimeValidation = validation, AllowedClockOffset = TimeSpan.FromMinutes(5) };

        return new BackupChainInfoFile(ChainId, Guid.NewGuid(), BackupTargetContent.AllFiles, policy)
        {
            FirstRestorableRun = firstRestorableRun,
            AsOf = Reference(asOf),
        };
    }

    // A line from its short form: its kind and its run, as in "A12".
    public static ManifestLine Line(string text, Guid file)
    {
        long run = long.Parse(text[1..], System.Globalization.CultureInfo.InvariantCulture);

        return text[0] switch
        {
            'A' => ManifestLine.Added(run, file, 10),
            'D' => ManifestLine.Deleted(run, file, 10),
            _ => ManifestLine.Resolved(run, file),
        };
    }

    public static byte[] Write(ManifestHeader header, IEnumerable<ManifestLine> lines, bool isPlan = false, long bytes = 0)
    {
        var stream = new MemoryStream();
        using var writer = new ManifestWriter(stream, header, isPlan: isPlan);

        foreach (var line in lines.Order())
            writer.Write(line);

        writer.Complete(bytes);
        return stream.ToArray();
    }

    // Adds the manifest of some runs with those of the lines that come from them.
    public void AddManifest(long firstRun, long lastRun, IEnumerable<ManifestLine> lines)
    {
        Manifests.Add(Write(Header(firstRun, lastRun), lines.Where(l => l.Run >= firstRun && l.Run <= lastRun)));
    }

    // Adds a manifest for each run that has a line.
    public void AddManifests(IReadOnlyCollection<ManifestLine> lines)
    {
        foreach (long run in lines.Select(l => l.Run).Distinct().Order())
            AddManifest(run, run, lines);
    }

    public RestoreEvaluator NewEvaluator(RestoreSpan span, RestoreEvaluatorOptions? options = null, CancellationToken cancellationToken = default)
    {
        return new RestoreEvaluator(ChainId, span, TrimmedThrough, Markers, Directory, options ?? new RestoreEvaluatorOptions(), cancellationToken);
    }

    // The results for the chain. Nothing is left in the directory afterwards.
    public async Task<List<RestoreFileResult>> EvaluateAsync(RestoreSpan span, RestoreEvaluatorOptions? options = null)
    {
        using var evaluator = NewEvaluator(span, options);

        foreach (byte[] manifest in Manifests)
            evaluator.AddManifest("test", new MemoryStream(manifest));

        var results = await evaluator.EvaluateAsync(Walk()).ToListAsync();
        FileNames().ShouldBeEmpty();

        return results;
    }

    public IAsyncEnumerable<Guid> Walk() => Groups.OrderBy(PathOf, StringComparer.Ordinal).ToAsyncEnumerable();

    public List<string> FileNames() => [.. Directory.GetChildFiles().Select(f => f.Name)];

    // By the text of the shard and of the ID, which is not how the evaluator compares.
    public static string PathOf(Guid file) => file.ToString("D")[9..13] + file.ToString("D");
}
