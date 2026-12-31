using System.Diagnostics;

namespace FulcrumFS.Backup;

/// <summary>
/// Keeps the writes to one key to the rate that a service allows, by making the next one wait (the plan's 10.11). Cloudflare R2 allows one a second.
/// </summary>
/// <remarks>
/// It is one for the process, because the writers of a chain come one after another, each from a target object of its own. The objects that a commit puts and
/// the lease are paced: only they are written again and again.
/// </remarks>
internal static class S3WritePacer
{
    private static readonly Lock _sync = new();

    // When the last write to a key began or is going to begin. Entries that are older than any interval are removed.
    private static readonly Dictionary<string, long> _writes = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns once a write to the key can begin.
    /// </summary>
    /// <param name="key">What tells the key from every other in the process.</param>
    /// <param name="interval">The least time between the starts of two writes.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public static async ValueTask WaitAsync(string key, TimeSpan interval, CancellationToken cancellationToken)
    {
        if (interval <= TimeSpan.Zero)
            return;

        long intervalTicks = (long)(interval.TotalSeconds * Stopwatch.Frequency);
        long now = Stopwatch.GetTimestamp();
        long start = now;

        lock (_sync)
        {
            if (_writes.TryGetValue(key, out long last))
                start = Math.Max(now, last + intervalTicks);

            // Removing an entry while the dictionary is enumerated is allowed.
            foreach (var (otherKey, otherStart) in _writes)
            {
                if (otherStart + intervalTicks < now)
                    _writes.Remove(otherKey);
            }

            _writes[key] = start;
        }

        if (start > now)
            await Task.Delay(Stopwatch.GetElapsedTime(now, start), cancellationToken).ConfigureAwait(false);
    }
}
