using System.Reflection;
using FulcrumFS.Benchmarks.Adapters;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// What a build of this program says about itself to the comparison: the version it measures and the scenarios it can run.
/// </summary>
internal sealed record BuildInfo
{
    public required string Target { get; init; }

    public required string FulcrumFSVersion { get; init; }

    /// <summary>
    /// Gets the Singulink libraries that the version uses, whose versions differ between the two.
    /// </summary>
    public required IReadOnlyList<string> Dependencies { get; init; }

    public required string RepositoryOptions { get; init; }

    public required IReadOnlyList<ScenarioInfo> Scenarios { get; init; }

    public static BuildInfo Create()
    {
        var assembly = typeof(FileRepo).Assembly;

        var dependencies = assembly.GetReferencedAssemblies()
            .Where(static a => a.Name!.StartsWith("Singulink.", StringComparison.Ordinal))
            .Select(static a => $"{a.Name} {GetVersion(Assembly.Load(a))}");

        return new BuildInfo
        {
            Target = BenchmarkTarget.Name,
            FulcrumFSVersion = GetVersion(assembly),
            Dependencies = [.. dependencies.Order(StringComparer.Ordinal)],
            RepositoryOptions = BenchmarkTarget.DescribeOptions(Environment.CurrentDirectory),
            Scenarios = [.. Benchmarks.Scenarios.All.Select(static s => new ScenarioInfo(s.Id, s.Name, s.Description, s.EstimatedSeconds))],
        };
    }

    private static string GetVersion(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version!.ToString();
}
