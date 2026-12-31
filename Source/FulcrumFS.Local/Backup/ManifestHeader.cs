namespace FulcrumFS.Backup;

/// <summary>
/// The header of a manifest: the runs it covers, the run before them, and the times of its newest run (the plan's 10.2).
/// </summary>
internal sealed record ManifestHeader
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ManifestHeader"/> class.
    /// </summary>
    /// <param name="newest">The change set of the newest run that the manifest covers.</param>
    /// <param name="firstRun">The first run it covers, which is the run of <paramref name="newest"/> unless the manifest is a merged one.</param>
    /// <param name="previous">The change set of the last run of the manifest before it, or <see langword="null"/> at a base.</param>
    /// <param name="times">The times of the newest run.</param>
    /// <exception cref="ArgumentException">The runs are not in order: <paramref name="previous"/>, <paramref name="firstRun"/>, <paramref name="newest"/>.
    /// </exception>
    public ManifestHeader(ChangeSetReference newest, long firstRun, ChangeSetReference? previous, BackupRunTimes times)
    {
        if (newest == default || previous == default(ChangeSetReference))
            throw new ArgumentException("The default value does not name a change set.");

        BackupText.ThrowIfNotRun(firstRun);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstRun, newest.Run);

        if (previous?.Run >= firstRun)
            throw new ArgumentException("The run before those of a manifest must have a lower number.", nameof(previous));

        Newest = newest;
        FirstRun = firstRun;
        Previous = previous;
        Times = times;
    }

    /// <summary>
    /// Gets the change set of the newest run that the manifest covers.
    /// </summary>
    public ChangeSetReference Newest { get; }

    /// <summary>
    /// Gets the first run that the manifest covers.
    /// </summary>
    public long FirstRun { get; }

    /// <summary>
    /// Gets the last run that the manifest covers, which differs from the first in a merged manifest.
    /// </summary>
    public long LastRun => Newest.Run;

    /// <summary>
    /// Gets the change set of the last run of the manifest before this one, or <see langword="null"/> at a base.
    /// </summary>
    public ChangeSetReference? Previous { get; }

    /// <summary>
    /// Gets the times of the newest run, as its change set records them.
    /// </summary>
    public BackupRunTimes Times { get; }
}
