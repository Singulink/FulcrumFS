using Singulink.Enums;

namespace FulcrumFS.Remote;

/// <summary>
/// The names of the rights in the configuration.
/// </summary>
internal static class RemoteServerRightNames
{
    // What a name grants, which can be more than the right it names.
    private static readonly (string Name, RemoteServerRights Right, RemoteServerRights Grants)[] _backupRights =
    [
        ("backup-read", RemoteServerRights.BackupRead, RemoteServerRights.BackupRead),
        ("backup-write", RemoteServerRights.BackupWrite, RemoteServerRights.BackupRead | RemoteServerRights.BackupWrite),
    ];

    /// <summary>
    /// Reads the names of the rights in an area for backups.
    /// </summary>
    /// <param name="names">The names.</param>
    /// <param name="rights">The rights that they grant.</param>
    /// <param name="problem">What is wrong with them, as a part of a sentence. It does not repeat a name, which can be a key that was put in the wrong
    /// place.</param>
    public static bool TryParse(IEnumerable<string> names, out RemoteServerRights rights, [NotNullWhen(false)] out string? problem)
    {
        rights = RemoteServerRights.None;

        foreach (var (index, name) in names.Index())
        {
            var grants = _backupRights.FirstOrDefault(r => r.Name == name).Grants;

            if (grants is RemoteServerRights.None)
            {
                problem = $"number {index + 1} is not one of {string.Join(" and ", _backupRights.Select(r => $"'{r.Name}'"))}";
                return false;
            }

            rights |= grants;
        }

        problem = rights is RemoteServerRights.None ? "there are none" : null;
        return problem is null;
    }

    /// <summary>
    /// Returns the names that grant the rights, without those that another one includes.
    /// </summary>
    public static IEnumerable<string> GetNames(RemoteServerRights rights)
    {
        return GetNames([.. _backupRights.Where(r => rights.HasAllFlags(r.Grants))]);
    }

    /// <summary>
    /// Returns the name of a right, or of several with quotes between them, without those that another one includes.
    /// </summary>
    public static string GetName(RemoteServerRights right) => string.Join("' and '", GetNames([.. _backupRights.Where(r => right.HasAllFlags(r.Right))]));

    private static IEnumerable<string> GetNames(List<(string Name, RemoteServerRights Right, RemoteServerRights Grants)> rights) =>
        rights.Where(r => !rights.Any(other => other.Right != r.Right && other.Grants.HasAllFlags(r.Right))).Select(r => r.Name);
}
