using System.Globalization;
using System.Text;

namespace FulcrumFS;

// Writes a repository of format version 1 or 2 to disk by itself, as the library of that version leaves it: the info file, the groups of the files
// directory and their entries, and the entries of the cleanup directory, each with the content that the library gives it. It runs no code of those
// libraries; the names of the cleanup directory and the format of its journals are those that format version 3 reads them by (CleanupDirectoryFormat,
// CleanupJournalFormat, RepoGroupMarkerName).
//
// Each method says what of the library it stands for, with where in the code of FulcrumFS 2.x that comes from. A repository of format version 1 is
// written as the library of format version 2 writes one, which is also how FulcrumFS 1.0.x wrote it: the same names, the same info file and the same log
// entries in its markers. Until the code of format version 2 was removed from this repository, EarlierFormatRepoWriterEquivalenceTests compared what
// this writes with what that code wrote. EarlierFormatRepoWriterTests holds what this writes to what it was then.
//
// File IDs, journal IDs and the creation time are the caller's to give, or new ones are made.
internal sealed class EarlierFormatRepoWriter
{
    // The log entries that the library writes into its markers, with where it writes each (see GetMarkerLogEntry).
    public static readonly MarkerLogEntry PendingAddEntry = new("TRANSACTION PENDING ADD", "A transaction has tentatively added this file.");
    public static readonly MarkerLogEntry PendingDeleteEntry =
        new("TRANSACTION PENDING DELETE", "A transaction tentatively has marked this file for deletion.");
    public static readonly MarkerLogEntry DeleteEntry = new("DELETE", "File has been marked for deletion.");
    public static readonly MarkerLogEntry VariantHintEntry = new("DELETE", "File variant has been marked for deletion.");
    public static readonly MarkerLogEntry VariantRetiredEntry = new("DELETE", "File variant has been retired.");
    public static readonly MarkerLogEntry RebaseEntry = new("REBASE", "Pinning chosen survivor variant.");

    // The deletions that a committed transaction of format version 2 records in one committed journal, at least (FileRepo.JournalCommitMinimumDeletions).
    private const int JournalCommitMinimumDeletions = 2;

    public EarlierFormatRepoWriter(IAbsoluteDirectoryPath baseDirectory, int formatVersion)
    {
        if (formatVersion is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(formatVersion));

        BaseDirectory = baseDirectory;
        FormatVersion = formatVersion;
        FilesDirectory = baseDirectory.CombineDirectory(FileRepoPaths.FilesDirectoryName, PathOptions.None);
        CleanupDirectory = baseDirectory.CombineDirectory(CleanupDirectoryFormat.DirectoryName, PathOptions.None);
        TempDirectory = baseDirectory.CombineDirectory(FileRepoPaths.TempDirectoryName, PathOptions.None);
        InfoFile = baseDirectory.CombineFile(FileRepoPaths.InfoFileName, PathOptions.None);
    }

    public IAbsoluteDirectoryPath BaseDirectory { get; }

    public int FormatVersion { get; }

    public IAbsoluteDirectoryPath FilesDirectory { get; }

    public IAbsoluteDirectoryPath CleanupDirectory { get; }

    public IAbsoluteDirectoryPath TempDirectory { get; }

    public IAbsoluteFilePath InfoFile { get; }

    // Whether the markers get the log entry that the library writes into them. It does unless the application turned that off (MarkerFileLogging
    // None), and then they are empty.
    public bool LogToMarkers { get; init; } = true;

    // The text of the info file that the library writes when it creates a repository (RepoInfoFile.Write): the version, the compatibility versions of
    // format version 2, which version 1 does not have, and the creation time in UTC in the round-trip format. FulcrumFS 1.0.x wrote version 1 the same
    // way. It is UTF-8 without a byte order mark, with line feeds.
    public static string GetInfoFileText(int formatVersion, DateTime created)
    {
        if (created.Kind is not DateTimeKind.Utc)
            throw new ArgumentException("The creation time must be in UTC.", nameof(created));

        string compatibility = formatVersion switch
        {
            1 => string.Empty,
            2 => "read-compat-version=1\nclean-compat-version=2\n",
            _ => throw new ArgumentOutOfRangeException(nameof(formatVersion)),
        };

        return string.Create(CultureInfo.InvariantCulture, $"version={formatVersion}\n{compatibility}created={created:O}\n");
    }

    // A log entry as the library writes it into a marker (RepoFileSystem.WriteMarkerEntryAsync): the header, the local time in the format of the current
    // culture, and the message, with carriage return and line feed pairs, in UTF-8 without a byte order mark.
    public static string GetMarkerLogEntry(MarkerLogEntry entry)
    {
        return $"=============== {entry.Header} ===============\r\n\r\nTimestamp: {DateTimeOffset.Now}\r\n\r\n{entry.Message}\r\n\r\n\r\n";
    }

