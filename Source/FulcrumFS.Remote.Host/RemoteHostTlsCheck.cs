using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace FulcrumFS.Remote.Host;

/// <summary>
/// Keeps the service from running at an address that other machines reach without TLS, unless the setting <see cref="AllowWithoutTlsName"/> is on.
/// </summary>
/// <remarks>
/// It goes by the addresses that the server has bound, wherever they come from, so it comes when the server listens already and stops it again.
/// </remarks>
internal sealed partial class RemoteHostTlsCheck(IServer server, IConfiguration configuration, ILogger<RemoteHostTlsCheck> logger) : IHostedLifecycleService
{
    /// <summary>
    /// The name of the setting that allows such addresses, for a service behind a proxy that ends TLS.
    /// </summary>
    public const string AllowWithoutTlsName = "AllowWithoutTls";

    /// <summary>
    /// Reads the setting.
    /// </summary>
    /// <exception cref="RemoteHostException">The value is not <c>true</c> or <c>false</c>.</exception>
    public static bool IsAllowedWithoutTls(IConfiguration configuration)
    {
        return configuration[AllowWithoutTlsName] switch {
            null => false,
            var text when bool.TryParse(text, out bool value) => value,
            _ => throw new RemoteHostException($"The setting '{AllowWithoutTlsName}' must be true or false."),
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> if other machines can reach the address and what they send is not encrypted.
    /// </summary>
    public static bool IsReachableWithoutTls(string address)
    {
        var binding = BindingAddress.Parse(address);

        if (binding.IsUnixPipe || binding.IsNamedPipe || !binding.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            return false;

        return !binding.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !(IPAddress.TryParse(binding.Host, out var ip) && IPAddress.IsLoopback(ip));
    }

    /// <inheritdoc/>
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var addresses = (server.Features.Get<IServerAddressesFeature>()?.Addresses ?? []).Where(IsReachableWithoutTls).ToList();

        if (addresses.Count > 0 && !IsAllowedWithoutTls(configuration))
        {
            throw new RemoteHostException(
                $"Other machines can reach the service at {string.Join(" and ", addresses.Select(a => $"'{a}'"))} without TLS, so whoever can read the " +
                "traffic can take the access keys from it. Configure an address with a certificate, or listen on the loopback address behind a proxy that has " +
                $"one. If the proxy is on another machine, set '{AllowWithoutTlsName}' to true.");
        }

        foreach (string address in addresses)
            LogWithoutTls(address);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        LogLevel.Warning,
        "Other machines can reach the service at '{Address}' without TLS, which the setting '" + AllowWithoutTlsName + "' allows. Whoever can read the " +
        "traffic there can take the access keys from it.")]
    private partial void LogWithoutTls(string address);
}
