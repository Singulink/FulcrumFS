using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FulcrumFS.Remote;

/// <summary>
/// Keeps refused requests from filling the log, since whoever reaches the service can make as many as they like. Refusals of one kind have the same address,
/// reason and key. In each minute the first of a kind is logged, and the rest are counted. The counts are logged when the minute is over, or when the service
/// stops.
/// </summary>
/// <remarks>
/// Only so many kinds are told apart in a minute, and what goes beyond them has one count. Requests that name no key of the service, those that name one with
/// another secret, and those with a valid key have an allowance each, so that nobody can hide what is done with a key by making requests without it.
/// </remarks>
internal sealed partial class RemoteRefusalCounts : IHostedService, IDisposable
{
    /// <summary>
    /// The number of kinds that name no key of the service.
    /// </summary>
    public const int MaxKinds = 50;

    /// <summary>
    /// The number of kinds that name a key with another secret, and that of those with a valid key.
    /// </summary>
    public const int MaxKindsWithKey = 25;

    private static readonly TimeSpan _period = TimeSpan.FromMinutes(1);

    private readonly ILogger _logger;
    private readonly ITimer _timer;
    private readonly Lock _lock = new();

    // Null until the first refusal of a minute.
    private Allowances? _allowances;

    public RemoteRefusalCounts(TimeProvider timeProvider, ILogger<RemoteServerGate> logger)
    {
        _logger = logger;
        _timer = timeProvider.CreateTimer(_ => LogCountsOfTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Counts a refusal, and returns <see langword="true"/> if it is one to log.
    /// </summary>
    public bool Add(IPAddress? address, RemoteKeyRefusal reason, string? keyId)
    {
        lock (_lock)
        {
            if (_allowances is null)
            {
                _allowances = new();
                _timer.Change(_period, Timeout.InfiniteTimeSpan);
            }

            var allowance = reason switch {
                RemoteKeyRefusal.WrongArea or RemoteKeyRefusal.RightMissing => _allowances.ValidKey,
                RemoteKeyRefusal.WrongSecret => _allowances.WrongSecret,
                _ => _allowances.NoKey,
            };

            return allowance.Add((address, reason, keyId));
        }
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        LogCounts();
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public void Dispose() => _timer.Dispose();

    private void LogCountsOfTimer()
    {
        try
        {
            LogCounts();
        }
#pragma warning disable RCS1075 // Avoid empty catch clause that catches System.Exception
        catch (Exception)
        {
            // Nobody catches what the callback of a timer throws, so it would end the process, and a logger throws when one of its providers fails (a log
            // that is full, for example). Counts that cannot be logged are lost.
        }
#pragma warning restore RCS1075
    }

    private void LogCounts()
    {
        Allowances? allowances;

        lock (_lock)
            (allowances, _allowances) = (_allowances, null);

        if (allowances is null)
            return;

        foreach (var allowance in (Allowance[])[allowances.ValidKey, allowances.WrongSecret, allowances.NoKey])
        {
            foreach (var ((address, reason, keyId), count) in allowance.Counts.Where(c => c.Value > 0))
                LogMore(count, address, reason, keyId ?? "not known");

            if (allowance.OtherCount > 0)
                LogOthers(allowance.OtherCount, allowance.Description);
        }
    }

    [LoggerMessage(
        LogLevel.Warning, "Refused {Count} more requests from {RemoteAddress} within a minute of the one that was logged ({Reason}, key ID: {KeyId}).")]
    private partial void LogMore(int count, IPAddress? remoteAddress, RemoteKeyRefusal reason, string keyId);

    [LoggerMessage(LogLevel.Warning, "Refused {Count} more requests {Description} within a minute, of more kinds than are logged one by one.")]
    private partial void LogOthers(int count, string description);

    private sealed class Allowances
    {
        public Allowance NoKey { get; } = new(MaxKinds, "without a key of the service");

        public Allowance WrongSecret { get; } = new(MaxKindsWithKey, "with the ID of a key and another secret");

        public Allowance ValidKey { get; } = new(MaxKindsWithKey, "with a valid key");
    }

    private sealed class Allowance(int maxKinds, string description)
    {
        public string Description => description;

        // By the kind, the refusals that were not logged one by one.
        public Dictionary<(IPAddress? Address, RemoteKeyRefusal Reason, string? KeyId), int> Counts { get; } = [];

        public int OtherCount { get; private set; }

        public bool Add((IPAddress? Address, RemoteKeyRefusal Reason, string? KeyId) kind)
        {
            if (Counts.TryGetValue(kind, out int count))
            {
                Counts[kind] = count + 1;
                return false;
            }

            if (Counts.Count < maxKinds)
            {
                Counts.Add(kind, 0);
                return true;
            }

            OtherCount++;
            return false;
        }
    }
}
