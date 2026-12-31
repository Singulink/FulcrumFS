using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote;

/// <summary>
/// Checks the <see cref="RemoteServerOptions"/> and lists every problem, each with its place in the configuration.
/// </summary>
internal sealed partial class RemoteServerOptionsValidator(ILogger<RemoteServerOptionsValidator>? logger = null) : IValidateOptions<RemoteServerOptions>
{
    // The file that marks a chain, as the layout of a chain has it. On a file-system target a chain has the info file of a repository too.
    private const string ChainInfoFileName = "chain.info";

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    // The options are checked twice when the application starts, and what is logged of them is to be there once.
    private readonly HashSet<(string Path, string Parent)> _notResolved = [];

    /// <summary>
    /// Gets the function that returns the type of the drive of a directory, which tests replace.
    /// </summary>
    internal Func<IAbsoluteDirectoryPath, DriveType> GetDriveType { get; init; } = directory => directory.DriveType;

    public ValidateOptionsResult Validate(string? name, RemoteServerOptions options)
    {
        var problems = new List<string>();
        var directories = new List<ConfiguredDirectory>();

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

    private void CheckBackups(RemoteServerBackupsOptions backups, List<ConfiguredDirectory> directories, List<string> problems)
    {
        const string AreasPath = $"{nameof(RemoteServerOptions.Backups)}:{nameof(backups.Areas)}";

        // By the ID of the key, the place of the first key that has it.
        var keyPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (backups.Areas.Count is 0)
            problems.Add($"{AreasPath}: There are no areas. Without the section '{nameof(RemoteServerOptions.Backups)}' the service accepts no backups.");

        foreach (var (areaName, area) in backups.Areas)
        {
            string path = RemoteServerConfiguration.GetAreaPath(areaName);

            if (RemoteName.GetProblem(areaName) is { } nameProblem)
                problems.Add($"{path}: The name of an area {nameProblem}.");

            CheckDirectory($"{path}:{nameof(area.Directory)}", area.Directory, directories, problems);

            // The service does not enforce the limits yet, and one that is ignored is worse than one that is refused.
            if (area.MinimumRetention is not null)
                problems.Add($"{path}:{nameof(area.MinimumRetention)}: A minimum retention is not available in this version. Remove the setting.");

            if (area.QuotaBytes is not null)
                problems.Add($"{path}:{nameof(area.QuotaBytes)}: A quota is not available in this version. Remove the setting.");

            if (area.MinimumRetention is { } retention && retention <= TimeSpan.Zero)
                problems.Add($"{path}:{nameof(area.MinimumRetention)}: The time must be positive, and it is '{retention}'.");

            if (area.QuotaBytes is <= 0)
                problems.Add($"{path}:{nameof(area.QuotaBytes)}: The number must be positive, and it is {area.QuotaBytes}.");

            for (int i = 0; i < area.Keys.Count; i++)
                CheckKey($"{path}:{nameof(area.Keys)}:{i}", area.Keys[i], keyPaths, problems);
        }
    }

    // No value of a key is repeated: each can be the key itself, with its secret, that was put in the wrong place.
    private static void CheckKey(string path, RemoteServerKeyOptions key, Dictionary<string, string> keyPaths, List<string> problems)
    {
        if (RemoteName.GetProblem(key.Id) is { } idProblem)
            problems.Add($"{path}:{nameof(key.Id)}: The ID of a key {idProblem}.");
        else if (!keyPaths.TryAdd(key.Id!, path))
            problems.Add($"{path}:{nameof(key.Id)}: The key at '{keyPaths[key.Id!]}' has the same ID. Each key of the service needs an ID of its own.");
        else if (RemoteKeySecret.HasValidForm(key.Id))
            problems.Add($"{path}:{nameof(key.Id)}: The ID of a key has the form of a secret, and it is not kept as one. Give the key another ID.");

        if (!RemoteKeySecret.TryParseHash(key.SecretHash, out _))
            problems.Add($"{path}:{nameof(key.SecretHash)}: The value must be 'sha256:' and 64 hexadecimal digits, as it was given when the key was made.");

        if (!RemoteServerRightNames.TryParse(key.Rights, out _, out string? rightsProblem))
            problems.Add($"{path}:{nameof(key.Rights)}: The rights are not valid: {rightsProblem}.");
    }

    private void CheckDirectory(string path, string? text, List<ConfiguredDirectory> directories, List<string> problems)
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
            problems.Add($"{path}: The value is not a valid absolute path: {ex.Message}");
            return;
        }

        directories.Add(new(path, directory, directory));

        // Not on a network path, since looking for a directory of a machine that does not answer takes long.
        if (!directory.IsUnc && !directory.Exists)
        {
            problems.Add($"{path}: The directory '{text}' does not exist, or cannot be reached. The service does not create it.");
            return;
        }

