using System.Diagnostics;
using System.Globalization;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// Runs the scenarios with two builds of this program, each pass in a process of its own, and writes the report.
/// </summary>
internal sealed class Comparison
{
    private const string BaselineTarget = "v2";
    private const double QuickPassSeconds = 1.5;

    private static readonly TimeSpan _passTimeLimit = TimeSpan.FromMinutes(20);

    private readonly CommandLine _commandLine;
    private readonly BenchmarkRoot _root;
    private readonly string _baseline;
    private readonly TimeSpan _pauseBetweenPasses;

    // How long a pass took, by its version and scenario, and what the first estimates of the passes that were made add up to.
    private readonly Dictionary<(string Target, string Scenario), double> _measuredSeconds = [];
    private double _elapsedSeconds;
    private double _estimatedSeconds;

    public Comparison(CommandLine commandLine, BenchmarkRoot root, string baseline)
    {
        _commandLine = commandLine;
        _root = root;
        _baseline = Path.GetFullPath(baseline);

        // What a pass deleted is still being written to the volume for a moment after it.
        _pauseBetweenPasses = TimeSpan.FromSeconds(commandLine.IsQuick ? 0 : 2);
    }

    /// <summary>
    /// Makes every pass and returns whether all of them succeeded.
    /// </summary>
    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_baseline))
            throw new UsageException($"The baseline '{_baseline}' does not exist. It is the executable of the build with -p:FulcrumFSBaseline=true.");

        try
        {
            var builds = new[] { new Build(_baseline), new Build(ChildProcess.OwnExecutable) };

            foreach (var build in builds)
                build.Info = await DescribeAsync(build, cancellationToken);

            if (builds[0].Info.Target is not BaselineTarget || builds[1].Info.Target is BaselineTarget)
                throw new UsageException("A comparison is run from the v3 build, and --baseline names the build with -p:FulcrumFSBaseline=true.");

            var passes = GetPasses(builds);

            if (passes.Count is 0)
                throw new UsageException("Neither build has such a scenario. 'list' shows the scenarios.");

            string resultsDirectory = Path.Combine(_root.ResultsDirectory, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(resultsDirectory);

            var report = new ComparisonReport
            {
                StartedAt = DateTimeOffset.Now,
                IsQuick = _commandLine.IsQuick,
                Repetitions = _commandLine.Repetitions,
                Note = _commandLine.Note,
                Root = _root.FullPath,
                Machine = MachineInfo.Describe(_root.FullPath),
                Builds = [.. builds.Select(static b => b.Info)],
            };

            Console.WriteLine($"Comparing FulcrumFS {builds[0].Info.FulcrumFSVersion} (v2) with {builds[1].Info.FulcrumFSVersion} (v3).");
            Console.WriteLine($"{passes.Count} passes, about {FormatDuration(EstimateSeconds(passes))}. The report is in {resultsDirectory}");

            await MakePassesAsync(passes, report, resultsDirectory, cancellationToken);

            Console.WriteLine($"Done in {FormatDuration(_elapsedSeconds)}. The report is in {resultsDirectory}");
            return report.Results.TrueForAll(static r => r.Failure is null);
        }
        finally
        {
            Console.WriteLine("Deleting the work directory.");
            _root.DeleteWorkDirectory();
        }
    }

    // A repetition runs every scenario once with each version, one version right after the other, so that a machine that gets slower or faster over time
    // affects both alike. The version that goes first changes from scenario to scenario, and for each scenario from repetition to repetition.
    private List<Pass> GetPasses(Build[] builds)
    {
        // The build of this branch has every scenario that the baseline has.
        var scenarios = builds[1].Info.Scenarios.Where(s => s.IsSelected(_commandLine.Scenarios)).ToList();
        var passes = new List<Pass>();

        for (int repetition = 1; repetition <= _commandLine.Repetitions; repetition++)
        {
            for (int i = 0; i < scenarios.Count; i++)
            {
                int first = (repetition + i) % 2;

                foreach (var build in new[] { builds[first], builds[1 - first] })
                {
                    if (build.Info.Scenarios.Any(s => s.Id == scenarios[i].Id))
                        passes.Add(new Pass(build, scenarios[i], repetition));
                }
            }
        }

        return passes;
    }

    private async Task MakePassesAsync(List<Pass> passes, ComparisonReport report, string resultsDirectory, CancellationToken cancellationToken)
    {
        for (int i = 0; i < passes.Count; i++)
        {
            var pass = passes[i];
            long start = Stopwatch.GetTimestamp();

            var result = await MakePassAsync(pass, cancellationToken);
            await Task.Delay(_pauseBetweenPasses, cancellationToken);

            double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            _measuredSeconds[(pass.Build.Info.Target, pass.Scenario.Id)] = seconds;
            _elapsedSeconds += seconds;
            _estimatedSeconds += GetFirstEstimate(pass);

            report.Results.Add(result);
            report.EndedAt = DateTimeOffset.Now;
            report.IsComplete = i == passes.Count - 1;

            JsonFile.Write(Path.Combine(resultsDirectory, "results.json"), report);
            await File.WriteAllTextAsync(Path.Combine(resultsDirectory, "report.md"), Report.Create(report), CancellationToken.None);

            string remaining = report.IsComplete ? string.Empty : $"   [{FormatDuration(EstimateSeconds(passes.Skip(i + 1)))} left]";
            Console.WriteLine($"{i + 1,3}/{passes.Count}  {Report.FormatLine(result)}{remaining}");
        }
    }

    private async Task<ScenarioResult> MakePassAsync(Pass pass, CancellationToken cancellationToken)
    {
        string jsonPath = _root.GetWorkDirectory("pass.json");
        List<string> arguments = [CommandLine.RunCommand, "--root", _root.FullPath, "--scenario", pass.Scenario.Id, "--json", jsonPath];

        if (_commandLine.IsQuick)
            arguments.Add("--quick");

        var startedAt = DateTimeOffset.Now;

        if (await ChildProcess.RunAsync(pass.Build.Executable, arguments, _passTimeLimit, cancellationToken) is not { } failure)
        {
            var results = JsonFile.Read<List<ScenarioResult>>(jsonPath);
            File.Delete(jsonPath);

            return results[0] with { Repetition = pass.Repetition };
        }

        return new ScenarioResult
        {
            Scenario = pass.Scenario.Id,
            Name = pass.Scenario.Name,
            Concurrency = 0,
            Target = pass.Build.Info.Target,
            Repetition = pass.Repetition,
            StartedAt = startedAt,
            Failure = failure,
        };
    }

    private async Task<BuildInfo> DescribeAsync(Build build, CancellationToken cancellationToken)
    {
        string jsonPath = _root.GetWorkDirectory("build.json");
        string[] arguments = [CommandLine.ListCommand, "--json", jsonPath];

        if (await ChildProcess.RunAsync(build.Executable, arguments, TimeSpan.FromMinutes(1), cancellationToken) is { } failure)
            throw new UsageException($"'{build.Executable}' could not be run: {failure}");

        var info = JsonFile.Read<BuildInfo>(jsonPath);
        File.Delete(jsonPath);

        return info;
    }

    // A pass that was made before, in an earlier repetition, is expected to take as long again. For the others the first estimates are used, corrected by how
    // far they were off so far.
    private double EstimateSeconds(IEnumerable<Pass> passes)
    {
        double correction = _estimatedSeconds > 0 ? _elapsedSeconds / _estimatedSeconds : 1;

        return passes.Sum(p => _measuredSeconds.TryGetValue((p.Build.Info.Target, p.Scenario.Id), out double seconds)
            ? seconds
            : GetFirstEstimate(p) * correction);
    }

    private double GetFirstEstimate(Pass pass) =>
        (_commandLine.IsQuick ? QuickPassSeconds : pass.Scenario.EstimatedSeconds) + _pauseBetweenPasses.TotalSeconds;

    private static string FormatDuration(double seconds) => seconds < 90 ? $"{seconds:N0} s" : $"{seconds / 60:N0} min";

    private sealed class Build(string executable)
    {
        public string Executable { get; } = executable;

        public BuildInfo Info { get => field ?? throw new InvalidOperationException("The build has not been described yet."); set; }
    }

    private sealed record Pass(Build Build, ScenarioInfo Scenario, int Repetition);
}
