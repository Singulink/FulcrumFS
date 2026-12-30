namespace FulcrumFS.Benchmarks;

/// <summary>
/// What a comparison has to know of a scenario (see <see cref="Scenario"/>).
/// </summary>
internal sealed record ScenarioInfo(string Id, string Name, string Description, double EstimatedSeconds)
{
    /// <summary>
    /// Returns whether a list of names asks for the scenario, by the name it shares with its other levels of concurrency or by its own. An empty list asks for
    /// every scenario.
    /// </summary>
    public bool IsSelected(IReadOnlyCollection<string> names) => names.Count is 0 || names.Contains(Id) || names.Contains(Name);
}
