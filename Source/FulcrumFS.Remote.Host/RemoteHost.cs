using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Singulink.Net.Http.Api.Service;

namespace FulcrumFS.Remote.Host;

/// <summary>
/// The web application that is the FulcrumFS service. The endpoints of all its roles come from <c>MapFulcrumFSRemoteServer</c>, so an application that has a
/// host of its own can do the same.
/// </summary>
internal static partial class RemoteHost
{
    /// <summary>
    /// Creates the application from the usual sources of configuration: <c>appsettings.json</c> in the current directory, the environment and the arguments.
    /// The addresses, the certificate and the limits of the server are in the section <c>Kestrel</c>.
    /// </summary>
    /// <param name="args">The arguments of the program.</param>
    /// <param name="configure">Changes the builder before the application is built, for the tests.</param>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">The configuration of the service is not valid.</exception>
    public static WebApplication Create(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.AddFulcrumFSRemoteServer(builder.Configuration);
        builder.Services.AddApiExceptionHandler();
        builder.Services.AddHealthChecks();

        configure?.Invoke(builder);

        var app = builder.Build();

        app.UseApiResponseHandling();
        app.MapHealthChecks("/health");
        app.MapFulcrumFSRemoteServer();

        app.Lifetime.ApplicationStarted.Register(() => {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];

            foreach (string address in addresses.Where(IsReachableWithoutTls))
                LogWithoutTls(app.Logger, address);
        });

        return app;
    }

    /// <summary>
    /// Returns <see langword="true"/> if other machines can reach the address and what they send is not encrypted.
    /// </summary>
    internal static bool IsReachableWithoutTls(string address)
    {
        var binding = BindingAddress.Parse(address);

        if (binding.IsUnixPipe || binding.IsNamedPipe || !binding.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            return false;

        return !binding.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !(IPAddress.TryParse(binding.Host, out var ip) && IPAddress.IsLoopback(ip));
    }

    [LoggerMessage(
        LogLevel.Warning,
        "Other machines can reach the service at '{Address}' without TLS, so whoever can read the traffic can take the access keys from it. Configure an " +
        "address with a certificate, or listen on the loopback address behind a proxy that has one.")]
    private static partial void LogWithoutTls(ILogger logger, string address);
}
