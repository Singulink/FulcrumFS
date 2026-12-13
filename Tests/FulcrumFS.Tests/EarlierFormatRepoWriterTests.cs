using System.Text;
using System.Text.RegularExpressions;

namespace FulcrumFS;

// EarlierFormatRepoWriter writes the repositories of format version 1 and 2 that the tests of the upgrade and of the read-only instance read, and
// EarlierFormatLibrary says what a library of those versions does with an info file. While the code of FulcrumFS 2.x was part of this repository, tests
// compared both with it: the tree that the writer wrote with the tree that the library left for the same content, and the rule with what the library
// opened and cleaned. They passed for the last time at commit aee98db, the last that held that code.
//
// These tests hold both to what they were then. The writer shares its names with the reader of the upgrade (CleanupDirectoryFormat, FileRepoPaths,
// RepoGroupMarkerName, CleanupJournalFormat), so a name that changed would change in both and no test of the upgrade would notice: here the names and
// the trees are literals.
[PrefixTestClass]
public sealed partial class EarlierFormatRepoWriterTests
{
    // The trees of the test below, as ReadTree gives them, without the end of the last line.
    private const string Version1Tree =
        """
        cleanup/
        cleanup/01939a3e-7c00-7000-8000-000000000001 old.del
            =============== DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            File variant has been marked for deletion.\r\n
            \r\n
            \r\n
        cleanup/01939a3e-7c00-7000-8000-000000000002.ind
            =============== TRANSACTION PENDING ADD ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            A transaction has tentatively added this file.\r\n
            \r\n
            \r\n
        cleanup/01939a3e-7c00-7000-8000-000000000003.ind
            =============== TRANSACTION PENDING DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            A transaction tentatively has marked this file for deletion.\r\n
            \r\n
            \r\n
            =============== TRANSACTION PENDING DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            A transaction tentatively has marked this file for deletion.\r\n
            \r\n
            \r\n
        cleanup/01939a3e-7c00-7000-8000-000000000005.del
            =============== DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            File has been marked for deletion.\r\n
            \r\n
            \r\n
        cleanup/01939a3e-7c00-7000-8000-000000000006.del
            =============== DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            File has been marked for deletion.\r\n
            \r\n
            \r\n
        cleanup/11111111-2222-4333-8444-555555555555.del
            =============== DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            File has been marked for deletion.\r\n
            \r\n
            \r\n
        cleanup/cleanup.lock
        files/
        files/22/
        files/22/22/
        files/22/22/11111111-2222-4333-8444-555555555555/
        files/22/22/11111111-2222-4333-8444-555555555555/$main
            d
        files/7c/
        files/7c/00/
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/$main.jpg
            \x01\x02\x03
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/old.del
            =============== DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            File variant has been retired.\r\n
            \r\n
            \r\n
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/old.keep.rebase
            =============== REBASE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            Pinning chosen survivor variant.\r\n
            \r\n
            \r\n
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/old.png
            \x06
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/same.$main.jpg.alias
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/small.thumb.png.alias
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/thumb.png
            \x04\x05
        files/7c/00/01939a3e-7c00-7000-8000-000000000002/
        files/7c/00/01939a3e-7c00-7000-8000-000000000002/$main.bin
            b
        files/7c/00/01939a3e-7c00-7000-8000-000000000003/
        files/7c/00/01939a3e-7c00-7000-8000-000000000003/$main.bin
            c
        files/7c/00/01939a3e-7c00-7000-8000-000000000005/
        files/7c/00/01939a3e-7c00-7000-8000-000000000005/$main.bin
            e
        files/7c/00/01939a3e-7c00-7000-8000-000000000006/
        files/7c/00/01939a3e-7c00-7000-8000-000000000006/$main.bin
            f
        fulcrumfs.info
            version=1\n
            created=2026-01-02T03:04:05.1234567Z\n
        temp/
        """;

