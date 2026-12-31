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
    /// <remarks>
    /// An endpoint is mapped on one of the groups below and nowhere else, and is added with its right to the list of the endpoints in the tests
    /// (<c>RemoteServerGateTests</c>), which fail for one that the list does not have or that is on the wrong group. One that is mapped on
    /// <paramref name="endpoints"/> itself has no gate, and then the service answers no request at all
    /// (see <see cref="RemoteServerRightMetadata.Require"/>).
    /// </remarks>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        // The endpoints that read chains are mapped on the first group, and those that write them on the second.
        MapGroup(endpoints, RemoteServerRights.BackupRead);
        MapGroup(endpoints, RemoteServerRights.BackupWrite);
    }

    /// <summary>
    /// Maps a group for the endpoints that need a right, with the gate before each of them. There is no way to map an endpoint here that needs none.
    /// Only an endpoint behind the gate can take a <see cref="BackupArea"/> or a <see cref="RemoteServerAccess"/> as a parameter.
    /// </summary>
    /// <remarks>
    /// The gate comes before everything that is added to the group too, such as middleware by a convention.
    /// </remarks>
    public static RouteGroupBuilder MapGroup(IEndpointRouteBuilder endpoints, RemoteServerRights right)
    {
        var group = endpoints.MapGroup($"/backups/{{{AreaParameterName}}}");
        var gate = endpoints.ServiceProvider.GetRequiredService<RemoteServerGate>();

        gate.Guard(group, right, context => {
            // A name that no area can have is not compared at all: it can have letters whose lower case is that of a letter in the name of an area.
            string name = (string)context.GetRouteValue(AreaParameterName)!;
            return RemoteName.GetProblem(name) is null ? BackupArea.GetScope(name) : null;
        });

        // The conventions of the inner group are applied first, so the gate is put around what they do.
        return group.MapGroup(string.Empty);
    }
}
