using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FulcrumFS;

/// <summary>
/// Extension methods for mapping the endpoints of a FulcrumFS service.
/// </summary>
public static class RemoteServerEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the endpoints of the FulcrumFS service: <c>GET /version</c>, which needs no key, and those of each role that is configured, which need one.
    /// </summary>
    /// <param name="endpoints">The application, or a group whose prefix the addresses of the service get.</param>
    /// <returns>A builder for conventions that apply to all endpoints of the service.</returns>
    /// <remarks>
    /// <para>
    /// The application must call <c>UseApiResponseHandling</c> of Singulink.Net.Http.Api.Service, which reports the errors of the endpoints to the clients.
    /// </para>
    /// <para>
    /// The service checks its keys by itself and uses neither the authentication nor the authorization of ASP.NET Core. In an application whose fallback
    /// policy asks for a user, call <c>AllowAnonymous</c> on the builder that is returned.</para>
    /// <para>
    /// Keys are sent with every request, so clients on other machines must reach the service over TLS.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The services were not registered with
    /// <see cref="RemoteServerServiceCollectionExtensions.AddFulcrumFSRemoteServer(IServiceCollection, Action{RemoteServerOptions})"/>.</exception>
    /// <exception cref="OptionsValidationException">The <see cref="RemoteServerOptions"/> are not valid.</exception>
    public static IEndpointConventionBuilder MapFulcrumFSRemoteServer(this IEndpointRouteBuilder endpoints)
    {
        if (endpoints.ServiceProvider.GetService<RemoteServerGate>() is null)
        {
            throw new InvalidOperationException(
                $"The FulcrumFS service requires its services. Register them with {nameof(RemoteServerServiceCollectionExtensions.AddFulcrumFSRemoteServer)}.");
        }

        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<RemoteServerOptions>>().Value;
        var info = RemoteServerInfo.Create(options);
        var group = endpoints.MapGroup(string.Empty);

        group.MapGet("/version", () => TypedResults.Json(info, RemoteServerJsonContext.Default.RemoteServerInfo));

        if (options.Backups is not null)
            BackupEndpoints.Map(group);

        return group;
    }
}
