namespace FulcrumFS;

/// <summary>
/// What a housekeeping run is told about the deleted files it may remove while no backup policy is attached: nothing, the deletions that were recorded
/// up to an instant, or every deletion that is finished.
/// </summary>
/// <remarks>
/// <para>
/// The removal rule of the instance gives a run this one thing (the plan's 7.4; see <see cref="DeletedFileRemoval"/>), and the steps that release and
/// file deletions do not know which rule it came from: a delay gives now less the delay, an external backup gives the start of its last completed
/// backup, a manual rule gives what the caller passed, and removal at commit gives <see cref="Everything"/>.</para>
/// <para>
/// <b>The default value is <see cref="None"/>, which removes nothing,</b> so a cut-off that was never set takes no file away from readers. A run with
/// no cut-off still does everything else, and still frees the space of a file that readers had already lost: a group that has the whole-file delete
/// marker, or one that is already in the retained directory.</para>
/// <para>
/// <b>When a deletion is due:</b> a committed deletion, and a waiting file as a whole, is due when its time plus one second is not after the instant.
/// The time is that of the line that committed the deletion, or the one in the name of the waiting file, each cut down to the second, so a deletion
/// committed at any moment of a second is taken as committed at the end of it. Compared without that second, a file added just after an external
/// backup began and deleted within the same second would be removed on the strength of a backup that may not hold it.</para>
/// </remarks>
internal readonly struct RepoRunCutOff : IEquatable<RepoRunCutOff>
{
    private readonly DateTime _instant;
    private readonly Kind _kind;

    private RepoRunCutOff(Kind kind, DateTime instant)
    {
        _kind = kind;
        _instant = instant;
    }

    private enum Kind : byte
    {
        None,
        Instant,
        Everything,
    }

    /// <summary>
    /// Gets the cut-off that releases no deletion.
    /// </summary>
    public static RepoRunCutOff None => default;

    /// <summary>
    /// Gets the cut-off under which every committed deletion is due, with no comparison of times at all, which is what removal at commit asks of a
    /// run. A cut-off of "now" would let a clock decide where none is needed: a clock stepped back would hide fresh deletions.
    /// </summary>
    public static RepoRunCutOff Everything => new(Kind.Everything, default);

    /// <summary>
    /// Gets a value indicating whether the cut-off releases no deletion.
    /// </summary>
    public bool IsNone => _kind is Kind.None;

    /// <summary>
    /// Gets a value indicating whether every committed deletion is due.
    /// </summary>
    public bool IsEverything => _kind is Kind.Everything;

    /// <summary>
    /// Gets the instant up to which deletions are released, in UTC, or <see langword="null"/> for <see cref="None"/> and <see cref="Everything"/>.
    /// </summary>
    public DateTime? Instant => _kind is Kind.Instant ? _instant : null;

    public static bool operator ==(RepoRunCutOff left, RepoRunCutOff right) => left.Equals(right);

    public static bool operator !=(RepoRunCutOff left, RepoRunCutOff right) => !left.Equals(right);

    /// <summary>
    /// Gets the cut-off that releases the deletions recorded up to an instant.
    /// </summary>
    /// <param name="instant">The instant. A time of unspecified kind is taken to be UTC.</param>
    public static RepoRunCutOff At(DateTime instant) => new(Kind.Instant, JournalTime.ToUtc(instant));

    /// <summary>
    /// Returns this cut-off with an instant that is later than the specified time taken as that time: a run is never told to remove what is recorded
    /// as deleted after now.
    /// </summary>
    public RepoRunCutOff NotAfter(DateTime utcNow) => _kind is Kind.Instant && _instant > utcNow ? new(Kind.Instant, utcNow) : this;

    /// <summary>
    /// Returns <see langword="true"/> if a deletion that was committed at the specified time, or a waiting file whose name holds it, is due.
    /// </summary>
    /// <param name="writtenTime">The time of the line that committed the deletion, or the time in the name of the waiting file, in UTC to the
    /// second.</param>
    public bool IsDue(DateTime writtenTime) => _kind switch
    {
        Kind.Everything => true,

        // The second is added to the smaller side with the subtraction on the other, so that the largest time a name can hold does not overflow.
        Kind.Instant => _instant.Ticks >= TimeSpan.TicksPerSecond && writtenTime.Ticks <= _instant.Ticks - TimeSpan.TicksPerSecond,
        _ => false,
    };

    /// <summary>
    /// Returns the first instant of a cut-off at which a deletion that was committed at the specified time, or a waiting file whose name holds it,
    /// is due (see <see cref="IsDue"/>): one second after it. What works out when a deletion becomes due goes by this, so that it and the cut-off
    /// cannot come apart.
    /// </summary>
    /// <param name="writtenTime">The time of the line that committed the deletion, or the time in the name of the waiting file.</param>
    public static DateTime GetFirstDueInstant(DateTime writtenTime) =>
        writtenTime.Ticks > DateTime.MaxValue.Ticks - TimeSpan.TicksPerSecond ? DateTime.MaxValue : writtenTime.AddTicks(TimeSpan.TicksPerSecond);

    /// <summary>
    /// Returns <see langword="true"/> if a day folder of the specified date can hold a waiting file that is due, so that a run opens it.
    /// </summary>
    /// <param name="date">The date of the day folder, in UTC.</param>
    public bool CanHoldDueRecord(DateTime date) => _kind switch
    {
        Kind.Everything => true,
        Kind.Instant => date.Date <= _instant.Date,
        _ => false,
    };

    /// <inheritdoc/>
    public bool Equals(RepoRunCutOff other) => _kind == other._kind && _instant == other._instant;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RepoRunCutOff other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_kind, _instant);

    /// <inheritdoc/>
    public override string ToString() => _kind switch
    {
        Kind.Everything => "Everything",
        Kind.Instant => _instant.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        _ => "None",
    };
}
