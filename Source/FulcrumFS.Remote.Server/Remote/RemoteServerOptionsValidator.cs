using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote;

/// <summary>
/// Checks the <see cref="RemoteServerOptions"/> and lists every problem, each with its place in the configuration.
/// </summary>
internal sealed class RemoteServerOptionsValidator : IValidateOptions<RemoteServerOptions>
{
    public ValidateOptionsResult Validate(string? name, RemoteServerOptions options)
    {
        var problems = new List<string>();
        var directories = new List<(string Path, IAbsoluteDirectoryPath Directory)>();

        if (options.Repositories is null && options.Backups is null)
            problems.Add("The service has no role: the configuration has no section 'Backups'.");

        if (options.Repositories is { } repositories)
        {
            const string Path = nameof(options.Repositories);

            problems.Add($"{Path}: Serving repositories is not available in this version. Remove the section.");
            CheckDirectory($"{Path}:{nameof(repositories.Directory)}", repositories.Directory, directories, problems);
        }

        if (options.Backups is { } backups)
            CheckBackups(backups, directories, problems);

        CheckOverlaps(directories, problems);

        return problems.Count > 0 ? ValidateOptionsResult.Fail(problems) : ValidateOptionsResult.Success;
    }

    private static void CheckBackups(
        RemoteServerBackupsOptions backups, List<(string Path, IAbsoluteDirectoryPath Directory)> directories, List<string> problems)
    {
        const string AreasPath = $"{nameof(RemoteServerOptions.Backups)}:{nameof(backups.Areas)}";

        // By the ID of the key, the place of the first key that has it.
        var keyPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (backups.Areas.Count is 0)
            problems.Add($"{AreasPath}: There are no areas. Without the section '{nameof(RemoteServerOptions.Backups)}' the service accepts no backups.");

        foreach (var (areaName, area) in backups.Areas)
        {
            string path = $"{AreasPath}:{areaName}";

            if (RemoteName.GetProblem(areaName) is { } nameProblem)
                problems.Add($"{path}: The name of an area {nameProblem}.");

            CheckDirectory($"{path}:{nameof(area.Directory)}", area.Directory, directories, problems);

            if (area.MinimumRetention is { } retention && retention <= TimeSpan.Zero)
                problems.Add($"{path}:{nameof(area.MinimumRetention)}: The time must be positive, and it is '{retention}'.");

            if (area.QuotaBytes is <= 0)
                problems.Add($"{path}:{nameof(area.QuotaBytes)}: The number must be positive, and it is {area.QuotaBytes}.");

            for (int i = 0; i < area.Keys.Count; i++)
                CheckKey($"{path}:{nameof(area.Keys)}:{i}", area.Keys[i], keyPaths, problems);
        }
    }

    private static void CheckKey(string path, RemoteServerKeyOptions key, Dictionary<string, string> keyPaths, List<string> problems)
    {
        if (RemoteName.GetProblem(key.Id) is { } idProblem)
            problems.Add($"{path}:{nameof(key.Id)}: The ID of a key {idProblem}.");
        else if (!keyPaths.TryAdd(key.Id!, path))
            problems.Add($"{path}:{nameof(key.Id)}: The key at '{keyPaths[key.Id!]}' has the ID '{key.Id}' too. Each key of the service needs an ID of its own.");

        // The value is not repeated: it can be the secret itself, put there by mistake.
        if (!RemoteKeySecret.TryParseHash(key.SecretHash, out _))
            problems.Add($"{path}:{nameof(key.SecretHash)}: The value must be 'sha256:' and 64 hexadecimal digits, as it was given when the key was made.");

        if (!RemoteServerRightNames.TryParse(key.Rights, out _, out string? rightsProblem))
            problems.Add($"{path}:{nameof(key.Rights)}: The rights are not valid: {rightsProblem}.");
    }

    private static void CheckDirectory(
        string path, string? text, List<(string Path, IAbsoluteDirectoryPath Directory)> directories, List<string> problems)
    {
        if (string.IsNullOrEmpty(text))
        {
            problems.Add($"{path}: The directory is not set.");
            return;
        }

        IAbsoluteDirectoryPath directory;

        try
        {
            directory = DirectoryPath.ParseAbsolute(text, PathOptions.NoUnfriendlyNames);
        }
        catch (ArgumentException ex)
        {
            problems.Add($"{path}: '{text}' is not a valid absolute path: {ex.Message}");
            return;
        }

        directories.Add((path, directory));

        // First, since looking for a directory of a machine that does not answer takes long.
        if (directory.IsUnc)
            problems.Add($"{path}: '{text}' is a network path. The directory must be on a local file system.");
        else if (!directory.Exists)
            problems.Add($"{path}: The directory '{text}' does not exist, or cannot be reached. The service does not create it.");
        else if (OperatingSystem.IsWindows() && directory.DriveType is DriveType.Network)
            problems.Add($"{path}: '{text}' is on a network drive. The directory must be on a local file system.");
    }

    private static void CheckOverlaps(List<(string Path, IAbsoluteDirectoryPath Directory)> directories, List<string> problems)
    {
        for (int i = 1; i < directories.Count; i++)
        {
            for (int j = 0; j < i; j++)
            {
                var (path, directory) = directories[i];
                var (otherPath, otherDirectory) = directories[j];

                if (IsSameOrInside(directory, otherDirectory) || IsSameOrInside(otherDirectory, directory))
                {
                    problems.Add(
                        $"{path}: '{directory.PathDisplay}' is the directory at '{otherPath}', '{otherDirectory.PathDisplay}', or one of the two is inside the " +
                        "other. Each needs a directory of its own.");
                }
            }
        }
    }

    private static bool IsSameOrInside(IAbsoluteDirectoryPath directory, IAbsoluteDirectoryPath other)
    {
        // As the file systems that the system uses by default compare names.
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        for (var current = directory; current is not null; current = current.ParentDirectory)
        {
            if (current.PathExport.Equals(other.PathExport, comparison))
                return true;
        }

        return false;
    }
}
