using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace FulcrumFS.Remote.Host;

/// <summary>
/// Keeps the service from running at an address that other machines reach without TLS, unless the setting <see cref="AllowWithoutTlsName"/> is on.
/// </summary>
/// <remarks>
/// The addresses in the configuration are checked before the start, so that no client sends a key to one. When the server listens, this checks those that it has
/// bound, wherever they come from, and stops it again.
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
    /// Returns the addresses that the server will listen on by the configuration, as the web server and its host choose between the settings that have some.
    /// There are none if no setting does, when it listens on the loopback address.
    /// </summary>
    public static IEnumerable<string> GetConfiguredAddresses(IConfiguration configuration)
    {
        // As in the configuration of an endpoint, which Kestrel has read already, each has a URL.
        var endpoints = configuration.GetSection("Kestrel:Endpoints").GetChildren().Select(e => e["Url"]!).ToList();
        string? urls = configuration[WebHostDefaults.ServerUrlsKey];

        if (string.IsNullOrEmpty(urls))
            urls = $"{GetUrls(WebHostDefaults.HttpPortsKey, "http")};{GetUrls(WebHostDefaults.HttpsPortsKey, "https")}";

        string[] addresses = urls.Split(';', StringSplitOptions.RemoveEmptyEntries);
        bool isPreferred = configuration[WebHostDefaults.PreferHostingUrlsKey] is { } text && (text is "1" || (bool.TryParse(text, out bool value) && value));

        return endpoints.Count is 0 || (isPreferred && addresses.Length > 0) ? addresses : endpoints;

        string GetUrls(string portsKey, string scheme)
        {
            string[] ports = (configuration[portsKey] ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return string.Join(';', ports.Select(p => $"{scheme}://*:{p}"));
        }
    }

    /// <summary>
    /// Returns those of the addresses that other machines can reach without TLS.
    /// </summary>
    /// <exception cref="RemoteHostException">There are some, and the setting does not allow them, or an address is not valid.</exception>
    public static IReadOnlyList<string> Check(IEnumerable<string> addresses, IConfiguration configuration)
    {
        var reachable = addresses.Where(IsReachableWithoutTls).ToList();

        if (reachable.Count > 0 && !IsAllowedWithoutTls(configuration))
        {
            throw new RemoteHostException(
                $"Other machines can reach the service at {string.Join(" and ", reachable.Select(a => $"'{a}'"))} without TLS, so whoever can read the " +
                "traffic can take the access keys from it. Configure an address with a certificate, or listen on the loopback address behind a proxy that has " +
                $"one. If the proxy is on another machine, set '{AllowWithoutTlsName}' to true.");
        }

        return reachable;
    }

    /// <summary>
    /// Returns <see langword="true"/> if other machines can reach the address and what they send is not encrypted.
    /// </summary>
    public static bool IsReachableWithoutTls(string address)
    {
        BindingAddress binding;

        try
        {
            binding = BindingAddress.Parse(address);
        }
        catch (FormatException ex)
        {
            throw new RemoteHostException($"The address '{address}' is not valid: {ex.Message}");
        }

        if (binding.IsUnixPipe || binding.IsNamedPipe || !binding.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            return false;

        // As the server decides it: a name that is not one of these is not looked up, and stands for every address of the machine.
        return !binding.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !(binding.Host.Length > ".localhost".Length && binding.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) &&
            !(IPAddress.TryParse(binding.Host, out var ip) && IPAddress.IsLoopback(ip));
    }

    /// <inheritdoc/>
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        foreach (string address in Check(server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [], configuration))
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
