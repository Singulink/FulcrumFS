using System.Net;
using Microsoft.Extensions.Logging;

namespace FulcrumFS.Remote;

/// <summary>
/// Keeps refused requests from filling the log, since whoever reaches the service can make as many as they like. Refusals of one kind have the same address,
/// reason and key. In each minute the first of a kind is logged, and the rest are counted.
/// </summary>
/// <remarks>
/// The counts are logged with the first refusal after the minute, so those of the last requests are not logged until there is another one. Only
/// <see cref="MaxKinds"/> kinds are told apart in a minute, and what goes beyond them has one count.
/// </remarks>
internal sealed partial class RemoteRefusalCounts(TimeProvider timeProvider, ILogger<RemoteServerGate> logger)
{
    public const int MaxKinds = 100;

    private static readonly TimeSpan _period = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();

    // By the kind, the refusals that were not logged in this minute.
    private Dictionary<(IPAddress? Address, RemoteKeyRefusal Reason, string? KeyId), int> _counts = [];
    private int _otherCount;
    private long _periodStart = timeProvider.GetTimestamp();

    /// <summary>
    /// Counts a refusal, and returns <see langword="true"/> if it is one to log.
    /// </summary>
    public bool Add(IPAddress? address, RemoteKeyRefusal reason, string? keyId)
    {
        var kind = (address, reason, keyId);
        Dictionary<(IPAddress? Address, RemoteKeyRefusal Reason, string? KeyId), int>? endedCounts = null;
        int endedOtherCount = 0;
        bool isFirst = false;

        lock (_lock)
        {
            if (timeProvider.GetElapsedTime(_periodStart) >= _period)
            {
                (endedCounts, _counts) = (_counts, []);
                (endedOtherCount, _otherCount) = (_otherCount, 0);
                _periodStart = timeProvider.GetTimestamp();
            }

            if (_counts.TryGetValue(kind, out int count))
                _counts[kind] = count + 1;
            else if (isFirst = _counts.Count < MaxKinds)
                _counts.Add(kind, 0);
            else
                _otherCount++;
        }

        foreach (var ((endedAddress, endedReason, endedKeyId), count) in endedCounts?.Where(c => c.Value > 0) ?? [])
            LogMore(count, endedAddress, endedReason, endedKeyId ?? "not known");

        if (endedOtherCount > 0)
            LogOthers(endedOtherCount);

        return isFirst;
    }

    [LoggerMessage(
        LogLevel.Warning, "Refused {Count} more requests from {RemoteAddress} within a minute of the one that was logged ({Reason}, key ID: {KeyId}).")]
    private partial void LogMore(int count, IPAddress? remoteAddress, RemoteKeyRefusal reason, string keyId);

    [LoggerMessage(LogLevel.Warning, "Refused {Count} more requests within a minute, from more addresses than are logged one by one.")]
    private partial void LogOthers(int count);
}
