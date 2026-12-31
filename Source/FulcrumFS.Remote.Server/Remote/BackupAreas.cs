using System.Collections.Immutable;
using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote;

/// <summary>
/// The areas for backups that the service has, which are none if it does not have the role.
/// </summary>
internal sealed class BackupAreas(IOptions<RemoteServerOptions> options)
{
    /// <summary>
    /// Gets all areas, in the order of their names.
    /// </summary>
    public ImmutableArray<BackupArea> All { get; } =
        options.Value.Backups is { } backups ? [.. backups.Areas.Select(a => new BackupArea(a.Key, a.Value)).OrderBy(a => a.Name, StringComparer.Ordinal)] : [];

    /// <summary>
    /// Gets the area with a name, whose case does not matter.
    /// </summary>
    public BackupArea Get(string name) => All.First(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
