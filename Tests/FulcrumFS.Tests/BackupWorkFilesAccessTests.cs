using FulcrumFS.Backup;

namespace FulcrumFS;

// The directory of the system for temporary files is one of the process, so nothing runs beside this.
[PrefixTestClass]
[DoNotParallelize]
public sealed class BackupWorkFilesAccessTests
{
    // The runtime has an exception for it that is no IOException, which is what the calls of the library say that they throw.
    [TestMethod]
    public void TemporaryDirectoryThatMayNotBeWritten_IsAnIOException_WithItsPath()
    {
        string variable = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";
        string? before = Environment.GetEnvironmentVariable(variable);
        var directory = DirectoryPath.GetAppBase().CombineDirectory($"WorkFiles_{Guid.NewGuid():N}", PathOptions.None);
        directory.Create();

        try
        {
            using (JournalTestSupport.DenyAccess(directory))
            {
                Environment.SetEnvironmentVariable(variable, Path.GetFullPath(directory.PathDisplay));

                var failure = Should.Throw<IOException>(() => new BackupWorkFiles(parentDirectory: null, "fulcrumfs-test-"));
                failure.ShouldBeOfType<UnauthorizedIOAccessException>();
                failure.Message.ShouldContain(directory.Name);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, before);
            directory.Delete(recursive: true);
        }
    }
}
