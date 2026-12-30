namespace FulcrumFS.Benchmarks;

/// <summary>
/// Deletes the directories of repositories, which hold a few hundred thousand entries.
/// </summary>
internal static class RepoDirectories
{
    private const int MaxAttempts = 5;

    /// <summary>
    /// Deletes a directory that the program made, with every repository directly in it, if it exists.
    /// </summary>
    public static void Delete(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        // The first level of the shards, which both versions have in the same place, so that the many directories are deleted in parallel.
        foreach (string child in Directory.GetDirectories(directory))
        {
            string filesDirectory = Path.Combine(child, "files");

            if (Directory.Exists(filesDirectory))
                Parallel.ForEach(Directory.GetDirectories(filesDirectory), DeleteWithRetries);
        }

        DeleteWithRetries(directory);
    }

    // A virus scanner or an indexer can hold an entry open for a moment, which fails the deletion of the directory it is in.
    private static void DeleteWithRetries(string directory)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MaxAttempts)
            {
                Thread.Sleep(200 * attempt);
            }
        }
    }
}
