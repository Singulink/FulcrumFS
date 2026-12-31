using System.Reflection;

namespace FulcrumFS.Remote;

/// <summary>
/// What <c>GET /version</c> answers: which service this is, and for each role that it has, the versions of the contract that it speaks. A client goes by those
/// and not by the version of the service: it uses the newest one that both speak, and refuses a service with which it has none in common.
/// </summary>
/// <param name="Service">Always <see cref="ServiceName"/>, which tells the service from another one at the same address.</param>
/// <param name="Version">The version of the package.</param>
/// <param name="Backups">The contract for backups, or <see langword="null"/>, which is left out, if the service does not have the role.</param>
internal sealed record RemoteServerInfo(string Service, string Version, RemoteServerContract? Backups)
{
    public const string ServiceName = "FulcrumFS";

    /// <summary>
    /// The versions of the contract for backups that this version of the service speaks. A request that does not say which one it uses is of version 1.
    /// </summary>
    public static readonly RemoteServerContract BackupContract = new(MinVersion: 1, MaxVersion: 1);

    public static RemoteServerInfo Create(RemoteServerOptions options)
    {
        string version = typeof(RemoteServerInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

        // Without the commit that the build adds to it.
        return new RemoteServerInfo(ServiceName, version.Split('+')[0], options.Backups is null ? null : BackupContract);
    }
}
