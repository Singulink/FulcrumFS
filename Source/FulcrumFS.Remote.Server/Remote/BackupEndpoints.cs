using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FulcrumFS.Remote;

/// <summary>
/// The endpoints of the role that accepts backups, all of them below <c>/backups/{area}</c>.
/// </summary>
internal static class BackupEndpoints
{
    /// <summary>
    /// The name of the route parameter that has the name of the area.
    /// </summary>
    public const string AreaParameterName = "area";

    /// <summary>
    /// Maps the endpoints.
    /// </summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        // The endpoints that read chains are mapped on the first group, and those that write them on the second.
        MapGroup(endpoints, RemoteServerRights.BackupRead);
        MapGroup(endpoints, RemoteServerRights.BackupWrite);
    }

    /// <summary>
    /// Maps a group for the endpoints that need a right, with the gate before each of them. There is no way to map an endpoint here that needs none.
    /// </summary>
    public static RouteGroupBuilder MapGroup(IEndpointRouteBuilder endpoints, RemoteServerRights right)
    {
        var group = endpoints.MapGroup($"/backups/{{{AreaParameterName}}}");
        var gate = endpoints.ServiceProvider.GetRequiredService<RemoteServerGate>();
        gate.Guard(group, right, context => BackupArea.GetScope((string)context.GetRouteValue(AreaParameterName)!));

        return group;
    }
}