    // The repository

    // What the creation of a repository leaves once the instance that created it has let it go (FileRepo.CreateOrRepairStructure and InitializeCore): the
    // info file, the files directory and the cleanup directory, and the temp directory, which the instance creates when it takes the lock. The lock file
    // is deleted when the instance closes it.
    public void CreateRepository(DateTime? created = null)
    {
        BaseDirectory.Create();
        File.WriteAllBytes(InfoFile.PathExport, Encoding.UTF8.GetBytes(GetInfoFileText(FormatVersion, created ?? DateTime.UtcNow)));

        FilesDirectory.Create();
        CleanupDirectory.Create();
        TempDirectory.Create();
    }

    // The files directory

    public IAbsoluteDirectoryPath GetGroupDirectory(FileId fileId) => FilesDirectory.Combine(fileId.RelativeDirectory);

    // The main file of a group, "$main{ext}", which the add of a file creates with the group.
    public IAbsoluteFilePath WriteMainFile(FileId fileId, string extension, ReadOnlySpan<byte> content)
    {
        return WriteGroupEntry(fileId, FileRepoPaths.MainFileName + extension, content);
    }

    // The data file of a variant, "{variantId}{ext}".
    public IAbsoluteFilePath WriteVariant(FileId fileId, string variantId, string extension, ReadOnlySpan<byte> content)
    {
        return WriteGroupEntry(fileId, variantId + extension, content);
    }

    // The alias of a variant whose pipeline made no changes, "{variantId}.{source}.{sourceExt}.alias": empty, naming the data file it resolves to, the main
    // file when the source variant is null (FileRepo.BuildAliasFileName).
    public IAbsoluteFilePath WriteAlias(FileId fileId, string variantId, string? sourceVariantId, string sourceExtension)
    {
        string extension = sourceExtension.Length is 0 ? string.Empty : sourceExtension[1..];
        return WriteGroupEntry(fileId, $"{variantId}.{sourceVariantId ?? FileRepoPaths.MainFileName}.{extension}{FileRepoPaths.AliasMarkerExtension}", []);
    }

    // The delete marker of a retired variant in its group, "{variantId}.del", which a retirement writes after the variant's hint and before it removes
    // anything (FileRepo.ExecuteDeletePlanAsync). In a deferred delete mode the variant's data file or alias stays with it until a cleaner removes them.
    public IAbsoluteFilePath WriteRetiredVariantMarker(FileId fileId, string variantId)
    {
        return WriteGroupEntry(fileId, variantId + FileRepoPaths.DeleteMarkerExtension, GetMarkerContent(VariantRetiredEntry));
    }

    // The rebase marker of a retirement that promotes an alias of the retired source to a data file of its own, "{source}.{chosen}.rebase", written before
    // the promotion and deleted once it is complete (RepoFileSystem.RebaseSubtreeAsync). A stop in between leaves it.
    public IAbsoluteFilePath WriteRebaseMarker(FileId fileId, string sourceVariantId, string chosenVariantId)
    {
        string name = $"{sourceVariantId}.{chosenVariantId}{RepoGroupMarkerName.RebaseMarkerExtension}";
        return WriteGroupEntry(fileId, name, GetMarkerContent(RebaseEntry));
    }

    // The cleanup directory. Each returns the name of the entry.

    // The indeterminate marker of a file whose add is pending: created when the add moves the file into its group (FileRepo.BatchMoveTransactionalAsync)
    // and held without sharing until the transaction finishes it. A transaction that did not finish leaves it.
    public string WritePendingAddMarker(FileId fileId)
    {
        return WriteEntry(fileId + CleanupDirectoryFormat.IndeterminateMarkerExtension, GetMarkerContent(PendingAddEntry));
    }

    // The indeterminate marker of a file whose deletion is pending, with an entry for each of the transactions that have it pending, each of which holds it
    // shared until it finishes the deletion (FileRepo.OpenDeleteMarkerAsync). A staged transaction of format version 1 records its deletions with it as
    // well. A transaction that did not finish leaves it.
    public string WritePendingDeleteMarker(FileId fileId, int transactions = 1)
    {
        var entries = new MarkerLogEntry[transactions];
        Array.Fill(entries, PendingDeleteEntry);

        return WriteEntry(fileId + CleanupDirectoryFormat.IndeterminateMarkerExtension, GetMarkerContent(entries));
    }

    // The delete marker of a file whose deletion is committed in a deferred delete mode (FileRepo.DeleteLockedAsync), whose group stays until a cleaner
    // removes it.
    public string WriteDeleteMarker(FileId fileId)
    {
        return WriteEntry(fileId + CleanupDirectoryFormat.DeleteMarkerExtension, GetMarkerContent(DeleteEntry));
    }