    private const string Version2Tree =
        """
        cleanup/
        cleanup/01939a3e-7c00-7000-8000-000000000001 old.del
            =============== DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            File variant has been marked for deletion.\r\n
            \r\n
            \r\n
        cleanup/01939a3e-7c00-7000-8000-000000000002.ind
            =============== TRANSACTION PENDING ADD ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            A transaction has tentatively added this file.\r\n
            \r\n
            \r\n
        cleanup/01939a3e-7c00-7000-8000-000000000003.ind
            =============== TRANSACTION PENDING DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            A transaction tentatively has marked this file for deletion.\r\n
            \r\n
            \r\n
            =============== TRANSACTION PENDING DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            A transaction tentatively has marked this file for deletion.\r\n
            \r\n
            \r\n
        cleanup/01939a3e-7c00-7000-8000-0000000000a1.journal
            FULCRUMFS DELETE JOURNAL 1\n
            01939a3e-7c00-7000-8000-000000000005\n
            01939a3e-7c00-7000-8000-000000000006\n
            END 2 b82759b8\n
        cleanup/01939a3e-7c00-7000-8000-0000000000a2.staged
            FULCRUMFS DELETE JOURNAL 1\n
            01939a3e-7c00-7000-8000-000000000007\n
            END 1 4bebdea7\n
        cleanup/11111111-2222-4333-8444-555555555555.del
            =============== DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            File has been marked for deletion.\r\n
            \r\n
            \r\n
        cleanup/cleanup.lock
        files/
        files/22/
        files/22/22/
        files/22/22/11111111-2222-4333-8444-555555555555/
        files/22/22/11111111-2222-4333-8444-555555555555/$main
            d
        files/7c/
        files/7c/00/
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/$main.jpg
            \x01\x02\x03
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/old.del
            =============== DELETE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            File variant has been retired.\r\n
            \r\n
            \r\n
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/old.keep.rebase
            =============== REBASE ===============\r\n
            \r\n
            Timestamp: *\r\n
            \r\n
            Pinning chosen survivor variant.\r\n
            \r\n
            \r\n
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/old.png
            \x06
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/same.$main.jpg.alias
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/small.thumb.png.alias
        files/7c/00/01939a3e-7c00-7000-8000-000000000001/thumb.png
            \x04\x05
        files/7c/00/01939a3e-7c00-7000-8000-000000000002/
        files/7c/00/01939a3e-7c00-7000-8000-000000000002/$main.bin
            b
        files/7c/00/01939a3e-7c00-7000-8000-000000000003/
        files/7c/00/01939a3e-7c00-7000-8000-000000000003/$main.bin
            c
        files/7c/00/01939a3e-7c00-7000-8000-000000000005/
        files/7c/00/01939a3e-7c00-7000-8000-000000000005/$main.bin
            e
        files/7c/00/01939a3e-7c00-7000-8000-000000000006/
        files/7c/00/01939a3e-7c00-7000-8000-000000000006/$main.bin
            f
        files/7c/00/01939a3e-7c00-7000-8000-000000000007/
        files/7c/00/01939a3e-7c00-7000-8000-000000000007/$main.bin
            g
        fulcrumfs.info
            version=2\n
            read-compat-version=1\n
            clean-compat-version=2\n
            created=2026-01-02T03:04:05.1234567Z\n
        temp/
        """;

    private static readonly Guid _committedJournalId = Guid.Parse("01939a3e-7c00-7000-8000-0000000000a1");
    private static readonly Guid _stagedJournalId = Guid.Parse("01939a3e-7c00-7000-8000-0000000000a2");

