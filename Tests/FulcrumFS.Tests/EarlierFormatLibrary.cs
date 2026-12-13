using System.Globalization;

namespace FulcrumFS;

// What a library of format version 1 or 2 does that the tests of the upgrade need, without running that library: whether it opens a repository by the
// versions of its info file, and how it holds the files that it keeps open while it uses the repository.
//
// The rule by which it opens a repository is that of RepoInfoFile in the code of FulcrumFS 2.x (RepoInfoFile.Read, and the Verify methods that FileRepo
// calls when it opens, in VerifyRepoStructure, and that FileRepoCleaner calls once it has the lock file of the cleanup directory). FulcrumFS 1.0.x had the
// same reader and the same rule, with 1 for the version it supports and without a read-only mode. The file is read line by line: a line that is empty or
// starts with '#' is skipped, and so is one with no '=' after its first character; the key and the value are trimmed, keys are compared exactly, and a
// later line of a key replaces an earlier one. 'version' is required, and 'read-compat-version' and 'clean-compat-version' are that version where they are
// missing; a value that is not a whole number makes the file malformed, and the library refuses it (InvalidDataException). A library that supports
// version N then opens the repository with full access if 'version' is at most N, read-only if 'read-compat-version' is at most N, and cleans it if
// 'clean-compat-version' is at most N; otherwise it refuses with a NotSupportedException.
//
// Until the code of format version 2 was removed from this repository, EarlierFormatRepoWriterEquivalenceTests checked the rule against it.
// EarlierFormatRepoWriterTests holds the rule to what it was then.
internal static class EarlierFormatLibrary
{
    // What a library that supports the specified format version, 1 or 2, does with a repository that has the specified info file.
    public static Access GetAccess(ReadOnlySpan<byte> infoFile, int libraryVersion)
    {
        if (libraryVersion is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(libraryVersion));

        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        using (var reader = new StreamReader(new MemoryStream(infoFile.ToArray())))
        {
            string? line;

            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length is 0 || line[0] is '#')
                    continue;

                int equals = line.IndexOf('=');

                if (equals <= 0)
                    continue;

                values[line[..equals].Trim()] = line[(equals + 1)..].Trim();
            }
        }

        if (!values.TryGetValue("version", out string? versionText) || !TryParseVersion(versionText, out int version))
            throw new InvalidDataException("A library of format version 1 or 2 finds no valid 'version' in the info file.");

        int readCompat = GetCompatVersion("read-compat-version");
        int cleanCompat = GetCompatVersion("clean-compat-version");

        return new Access(FullAccess: version <= libraryVersion, ReadOnly: libraryVersion >= 2 && readCompat <= libraryVersion,
            Clean: cleanCompat <= libraryVersion);

        int GetCompatVersion(string key)
        {
            if (!values.TryGetValue(key, out string? text))
                return version;

            return TryParseVersion(text, out int value)
                ? value
                : throw new InvalidDataException($"A library of format version 1 or 2 finds the '{key}' of the info file malformed.");
        }

        static bool TryParseVersion(string text, out int value) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    // Opens the lock file of the repository as an instance of the library holds it while it has the repository open (FileRepo.OpenLockFile): created if it
    // is missing, without sharing, and deleted when it is closed.
    public static FileStream HoldLockFile(IAbsoluteDirectoryPath baseDirectory)
    {
        return baseDirectory.CombineFile(FileRepoPaths.RepoLockFileName, PathOptions.None)
            .OpenStream(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    // Opens the indeterminate marker of a file as a transaction of the library holds it while the file's add is pending (RepoFileSystem.
    // CreateExclusiveMarkerAsync): without sharing.
    public static FileStream HoldPendingAdd(IAbsoluteFilePath marker) => marker.OpenStream(FileMode.Open, FileAccess.Write, FileShare.None);

    // Opens the indeterminate marker of a file as a transaction of the library holds it while the file's deletion is pending (RepoFileSystem.
    // OpenOrCreateSharedMarkerAsync): for appending, sharing everything, so that every transaction that deletes the file holds it at once.
    public static FileStream HoldPendingDelete(IAbsoluteFilePath marker)
    {
        return marker.OpenStream(FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Write | FileShare.Delete);
    }

    // Opens a staged journal as a staged transaction of the library holds it until it has committed or rolled back (RepoFileSystem.
    // CreateStagedJournalAsync): sharing reading, and deletion, which is what lets the transaction rename it.
    public static FileStream HoldStagedJournal(IAbsoluteFilePath journal)
    {
        return journal.OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
    }

    // What a library does with a repository: whether it opens it with full access, opens it read-only, and cleans it.
    public readonly record struct Access(bool FullAccess, bool ReadOnly, bool Clean);
}