    // The hint of a variant retirement, "{fileId} {variantId}.del", which the retirement writes first (FileRepo.ExecuteDeletePlanAsync) and which leads a
    // cleaner to the group.
    public string WriteVariantHint(FileId fileId, string variantId)
    {
        string name = CleanupDirectoryFormat.GetFileIdAndVariantName(fileId, variantId) + CleanupDirectoryFormat.DeleteMarkerExtension;
        return WriteEntry(name, GetMarkerContent(VariantHintEntry));
    }

    // The staged journal of a staged transaction of format version 2 (RepoFileSystem.CreateStagedJournalAsync), which lists the files it deletes. Its
    // transaction holds it until it commits or rolls back; one that did not finish leaves it. Journal IDs are sequential GUIDs.
    public string WriteStagedJournal(IReadOnlyCollection<FileId> fileIds, Guid? journalId = null)
    {
        return WriteJournal(journalId, CleanupDirectoryFormat.StagedJournalExtension, CleanupJournalFormat.Format(fileIds));
    }

    // The committed journal of a staged transaction of format version 2 that committed, or of an ordinary one that committed its deletions in one
    // (RepoFileSystem.CreateCommittedJournalAsync), in a deferred delete mode.
    public string WriteCommittedJournal(IReadOnlyCollection<FileId> fileIds, Guid? journalId = null)
    {
        return WriteJournal(journalId, CleanupDirectoryFormat.CommittedJournalExtension, CleanupJournalFormat.Format(fileIds));
    }

    // A staged journal that a crash cut short while it was written: the first bytes of one, which the library takes for never staged.
    public string WriteTornStagedJournal(IReadOnlyCollection<FileId> fileIds, int missingBytes = 5)
    {
        byte[] content = CleanupJournalFormat.Format(fileIds);
        return WriteJournal(null, CleanupDirectoryFormat.StagedJournalExtension, content.AsSpan(..^missingBytes));
    }

    // A committed journal whose checksum does not match its lines, as damage on disk leaves one: each of its lines is well formed.
    public string WriteDamagedCommittedJournal(IReadOnlyCollection<FileId> fileIds)
    {
        byte[] content = CleanupJournalFormat.Format(fileIds);

        // The last hex digit of the checksum, before the final line feed.
        content[^2] = content[^2] == (byte)'0' ? (byte)'1' : (byte)'0';

        return WriteJournal(null, CleanupDirectoryFormat.CommittedJournalExtension, content);
    }

    // The lock file of a cleaner, which it holds while it runs and which is deleted when it is closed (FileRepoCleaner.CleanAsync). Only a cleaner on Unix
    // that a crash stopped leaves it, empty.
    public string WriteCleanupLock() => WriteEntry(CleanupDirectoryFormat.LockFileName, []);

    // Any entry, with any content.
    public string WriteEntry(string name, ReadOnlySpan<byte> content)
    {
        File.WriteAllBytes(CleanupDirectory.CombineFile(name, PathOptions.None).PathExport, content);
        return name;
    }

    public IAbsoluteFilePath GetEntry(string name) => CleanupDirectory.CombineFile(name, PathOptions.None);

    // What an operation of the library leaves

    // What a committed transaction leaves for its deletions in a deferred delete mode, with the groups of the files still there: one committed journal
    // for two or more deletions on format version 2 (FileRepo.TxnCommitDeletesToJournalAsync), and a delete marker for each file otherwise.
    public List<string> CommitDeletions(IReadOnlyCollection<FileId> fileIds, Guid? journalId = null)
    {
        if (FormatVersion >= 2 && fileIds.Count >= JournalCommitMinimumDeletions)
            return [WriteCommittedJournal(fileIds, journalId)];

        return [.. fileIds.Select(WriteDeleteMarker)];
    }

    private IAbsoluteFilePath WriteGroupEntry(FileId fileId, string name, ReadOnlySpan<byte> content)
    {
        var directory = GetGroupDirectory(fileId);
        directory.Create();

        var file = directory.CombineFile(name, PathOptions.None);
        File.WriteAllBytes(file.PathExport, content);

        return file;
    }

    private string WriteJournal(Guid? journalId, string extension, ReadOnlySpan<byte> content)
    {
        return WriteEntry((journalId ?? Guid.CreateVersion7()).ToString("D") + extension, content);
    }

    private byte[] GetMarkerContent(params ReadOnlySpan<MarkerLogEntry> entries)
    {
        if (!LogToMarkers)
            return [];

        var text = new StringBuilder();

        foreach (var entry in entries)
            text.Append(GetMarkerLogEntry(entry));

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    // A log entry of a marker: what the library writes as its header and its message.
    internal readonly record struct MarkerLogEntry(string Header, string Message);
}