    [TestMethod]
    public void Names_AreThoseOfFulcrumFS2()
    {
        (FileRepoPaths.InfoFileName, FileRepoPaths.RepoLockFileName, FileRepoPaths.FilesDirectoryName, FileRepoPaths.TempDirectoryName)
            .ShouldBe(("fulcrumfs.info", "fulcrumfs.lock", "files", "temp"));

        (FileRepoPaths.MainFileName, FileRepoPaths.DeleteMarkerExtension, FileRepoPaths.AliasMarkerExtension, FileRepoPaths.RebaseMarkerExtension)
            .ShouldBe(("$main", ".del", ".alias", ".rebase"));

        RepoGroupMarkerName.RebaseMarkerExtension.ShouldBe(".rebase");

        (CleanupDirectoryFormat.DirectoryName, CleanupDirectoryFormat.LockFileName).ShouldBe(("cleanup", "cleanup.lock"));
        (CleanupDirectoryFormat.IndeterminateMarkerExtension, CleanupDirectoryFormat.DeleteMarkerExtension).ShouldBe((".ind", ".del"));
        (CleanupDirectoryFormat.StagedJournalExtension, CleanupDirectoryFormat.CommittedJournalExtension).ShouldBe((".staged", ".journal"));
    }

    // Every kind of entry that the writer writes, with fixed IDs and a fixed creation time. The time in the log entry of a marker is the time of the
    // write in the format of the current culture, which has characters outside ASCII in some, and is left out.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void Write_EveryKindOfEntry_GivesTheTreeThatFulcrumFS2Left(int formatVersion)
    {
        var writer = new EarlierFormatRepoWriter(new RepoOwnerTestHarness(createDirectory: false).BaseDirectory, formatVersion);
        writer.CreateRepository(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567));

        var a = FileId.Parse("01939a3e-7c00-7000-8000-000000000001");
        var b = FileId.Parse("01939a3e-7c00-7000-8000-000000000002");
        var c = FileId.Parse("01939a3e-7c00-7000-8000-000000000003");
        var d = FileId.Parse("11111111-2222-4333-8444-555555555555");
        var e = FileId.Parse("01939a3e-7c00-7000-8000-000000000005");
        var f = FileId.Parse("01939a3e-7c00-7000-8000-000000000006");
        var g = FileId.Parse("01939a3e-7c00-7000-8000-000000000007");

        // A file with a variant, an alias of the main file and one of the variant, and a retirement that stopped after its rebase marker.
        writer.WriteMainFile(a, ".jpg", [1, 2, 3]);
        writer.WriteVariant(a, "thumb", ".png", [4, 5]);
        writer.WriteAlias(a, "same", sourceVariantId: null, ".jpg");
        writer.WriteAlias(a, "small", "thumb", ".png");
        writer.WriteVariant(a, "old", ".png", [6]);
        writer.WriteVariantHint(a, "old");
        writer.WriteRetiredVariantMarker(a, "old");
        writer.WriteRebaseMarker(a, "old", "keep");

        // An add and a deletion that are pending, a deletion that is committed, and the deletions of one transaction.
        writer.WriteMainFile(b, ".bin", "b"u8);
        writer.WritePendingAddMarker(b);
        writer.WriteMainFile(c, ".bin", "c"u8);
        writer.WritePendingDeleteMarker(c, transactions: 2);
        writer.WriteMainFile(d, string.Empty, "d"u8);
        writer.WriteDeleteMarker(d);
        writer.WriteMainFile(e, ".bin", "e"u8);
        writer.WriteMainFile(f, ".bin", "f"u8);
        writer.CommitDeletions([e, f], _committedJournalId);

        if (formatVersion is 2)
        {
            writer.WriteMainFile(g, ".bin", "g"u8);
            writer.WriteStagedJournal([g], _stagedJournalId);
        }

        writer.WriteCleanupLock();

