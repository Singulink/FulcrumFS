namespace FulcrumFS.Remote;

/// <summary>
/// A directory of one test, which is deleted with everything in it.
/// </summary>
internal sealed class RemoteTestDirectory : IDisposable
{
    public IAbsoluteDirectoryPath Path { get; } = DirectoryPath.GetAppBase().CombineDirectory($"RemoteTests-{Guid.NewGuid():N}");

    public RemoteTestDirectory() => Path.Create();

    /// <summary>
    /// Creates a directory in this one and returns its path as a configuration has it.
    /// </summary>
    public string Create(string name)
    {
        var directory = Path.CombineDirectory(name);
        directory.Create();

        return directory.PathDisplay;
    }

    public void Dispose() => Path.Delete(recursive: true);
}
