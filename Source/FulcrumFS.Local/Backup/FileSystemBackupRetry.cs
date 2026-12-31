using System.Diagnostics;

namespace FulcrumFS.Backup;

/// <summary>
/// The time for which a file that somebody holds open is tried again. It begins when the file was first found to be in use.
/// </summary>
internal struct FileSystemBackupRetry(TimeSpan wait)
{
    private static readonly TimeSpan _delay = TimeSpan.FromMilliseconds(50);

    private long _start;

    /// <summary>
    /// Returns <see langword="true"/> if there is time for another attempt, which the caller makes after <see cref="WaitAsync"/>.
    /// </summary>
    public bool CanRetry()
    {
        if (_start is 0)
            _start = Stopwatch.GetTimestamp();

        return Stopwatch.GetElapsedTime(_start) < wait;
    }

    /// <summary>
    /// Waits for as long as there is between two attempts.
    /// </summary>
    public static Task WaitAsync(CancellationToken cancellationToken) => Task.Delay(_delay, cancellationToken);

    /// <summary>
    /// Waits for as long as there is between two attempts, in a call that has no other way.
    /// </summary>
    public static void Wait() => Thread.Sleep(_delay);
}