        string expected = (formatVersion is 1 ? Version1Tree : Version2Tree).ReplaceLineEndings("\n") + "\n";
        ReadTree(writer.BaseDirectory).ShouldBe(expected);
    }

    // What a library of format version 2 does with an info file, as that library did it: full access, read-only access and cleaning, or none of them
    // for a file that it finds malformed.
    [TestMethod]
    [DataRow("version=1\ncreated=2026-01-02T03:04:05.1234567Z\n", "full, read-only, clean")]
    [DataRow("version=2\nread-compat-version=1\nclean-compat-version=2\ncreated=2026-01-02T03:04:05.1234567Z\n", "full, read-only, clean")]
    [DataRow("version=3\nread-compat-version=2\nclean-compat-version=2\n", "read-only, clean")]
    [DataRow("version=2\nread-compat-version=3\n", "full, clean")]
    [DataRow("version=3\nclean-compat-version=2\n", "clean")]
    [DataRow("version=2\r\nread-compat-version=3\r\nclean-compat-version=3\r\n", "full")]
    [DataRow("# version=3\n\nversion\n=3\n  version  =  3  \nversion=1\n", "full, read-only, clean")]
    [DataRow("Version=1\nversion=3\n", "none")]
    [DataRow("version=3\nread-compat-version=3\nclean-compat-version=3\n", "none")]
    [DataRow("version=two\n", "malformed")]
    [DataRow("created=2026-01-01T00:00:00.0000000Z\n", "malformed")]
    [DataRow("version=2\nclean-compat-version=\n", "malformed")]
    [DataRow("version=2\nread-compat-version=x\n", "malformed")]
    public void GetAccess_OfALibraryOfFormatVersion2_IsWhatThatLibraryDid(string infoFile, string expected)
    {
        byte[] content = Encoding.UTF8.GetBytes(infoFile);

        if (expected is "malformed")
        {
            Should.Throw<InvalidDataException>(() => EarlierFormatLibrary.GetAccess(content, libraryVersion: 2));
            return;
        }

        var access = EarlierFormatLibrary.GetAccess(content, libraryVersion: 2);
        string[] allowed = [access.FullAccess ? "full" : null!, access.ReadOnly ? "read-only" : null!, access.Clean ? "clean" : null!];
        string actual = string.Join(", ", allowed.Where(a => a is not null));

        (actual.Length is 0 ? "none" : actual).ShouldBe(expected);
    }

    // The info files that the writer gives its repositories are the first two rows above.
    [TestMethod]
    public void GetInfoFileText_IsTheInfoFileOfEachFormat()
    {
        var created = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567);

        EarlierFormatRepoWriter.GetInfoFileText(1, created).ShouldBe("version=1\ncreated=2026-01-02T03:04:05.1234567Z\n");
        EarlierFormatRepoWriter.GetInfoFileText(2, created)
            .ShouldBe("version=2\nread-compat-version=1\nclean-compat-version=2\ncreated=2026-01-02T03:04:05.1234567Z\n");
    }

    // Every directory and file under a directory, in ordinal order of their paths: a directory with a slash after it, and a file with its content
    // under it, a line for each line of the content, in which a byte that is not printable ASCII is written as \xNN, a carriage return as \r and a
    // line feed as \n.
    private static string ReadTree(IAbsoluteDirectoryPath directory)
    {
        var text = new StringBuilder();
        string root = directory.PathExport;

        var entries = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => (Path: p, Name: Path.GetRelativePath(root, p).Replace('\\', '/')))
            .OrderBy(e => e.Name, StringComparer.Ordinal);

        foreach (var (path, name) in entries)
        {
            if (Directory.Exists(path))
            {
                text.Append(name).Append("/\n");
                continue;
            }

            text.Append(name).Append('\n');

            var content = new StringBuilder();

            foreach (byte value in File.ReadAllBytes(path))
            {
                content.Append(value switch
                {
                    (byte)'\r' => "\\r",
                    (byte)'\n' => "\\n\n",
                    >= 0x20 and < 0x7F => ((char)value).ToString(),
                    _ => $"\\x{value:X2}",
                });
            }

            foreach (string line in TimestampRegex().Replace(content.ToString(), "Timestamp: *").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                text.Append("    ").Append(line).Append('\n');
        }

        return text.ToString();
    }

    [GeneratedRegex(@"Timestamp: .*?(?=\\r\\n)")]
    private static partial Regex TimestampRegex();
}
