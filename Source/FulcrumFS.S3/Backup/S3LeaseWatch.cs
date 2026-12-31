namespace FulcrumFS.Backup;

/// <summary>
/// Remembers since when the lease of a chain has not changed, for as long as the process runs (the plan's 10.11). Whoever is refused does not wait, and a
/// provider can hand out another target object each time, so nothing else could tell a later call that a whole lease period has passed.
/// </summary>
internal static class S3LeaseWatch
{
    private static readonly Lock _sync = new();
    private static readonly Dictionary<string, (string Tag, long Since)> _leases = new(StringComparer.Ordinal);

    /// <summary>
    /// Notes the tag that a lease has now, and returns how much longer it must not change before it can be taken from its holder. Zero is that it can be taken.
    /// </summary>
    /// <param name="key">What tells the lease from every other in the process.</param>
    /// <param name="tag">The tag, which was read before the call.</param>
    /// <param name="period">How long a holder that does not renew its lease keeps it.</param>
    /// <param name="timeProvider">The clock, of which only the monotonic reading is used.</param>
    public static TimeSpan Observe(string key, string tag, TimeSpan period, TimeProvider timeProvider)
    {
        lock (_sync)
        {
            if (!_leases.TryGetValue(key, out var lease) || lease.Tag != tag)
                _leases[key] = lease = (tag, timeProvider.GetTimestamp());

            var remaining = period - timeProvider.GetElapsedTime(lease.Since);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Forgets a lease that is no longer watched.
    /// </summary>
    public static void Forget(string key)
    {
        lock (_sync)
            _leases.Remove(key);
    }
}
