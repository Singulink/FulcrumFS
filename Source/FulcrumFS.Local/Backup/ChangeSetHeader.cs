namespace FulcrumFS.Backup;

/// <summary>
/// The header of a change set: what tells it from every other, the change set before it, and the times of its run (the plan's 9.2).
/// </summary>
internal sealed record ChangeSetHeader
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ChangeSetHeader"/> class.
    /// </summary>
    /// <param name="reference">The number and the ID of the change set.</param>
    /// <param name="previous">The last change set that the repository sealed before this one, or <see langword="null"/> for its first.</param>
    /// <param name="times">The times of the run.</param>
    /// <exception cref="ArgumentException"><paramref name="reference"/> is the default value, or <paramref name="previous"/> does not have a lower number.
    /// </exception>
    public ChangeSetHeader(ChangeSetReference reference, ChangeSetReference? previous, BackupRunTimes times)
    {
        if (reference == default || previous == default(ChangeSetReference))
            throw new ArgumentException("The default value does not name a change set.");

        if (previous?.Run >= reference.Run)
            throw new ArgumentException("The change set before another must have a lower number.", nameof(previous));

        Reference = reference;
        Previous = previous;
        Times = times;
    }

    /// <summary>
    /// Gets the number and the random ID of the change set.
    /// </summary>
    public ChangeSetReference Reference { get; }

    /// <summary>
    /// Gets the last change set that the repository sealed before this one, or <see langword="null"/> if this is its first. Numbers can have gaps, so it is
    /// not always the number below.
    /// </summary>
    public ChangeSetReference? Previous { get; }

    /// <summary>
    /// Gets the times of the run.
    /// </summary>
    public BackupRunTimes Times { get; }
}
