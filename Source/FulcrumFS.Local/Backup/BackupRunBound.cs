using System.Globalization;

namespace FulcrumFS.Backup;

/// <summary>
/// A run and a time by which something had certainly happened for it and for every run before it, written as
/// <c>0000000042 2026-11-11T02:00:00Z</c>.
/// </summary>
internal readonly record struct BackupRunBound
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupRunBound"/> struct.
    /// </summary>
    /// <param name="run">The number of the run.</param>
    /// <param name="time">The time, in UTC. It is kept to the second and rounded up (see <see cref="BackupTime"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="run"/> is not a run number, or <paramref name="time"/> is not in UTC.</exception>
    public BackupRunBound(long run, DateTime time)
    {
        BackupText.ThrowIfNotRun(run);

        Run = run;
        Time = BackupTime.RoundUp(time);
    }

    /// <summary>
    /// Gets the number of the run. Zero in the default value.
    /// </summary>
    public long Run { get; }

    /// <summary>
    /// Gets the time, in UTC to the second.
    /// </summary>
    public DateTime Time { get; }

    /// <summary>
    /// Returns the text of the run and the time.
    /// </summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Run:D10} {BackupTime.ToText(Time)}");
}
