namespace FulcrumFS.Benchmarks;

/// <summary>
/// Everything that a comparison found out, which is the content of its JSON file.
/// </summary>
internal sealed record ComparisonReport
{
    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset EndedAt { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether every pass was made. A comparison writes its report after each pass, so that one that is stopped leaves what it
    /// has measured.
    /// </summary>
    public bool IsComplete { get; set; }

    public required bool IsQuick { get; init; }

    public required int Repetitions { get; init; }

    public string? Note { get; init; }

    public required string Root { get; init; }

    public required IReadOnlyDictionary<string, string> Machine { get; init; }

    /// <summary>
    /// Gets the two builds, the baseline first.
    /// </summary>
    public required IReadOnlyList<BuildInfo> Builds { get; init; }

    public List<ScenarioResult> Results { get; init; } = [];
}
