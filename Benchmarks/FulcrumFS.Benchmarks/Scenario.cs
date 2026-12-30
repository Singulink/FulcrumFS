namespace FulcrumFS.Benchmarks;

/// <summary>
/// One thing to measure at one level of concurrency.
/// </summary>
/// <param name="Name">The name, which the levels of concurrency of a scenario share.</param>
/// <param name="Concurrency">The number of operations that are under way at the same time.</param>
/// <param name="EstimatedSeconds">Roughly how long a full pass of the scenario takes with its set-up and removal, for the first estimates of the time that
/// is left.</param>
/// <param name="Description">What one operation does.</param>
/// <param name="SetUpAsync">Prepares the repository, which is not measured, and returns what is.</param>
internal sealed record Scenario(
    string Name, int Concurrency, double EstimatedSeconds, string Description, Func<ScenarioContext, Task<Workload>> SetUpAsync)
{
    public string Id => $"{Name}-c{Concurrency}";
}
