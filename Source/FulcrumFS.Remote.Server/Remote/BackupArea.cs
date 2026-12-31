using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace FulcrumFS.Remote;

/// <summary>
/// An area for backups, whose directory is one file-system target. An endpoint for backups takes the area of its request as a parameter.
/// </summary>
internal sealed class BackupArea
{
    private readonly Lazy<FileSystemBackupTarget> _target;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupArea"/> class with options that are valid.
    /// </summary>
    public BackupArea(string name, RemoteServerBackupAreaOptions options)
    {
        Name = RemoteName.Normalize(name);
        Directory = DirectoryPath.ParseAbsolute(options.Directory, PathOptions.NoUnfriendlyNames);
        MinimumRetention = options.MinimumRetention;
        QuotaBytes = options.QuotaBytes;

        _target = new(() => new FileSystemBackupTarget(Directory));
    }

    /// <summary>
    /// Gets the name of the area, in lower case.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the directory that holds the chains.
    /// </summary>
    public IAbsoluteDirectoryPath Directory { get; }

    /// <summary>
    /// Gets the least time that deleted files are kept in the area, or <see langword="null"/> for none.
    /// </summary>
    public TimeSpan? MinimumRetention { get; }

    /// <summary>
    /// Gets the most bytes that the chains can have together, or <see langword="null"/> for no limit.
    /// </summary>
    public long? QuotaBytes { get; }

    /// <summary>
    /// Gets the target that holds the chains. It is the same one for as long as the service runs.
    /// </summary>
    public FileSystemBackupTarget Target => _target.Value;

    /// <summary>
    /// Gets the scope that the keys of an area have (see <see cref="RemoteServerKeyEntry.Scope"/>).
    /// </summary>
    public static string GetScope(string areaName) => $"backups/{RemoteName.Normalize(areaName)}";

    /// <summary>
    /// Provides the parameter of an endpoint: the area that the gate let the request through to. It is that of the key, whatever the path says.
    /// </summary>
    /// <exception cref="InvalidOperationException">The endpoint is not behind the gate.</exception>
    public static ValueTask<BackupArea?> BindAsync(HttpContext context)
    {
        string scope = RemoteServerAccess.Get(context).Scope;
        return new(context.RequestServices.GetRequiredService<BackupAreas>().All.First(a => GetScope(a.Name) == scope));
    }
}
