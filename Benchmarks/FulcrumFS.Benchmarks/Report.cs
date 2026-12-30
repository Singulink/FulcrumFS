using System.Globalization;
using System.Text;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// Writes results as text.
/// </summary>
internal static class Report
{
    private const string Missing = "–";

    /// <summary>
    /// Returns one line about one pass, for the console.
    /// </summary>
    public static string FormatLine(ScenarioResult result)
    {
        string name = $"{result.Scenario,-24} {result.Target}";

        if (result.Failure is { } failure)
            return $"{name}  FAILED: {GetFirstLine(failure)}";

        return $"{name}  {GetRate(result),10:N1} {GetRateUnit(result),-7}  median {FormatMilliseconds(result.MedianMilliseconds),9} ms  " +
            $"p99 {FormatMilliseconds(result.P99Milliseconds),9} ms  ({result.TotalSeconds:N0} s)";
    }

    /// <summary>
    /// Returns the report of a comparison as Markdown.
    /// </summary>
    public static string Create(ComparisonReport report)
    {
        var text = new StringBuilder();
        text.AppendLine("# FulcrumFS v3 compared with 2.3").AppendLine();

        if (report.IsQuick)
            text.AppendLine("**This was a quick pass. Its numbers are not measurements: they only show that the program works.**").AppendLine();

        if (!report.IsComplete)
            text.AppendLine("**The comparison was not finished. This is what it had measured.**").AppendLine();

        AppendProperties(text, report);

        // In the order in which the scenarios were run first, which is that of the program.
        var scenarios = report.Results.GroupBy(static r => r.Scenario).Select(g => new Row(g, report.Builds)).ToList();

        AppendComparison(text, scenarios);
        AppendDetails(text, scenarios);
        AppendScenarios(text, scenarios, report.IsQuick);
        AppendFailures(text, report);

        return text.ToString();
    }

    private static void AppendProperties(StringBuilder text, ComparisonReport report)
    {
        AppendTableHead(text, "Property", "Value");

        if (report.Note is not null)
            AppendTableRow(text, "Note", report.Note);

        AppendTableRow(text, "Time", $"{report.StartedAt:yyyy-MM-dd HH:mm} to {report.EndedAt:yyyy-MM-dd HH:mm zzz}");

        foreach (var (name, value) in report.Machine)
            AppendTableRow(text, name, value);

        AppendTableRow(text, "Root", report.Root);
        AppendTableRow(text, "Pass", $"{(report.IsQuick ? "quick" : "full")}, repetitions: {report.Repetitions}");

        foreach (var build in report.Builds)
        {
            AppendTableRow(text, $"{build.Target}: version", $"FulcrumFS {build.FulcrumFSVersion}, with {string.Join(", ", build.Dependencies)}");
            AppendTableRow(text, $"{build.Target}: options", build.RepositoryOptions);
        }

        text.AppendLine();
    }

    private static void AppendComparison(StringBuilder text, List<Row> rows)
    {
        text.AppendLine("## Comparison").AppendLine();

        text.AppendLine(
            "The median of the repetitions. The last column is the rate of v3 divided by that of v2, so above 1 means that v3 is faster.").AppendLine();

        AppendTableHead(text, "Scenario", "Concurrent", "Rate in", "v2", "v3", "v2 median ms", "v3 median ms", "v2 p99 ms", "v3 p99 ms", "v3 / v2");

        foreach (var row in rows)
        {
            double? v2 = GetMedian(row.V2, GetRate);
            double? v3 = GetMedian(row.V3, GetRate);

            AppendTableRow(
                text,
                row.Name,
                row.Concurrency,
                row.RateUnit,
                FormatNumber(v2),
                FormatNumber(v3),
                FormatMilliseconds(GetMedian(row.V2, static r => r.MedianMilliseconds)),
                FormatMilliseconds(GetMedian(row.V3, static r => r.MedianMilliseconds)),
                FormatMilliseconds(GetMedian(row.V2, static r => r.P99Milliseconds)),
                FormatMilliseconds(GetMedian(row.V3, static r => r.P99Milliseconds)),
                v2 is > 0 && v3 is not null ? $"{v3 / v2:N2}" : Missing);
        }

        text.AppendLine();
    }

    private static void AppendDetails(StringBuilder text, List<Row> rows)
    {
        text.AppendLine("## Details").AppendLine();

        text.AppendLine(
            "The median of the repetitions, but for the maximum latency and the peak working set, which are the highest of them, and the scheduled " +
            "housekeeping runs of v3 during the measurement, which are the sum. The peak working set covers the set-up of the scenario as well.").AppendLine();

        AppendTableHead(
            text,
            "Scenario",
            "Version",
            "Operations",
            "Operations/s",
            "Lowest to highest",
            "MB/s",
            "Median ms",
            "p95 ms",
            "p99 ms",
            "Max ms",
            "Elapsed s",
            "Allocated KB per operation",
            "Peak working set MB",
            "Pool threads",
            "Scheduled runs");

        foreach (var row in rows)
        {
            foreach (var results in new[] { row.V2, row.V3 })
            {
                if (results.Count is 0)
                    continue;

                AppendTableRow(
                    text,
                    results[0].Scenario,
                    results[0].Target,
                    $"{results[0].Operations:N0}",
                    FormatNumber(GetMedian(results, static r => r.OperationsPerSecond)),
                    $"{FormatNumber(results.Min(static r => r.OperationsPerSecond))} to {FormatNumber(results.Max(static r => r.OperationsPerSecond))}",
                    results[0].BytesPerOperation > 0 ? FormatNumber(GetMedian(results, GetMegabytesPerSecond)) : Missing,
                    FormatMilliseconds(GetMedian(results, static r => r.MedianMilliseconds)),
                    FormatMilliseconds(GetMedian(results, static r => r.P95Milliseconds)),
                    FormatMilliseconds(GetMedian(results, static r => r.P99Milliseconds)),
                    FormatMilliseconds(results.Max(static r => r.MaxMilliseconds)),
                    FormatNumber(GetMedian(results, static r => r.ElapsedSeconds)),
                    FormatNumber(GetMedian(results, static r => r.AllocatedBytes / 1024.0 / r.Operations)),
                    $"{results.Max(static r => r.PeakWorkingSetBytes) / (1024 * 1024):N0}",
                    $"{results.Max(static r => r.ThreadPoolThreads)}",
                    $"{results.Sum(static r => r.ScheduledRuns)}");
            }
        }

        text.AppendLine();
    }

