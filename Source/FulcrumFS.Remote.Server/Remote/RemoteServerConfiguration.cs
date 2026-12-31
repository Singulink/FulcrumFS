using Microsoft.Extensions.Configuration;

namespace FulcrumFS.Remote;

/// <summary>
/// Finds what the options do not show of the configuration that they were read from, and keeps its values out of messages.
/// </summary>
internal static class RemoteServerConfiguration
{
    private const string Hidden = "(not shown)";

    /// <summary>
    /// Returns the place of an area in the configuration, for a message. A name that no area can have is left out, since it can be a key that was put in the
    /// wrong place.
    /// </summary>
    public static string GetAreaPath(string areaName) =>
        $"{nameof(RemoteServerOptions.Backups)}:{nameof(RemoteServerBackupsOptions.Areas)}:{(RemoteName.GetProblem(areaName) is null ? areaName : Hidden)}";

    /// <summary>
    /// Returns the problems of the section <c>Backups</c> that are lost when it is read into the options.
    /// </summary>
    /// <param name="configuration">The configuration that has the section.</param>
    /// <param name="backups">The section.</param>
    public static List<string> GetProblems(IConfiguration configuration, IConfigurationSection backups)
    {
        var problems = new List<string>();
        IConfigurationProvider[] providers = configuration is IConfigurationRoot root ? [.. root.Providers] : [];

        foreach (var area in backups.GetSection(nameof(RemoteServerBackupsOptions.Areas)).GetChildren())
        {
            // The value would be read as none, which is no limit.
            foreach (string name in (string[])[nameof(RemoteServerBackupAreaOptions.MinimumRetention), nameof(RemoteServerBackupAreaOptions.QuotaBytes)])
            {
                if (area[name] is "")
                    problems.Add($"{GetAreaPath(area.Key)}:{name}: The value is empty. Remove the setting if there is to be no limit.");
            }

            // A later file that changes a value of a key, such as its hash, leaves out the others for good reason. One with an empty list does not.
            var keys = area.GetSection(nameof(RemoteServerBackupAreaOptions.Keys));

            if (GetLastCount(keys) is 0 && keys.GetChildren().Any())
                AddMerged(area, keys);

            foreach (var key in keys.GetChildren())
            {
                var rights = key.GetSection(nameof(RemoteServerKeyOptions.Rights));

                if (GetLastCount(rights) < rights.GetChildren().Count())
                    AddMerged(area, rights);
            }
        }

        return problems;

        // The number of entries of a list in the last source that has the list, or null if that is not known.
        int? GetLastCount(IConfigurationSection list)
        {
            foreach (var provider in providers.Reverse())
            {
                int count = provider.GetChildKeys([], list.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();

                if (count > 0 || provider.TryGet(list.Path, out _))
                    return count;
            }

            return null;
        }

        void AddMerged(IConfigurationSection area, IConfigurationSection list)
        {
            problems.Add(
                $"{GetAreaPath(area.Key)}{list.Path[area.Path.Length..]}: Several sources of the configuration, such as files, have the list, and the last " +
                "one has fewer entries than there are. Entries are replaced by their position, so those that it leaves out would still " +
                "apply. Have the list in one source only.");
        }
    }

    /// <summary>
    /// Returns a message about a section without the values that it repeats in quotes, and without any other text of the section that is long enough for the
    /// secret of a key, the names of settings included: each can be a key that was put in the wrong place. So can the name of an area that no area can have.
    /// </summary>
    public static string HideValues(IConfigurationSection section, string message)
    {
        foreach (var (path, value) in section.AsEnumerable())
        {
            if (!string.IsNullOrEmpty(value))
                message = message.Replace($"'{value}'", Hidden, StringComparison.Ordinal);

            foreach (string text in path.Split(ConfigurationPath.KeyDelimiter).Append(value ?? string.Empty).Where(t => t.Length >= RemoteKeySecret.Length))
                message = message.Replace(text, Hidden, StringComparison.Ordinal);
        }

        foreach (string name in section.GetSection(nameof(RemoteServerBackupsOptions.Areas)).GetChildren().Select(a => a.Key))
            message = message.Replace($"{section.Path}:{nameof(RemoteServerBackupsOptions.Areas)}:{name}:", $"{GetAreaPath(name)}:", StringComparison.Ordinal);

        return message;
    }
}
