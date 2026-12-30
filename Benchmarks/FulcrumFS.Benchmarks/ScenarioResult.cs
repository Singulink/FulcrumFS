namespace FulcrumFS.Benchmarks;

/// <summary>
/// What one pass of a scenario with one version came to. The members are the fields of the JSON file.
/// </summary>
internal sealed record ScenarioResult
{
    public required string Scenario { get; init; }

    public required string Name { get; init; }

    public required int Concurrency { get; init; }

    /// <summary>
    /// Gets the version that was measured, <c>v3</c> or <c>v2</c>.
    /// </summary>
    public required string Target { get; init; }

    public int Repetition { get; init; } = 1;

    public DateTimeOffset StartedAt { get; init; }

    /// <summary>
    /// Gets why the pass has no measurement, or <see langword="null"/> if it has one.
    /// </summary>
    public string? Failure { get; init; }

    public int Operations { get; init; }

    public int WarmUpOperations { get; init; }

    public int FilesPerOperation { get; init; }

    public long BytesPerOperation { get; init; }

    public double ElapsedSeconds { get; init; }

    public double OperationsPerSecond { get; init; }

    public double MedianMilliseconds { get; init; }

    public double P95Milliseconds { get; init; }

    public double P99Milliseconds { get; init; }

    public double MaxMilliseconds { get; init; }

    public long AllocatedBytes { get; init; }

    /// <summary>
    /// Gets the peak working set of the process at the end of the measurement, which covers the set-up as well.
    /// </summary>
    public long PeakWorkingSetBytes { get; init; }

    /// <summary>
    /// Gets the number of threads of the thread pool at the end of the measurement.
    /// </summary>
    public int ThreadPoolThreads { get; init; }

    /// <summary>
    /// Gets the number of housekeeping runs that the repository made by itself during the measurement.
    /// </summary>
    public int ScheduledRuns { get; init; }

    public double SetUpSeconds { get; init; }

    /// <summary>
    /// Gets the time of the whole pass, with the set-up and the removal of what it made.
    /// </summary>
    public double TotalSeconds { get; init; }
}