    private static void AppendScenarios(StringBuilder text, List<Row> rows, bool isQuick)
    {
        text.AppendLine("## Scenarios").AppendLine();

        if (isQuick)
            text.AppendLine("The numbers of files and transactions are those of a full pass. A quick pass uses far fewer.").AppendLine();

        foreach (var row in rows.DistinctBy(static r => r.Name))
        {
            string limitation = row.IsOnlyInV3 ? " v2 has no such operation." : string.Empty;
            text.AppendLine(CultureInfo.InvariantCulture, $"- `{row.Name}`: {row.Description}.{limitation}");
        }

        text.AppendLine();
    }

    private static void AppendFailures(StringBuilder text, ComparisonReport report)
    {
        var failures = report.Results.Where(static r => r.Failure is not null).ToList();

        if (failures.Count is 0)
            return;

        text.AppendLine("## Failures").AppendLine();

        foreach (var result in failures)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"`{result.Scenario}` with {result.Target}, repetition {result.Repetition}:").AppendLine();
            text.AppendLine("```").AppendLine(result.Failure).AppendLine("```").AppendLine();
        }
    }

    // The rate that says most about a scenario: the throughput of a large file, the files of an operation that handles many, or else the operations.
    private static string GetRateUnit(ScenarioResult result)
    {
        if (result.FilesPerOperation > 1)
            return "files/s";

        return result.BytesPerOperation >= 1024 * 1024 ? "MB/s" : "ops/s";
    }

    private static double GetRate(ScenarioResult result) => GetRateUnit(result) switch
    {
        "files/s" => result.OperationsPerSecond * result.FilesPerOperation,
        "MB/s" => GetMegabytesPerSecond(result),
        _ => result.OperationsPerSecond,
    };

    private static double GetMegabytesPerSecond(ScenarioResult result) => result.OperationsPerSecond * result.BytesPerOperation / (1024 * 1024);

    private static double? GetMedian(List<ScenarioResult> results, Func<ScenarioResult, double> getValue)
    {
        if (results.Count is 0)
            return null;

        double[] values = [.. results.Select(getValue).Order()];
        int middle = values.Length / 2;

        return values.Length % 2 is 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    private static string FormatNumber(double? value) => value switch
    {
        null => Missing,
        >= 100 => $"{value:N0}",
        >= 10 => $"{value:N1}",
        _ => $"{value:N2}",
    };

    private static string FormatMilliseconds(double? value) => value is < 10 ? $"{value:N3}" : FormatNumber(value);

    private static string GetFirstLine(string text) => text.Split('\n', 2)[0].Trim();

    private static void AppendTableHead(StringBuilder text, params ReadOnlySpan<string> cells)
    {
        AppendTableRow(text, cells);

        for (int i = 0; i < cells.Length; i++)
            text.Append("|---");

        text.AppendLine("|");
    }

    private static void AppendTableRow(StringBuilder text, params ReadOnlySpan<string> cells)
    {
        foreach (string cell in cells)
            text.Append("| ").Append(cell.Replace("|", "\\|", StringComparison.Ordinal)).Append(' ');

        text.AppendLine("|");
    }

    // The passes of one scenario that have a measurement, by version.
    private sealed class Row
    {
        public Row(IEnumerable<ScenarioResult> results, IReadOnlyList<BuildInfo> builds)
        {
            var all = results.ToList();
            string scenario = all[0].Scenario;

            V2 = [.. all.Where(static r => r is { Target: "v2", Failure: null })];
            V3 = [.. all.Where(static r => r is { Target: "v3", Failure: null })];

            Name = all[0].Name;
            Concurrency = scenario[(scenario.LastIndexOf('c') + 1)..];
            RateUnit = GetRateUnit(all.Find(static r => r.Failure is null) ?? all[0]);
            Description = builds[1].Scenarios.First(s => s.Id == scenario).Description;
            IsOnlyInV3 = builds[0].Scenarios.All(s => s.Id != scenario);
        }

        public List<ScenarioResult> V2 { get; }

        public List<ScenarioResult> V3 { get; }

        public string Name { get; }

        public string Concurrency { get; }

        public string RateUnit { get; }

        public string Description { get; }

        public bool IsOnlyInV3 { get; }
    }
}