        if (AddNetworkProblem(directory))
            return;

        IAbsoluteDirectoryPath resolvedDirectory;

        try
        {
            resolvedDirectory = DirectoryPath.ParseAbsolute(ResolveLinks(directory.PathExport, OnNotResolved), PathOptions.None);
        }
        catch (ArgumentException ex)
        {
            problems.Add($"{path}: The links in the path '{text}' lead to a path that is not valid: {ex.Message}");
            return;
        }

        directories[^1] = new(path, directory, resolvedDirectory);

        if (AddNetworkProblem(resolvedDirectory))
            return;

        for (var current = resolvedDirectory; current is not null; current = current.ParentDirectory)
        {
            var marker = ((string[])[FileRepoPaths.InfoFileName, ChainInfoFileName]).Select(n => current.CombineFile(n)).FirstOrDefault(f => f.Exists);

            if (marker is not null)
            {
                problems.Add(
                    $"{path}: '{text}' is the directory of a repository or of a backup chain, or is inside one, since there is a file " +
                    $"'{marker.PathDisplay}'. Give a directory of its own.");

                return;
            }
        }

        void OnNotResolved(string parent)
        {
            if (_notResolved.Add((path, parent)))
                LogNotResolved(path, text, DirectoryPath.ParseAbsolute(parent, PathOptions.None).PathDisplay);
        }

        bool AddNetworkProblem(IAbsoluteDirectoryPath checkedDirectory)
        {
            if (checkedDirectory.IsUnc)
                problems.Add($"{path}: '{text}' is a network path. The directory must be on a local file system.");
            else if (OperatingSystem.IsWindows() && GetDriveType(checkedDirectory) is DriveType.Network)
                problems.Add($"{path}: '{text}' is on a network drive. The directory must be on a local file system.");
            else
                return false;

            return true;
        }
    }

    // Returns the path of a directory that exists, with every link in it replaced by what it leads to and every short name by the long one, those of the
    // parent directories too. An account can have access to a directory and none to its parents, whose names then stay as they are.
    private static string ResolveLinks(string path, Action<string> onNotResolved)
    {
        if (Path.GetDirectoryName(path) is not { } parentPath)
            return path;

        path = Path.Join(ResolveLinks(parentPath, onNotResolved), Path.GetFileName(path));

        try
        {
            // Windows also mounts a volume in a directory with a link, whose target is not a path: the directory is then what there is.
            if (Directory.ResolveLinkTarget(path, returnFinalTarget: false) is { Exists: true } target)
                return ResolveLinks(target.FullName, onNotResolved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onNotResolved(path);
            return path;
        }

        // Every short name that Windows makes has the character.
        if (OperatingSystem.IsWindows() && Path.GetFileName(path).Contains('~'))
        {
            char[] longPath = new char[short.MaxValue];
            int length = GetLongPathName(path, longPath, longPath.Length);

            if (length is 0)
                onNotResolved(path);
            else
                return new string(longPath, 0, length);
        }

        return path;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetLongPathName(string path, [Out] char[] longPath, int longPathLength);

    private static void CheckOverlaps(List<ConfiguredDirectory> directories, List<string> problems)
    {
        for (int i = 1; i < directories.Count; i++)
        {
            for (int j = 0; j < i; j++)
            {
                var (path, directory, resolvedDirectory) = directories[i];
                var (otherPath, otherDirectory, otherResolvedDirectory) = directories[j];

                if (IsEitherInside(directory, otherDirectory) || IsEitherInside(resolvedDirectory, otherResolvedDirectory))
                {
                    problems.Add(
                        $"{path}: '{directory.PathDisplay}' is the directory at '{otherPath}', '{otherDirectory.PathDisplay}', or one of the two is inside the " +
                        "other, also if only by a link. Each needs a directory of its own.");
                }
            }
        }
    }

    private static bool IsEitherInside(IAbsoluteDirectoryPath directory, IAbsoluteDirectoryPath other) =>
        IsSameOrInside(directory, other) || IsSameOrInside(other, directory);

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

    [LoggerMessage(
        LogLevel.Warning,
        "{Path}: The service cannot read the directory '{Parent}' in the path '{Directory}', so it does not know if that is a link or a short name. If it is " +
        "one, the service does not see that the directory is also that of another area, is in a repository or a backup chain, or is on another machine.")]
    private partial void LogNotResolved(string path, string directory, string parent);

    // A directory with its place in the configuration, as it is written there and with its links resolved.
    private readonly record struct ConfiguredDirectory(string Path, IAbsoluteDirectoryPath Directory, IAbsoluteDirectoryPath ResolvedDirectory);
}
