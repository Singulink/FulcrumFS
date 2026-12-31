using Microsoft.AspNetCore.Builder;

namespace FulcrumFS.Remote;

/// <summary>
/// The metadata that the gate gives each endpoint that it is before (see <see cref="RemoteServerGate.Guard"/>): the right that a key needs for it.
/// </summary>
/// <param name="Right">The right.</param>
internal sealed record RemoteServerRightMetadata(RemoteServerRights Right)
{
    /// <summary>
    /// Fails for an endpoint of a role that the gate is not before.
    /// </summary>
    /// <exception cref="InvalidOperationException">The endpoint does not have the metadata.</exception>
    public static void Require(EndpointBuilder endpoint)
    {
        if (!endpoint.Metadata.OfType<RemoteServerRightMetadata>().Any())
        {
            throw new InvalidOperationException(
                $"The endpoint '{endpoint.DisplayName}' needs no access key. Map it on a group that the gate is before, such as one of " +
                $"{nameof(BackupEndpoints)}.{nameof(BackupEndpoints.MapGroup)}.");
        }
    }
}
