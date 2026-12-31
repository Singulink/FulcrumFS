using System.Globalization;
using System.Text;
using FulcrumFS.Utilities;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class InfoFileTests
{
    private const string Id = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string Created = "2025-03-04T05:06:07.0891011Z";
    private const string Header = $"version=3\nread-compat-version=3\nclean-compat-version=3\nid={Id}\n";
    private const string VersionOne = $"version=1\ncreated={Created}\n";
    private const string VersionTwo = $"version=2\nread-compat-version=1\nclean-compat-version=2\ncreated={Created}\n";

    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly DateTime _created = DateTime.Parse(Created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static int _counter;

    [TestMethod]
    public void CreateNew_WritesTheCurrentVersionsANewIdAndTheCreationTime()
    {
        var baseDir = CreateBaseDirectory();
        var info = InfoFile.CreateNew(_created);

        Write(info, baseDir);

        info.RepositoryId.ShouldNotBeNull().ShouldNotBe(Guid.Empty);
        InfoFile.CreateNew(_created).RepositoryId.ShouldNotBe(info.RepositoryId);

        ReadText(baseDir).ShouldBe(
            $"version=3\nread-compat-version=3\nclean-compat-version=3\nid={info.RepositoryId:D}\ncreated={Created}\n");

        baseDir.CombineFile(InfoFile.TempFileName, PathOptions.None).Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void CreateNew_TimeNotInUtc_Throws()
    {
        Should.Throw<ArgumentException>(() => InfoFile.CreateNew(DateTime.Now));
        Should.Throw<ArgumentException>(() => InfoFile.CreateNew(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)));
    }

    [TestMethod]
    public void WriteThenRead_RoundTripsEveryValue()
    {
        var baseDir = CreateBaseDirectory();
        var written = InfoFile.CreateNew(_created).WithBackupPolicyAttached(true).WithDetaching(true).WithBackupChain(true);

        Write(written, baseDir);
        var result = InfoFile.Read(baseDir);

        result.Status.ShouldBe(InfoFileReadStatus.Valid);
        result.Problem.ShouldBeNull();
        result.Versions.ShouldBe(new InfoFileVersions(3, 3, 3));

        var read = result.File.ShouldNotBeNull();
        read.Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        read.RepositoryId.ShouldBe(written.RepositoryId);
        read.Created.ShouldBe(_created);
        read.Created!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        read.IsBackupPolicyAttached.ShouldBeTrue();
        read.IsUpgrading.ShouldBeFalse();
        read.IsDetaching.ShouldBeTrue();
        read.IsBackupChain.ShouldBeTrue();
        read.UnknownLines.ShouldBeEmpty();
        read.GetText().ShouldBe(written.GetText());
    }

    [TestMethod]
    [DataRow(false, false, false, false, "")]
    [DataRow(true, false, false, false, "backup-policy=true\n")]
    [DataRow(false, true, false, false, "upgrading=true\n")]
    [DataRow(false, false, true, false, "detaching=true\n")]
    [DataRow(false, false, false, true, "")]
    [DataRow(true, true, true, true, "backup-policy=true\nupgrading=true\ndetaching=true\n")]
    public void Flags_AreWrittenOnlyWhileSet(bool policy, bool upgrading, bool detaching, bool chain, string flagLines)
    {
        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, Header + "backup-policy=true\nupgrading=true\ndetaching=true\nbackup-chain=true\n");

        var info = InfoFile.Read(baseDir).File!
            .WithBackupPolicyAttached(policy).WithUpgrading(upgrading).WithDetaching(detaching).WithBackupChain(chain);

        Write(info, baseDir);

        // The mark of a chain comes before the ID.
        ReadText(baseDir).ShouldBe((chain ? Header.Replace("id=", "backup-chain=true\nid=", StringComparison.Ordinal) : Header) + flagLines);

        var read = InfoFile.Read(baseDir).File.ShouldNotBeNull();
        read.IsBackupPolicyAttached.ShouldBe(policy);
        read.IsUpgrading.ShouldBe(upgrading);
        read.IsDetaching.ShouldBe(detaching);
        read.IsBackupChain.ShouldBe(chain);
    }

    [TestMethod]
    public void Rewrite_CarriesUnknownKeysAndCommentsOverInTheirOrderAndDropsBlankLines()
    {
        string content =
            "# Written by hand after a restore.\r\n" +
            $"created={Created}\r\n" +
            "zeta=last key read first\r\n" +
            "\r\n" +
            Header.Replace("\n", "\r\n", StringComparison.Ordinal) +
            "   \t\r\n" +
            "  x.y_z-1 \t=  spaced value with = signs ==  \r\n" +
            "\t# indented comment \r\n" +
            "empty=\r\n" +
            "Mixed-Case=Kept\r\n" +
            "zeta=a second line of an unknown key\r\n" +
            "unicode=Grüße, 東京 🚀";

        const string unknown =
            "# Written by hand after a restore.\n" +
            "zeta=last key read first\n" +
            "x.y_z-1=spaced value with = signs ==\n" +
            "# indented comment\n" +
            "empty=\n" +
            "Mixed-Case=Kept\n" +
            "zeta=a second line of an unknown key\n" +
            "unicode=Grüße, 東京 🚀\n";

        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, content);

        var info = InfoFile.Read(baseDir).File.ShouldNotBeNull();
        info.UnknownLines.ShouldBe(unknown.TrimEnd('\n').Split('\n'));

        Write(info.WithDetaching(true), baseDir);

        // The canonical text: the known keys in their order, then what is not known, as it was read but trimmed, with line feeds only.
        byte[] expected = Encoding.UTF8.GetBytes(Header + $"created={Created}\n" + "detaching=true\n" + unknown);
        File.ReadAllBytes(InfoPath(baseDir).PathExport).ShouldBe(expected);

        Write(InfoFile.Read(baseDir).File!.WithDetaching(false), baseDir);
        File.ReadAllBytes(InfoPath(baseDir).PathExport).ShouldBe(Encoding.UTF8.GetBytes(Header + $"created={Created}\n" + unknown));
    }

    [TestMethod]
    public void Read_VersionOne_IsValidWithItsCreationTimeAndNoId()
    {
        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, VersionOne);

        var result = InfoFile.Read(baseDir);

        result.Status.ShouldBe(InfoFileReadStatus.Valid);
        result.Versions.ShouldBe(new InfoFileVersions(1, 1, 1));

        var info = result.File.ShouldNotBeNull();
        info.RepositoryId.ShouldBeNull();
        info.Created.ShouldBe(_created);
        info.IsBackupPolicyAttached.ShouldBeFalse();
        info.IsUpgrading.ShouldBeFalse();
        info.IsDetaching.ShouldBeFalse();
        info.IsBackupChain.ShouldBeFalse();
        info.UnknownLines.ShouldBeEmpty();
    }

    [TestMethod]
    public void Read_VersionTwo_IsValidWithItsCompatibilityVersions()
    {
        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, VersionTwo);

        var result = InfoFile.Read(baseDir);

        result.Status.ShouldBe(InfoFileReadStatus.Valid);
        result.Versions.ShouldBe(new InfoFileVersions(2, 1, 2));
        result.File!.RepositoryId.ShouldBeNull();
        result.File.Created.ShouldBe(_created);
    }

    [TestMethod]
    public void Read_FileWrittenByVersionTwoCode_IsValid()
    {
        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, EarlierFormatRepoWriter.GetInfoFileText(2, _created));

        var result = InfoFile.Read(baseDir);

        result.Status.ShouldBe(InfoFileReadStatus.Valid);
        result.Versions.ShouldBe(new InfoFileVersions(2, 1, 2));
        result.File!.Created.ShouldBe(_created);
    }

    [TestMethod]
    [DataRow(VersionOne)]
    [DataRow(VersionTwo)]
    [DataRow(VersionTwo + "custom=kept as it is\n")]
    public void StartUpgrade_WritesVersionThreeWithANewIdAndTheUpgradingFlag(string earlier)
    {
        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, earlier);

        var upgrading = InfoFile.Read(baseDir).File!.StartUpgrade();
        Write(upgrading, baseDir);

        string unknown = earlier.Contains("custom", StringComparison.Ordinal) ? "custom=kept as it is\n" : string.Empty;
        ReadText(baseDir).ShouldBe(
            $"version=3\nread-compat-version=3\nclean-compat-version=3\nid={upgrading.RepositoryId:D}\ncreated={Created}\nupgrading=true\n" + unknown);

        // The upgrade ends by clearing the flag; the ID stays.
        var read = InfoFile.Read(baseDir).File!;
        read.IsUpgrading.ShouldBeTrue();
        Write(read.WithUpgrading(false), baseDir);

        var done = InfoFile.Read(baseDir).File!;
        done.IsUpgrading.ShouldBeFalse();
        done.RepositoryId.ShouldBe(upgrading.RepositoryId);

        // A library of format version 2 no longer opens the repository.
        byte[] bytes = Encoding.UTF8.GetBytes(ReadText(baseDir));
        EarlierFormatLibrary.GetAccess(bytes, libraryVersion: 2).ShouldBe(new EarlierFormatLibrary.Access(false, false, false));
    }

    [TestMethod]
    public void EarlierVersion_CannotBeChangedOrWritten()
    {
        var info = InfoFile.Parse(Encoding.UTF8.GetBytes(VersionTwo)).File!;
        var baseDir = CreateBaseDirectory();

        Should.Throw<InvalidOperationException>(() => info.WithUpgrading(true));
        Should.Throw<InvalidOperationException>(() => info.WithDetaching(true));
        Should.Throw<InvalidOperationException>(() => info.WithBackupPolicyAttached(true));
        Should.Throw<InvalidOperationException>(() => info.WithBackupChain(true));
        Should.Throw<InvalidOperationException>(() => info.GetText());
        Should.Throw<InvalidOperationException>(() => info.Write(baseDir));

        Should.Throw<InvalidOperationException>(() => InfoFile.CreateNew(_created).StartUpgrade());

        InfoPath(baseDir).Exists.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("\n")]
    [DataRow("\r\n  \t\r\n\r\n")]
    [DataRow("\uFEFF")]
    [DataRow("hello world")]
    [DataRow("versions=3\nid=x\n")]
    [DataRow("read-compat-version=3\nclean-compat-version=3\n")]
    [DataRow("# version=3\n")]
    [DataRow("{\"version\": 3}\n")]
    public void Read_NoVersionKey_IsNotAnInfoFile(string content)
    {
        var result = Parse(content);

        result.Status.ShouldBe(InfoFileReadStatus.NotAnInfoFile);
        result.Problem.ShouldNotBeNullOrEmpty();
        result.File.ShouldBeNull();
        result.Versions.ShouldBe(default);
    }

    [TestMethod]
    public void Read_BinaryOrLargeFile_IsNotAnInfoFile()
    {
        var baseDir = CreateBaseDirectory();

        byte[] binary = new byte[4096];
        new Random(42).NextBytes(binary);
        File.WriteAllBytes(InfoPath(baseDir).PathExport, binary);
        InfoFile.Read(baseDir).Status.ShouldBe(InfoFileReadStatus.NotAnInfoFile);

        // Too large to be one, even with a version key.
        WriteText(baseDir, Header + "padding=" + new string('x', InfoFile.MaxFileLength) + "\n");
        var result = InfoFile.Read(baseDir);
        result.Status.ShouldBe(InfoFileReadStatus.NotAnInfoFile);
        result.Problem.ShouldNotBeNull().ShouldContain(InfoFile.MaxFileLength.ToString(CultureInfo.InvariantCulture));
    }

    // Each form that is accepted, alone, is read as the canonical file it stands for, and a rewrite writes that canonical text.
    [TestMethod]
    [DataRow("version=3\r\nread-compat-version=3\r\nclean-compat-version=3\r\nid=" + Id + "\r\n", Header, DisplayName = "CRLF line endings")]
    [DataRow("version=3\nread-compat-version=3\r\nclean-compat-version=3\nid=" + Id + "\r\n", Header, DisplayName = "Mixed line endings")]
    [DataRow("version=3\nread-compat-version=3\nclean-compat-version=3\nid=" + Id, Header, DisplayName = "No line feed at the end")]
    [DataRow("\uFEFF" + Header, Header, DisplayName = "Byte order mark")]
    [DataRow("\n\nversion=3\n\n  \t\nread-compat-version=3\nclean-compat-version=3\n \nid=" + Id + "\n\n\n", Header, DisplayName = "Blank lines")]
    [DataRow(" \tversion \t= \t3 \t\n  read-compat-version=  3\nclean-compat-version\t=3\nid = " + Id + "  \n", Header, DisplayName = "Blanks around keys and values")]
    [DataRow("VERSION=3\nRead-Compat-Version=3\nclean-COMPAT-version=3\nId=" + Id + "\n", Header, DisplayName = "Keys in any case")]
    [DataRow("version=+3\nread-compat-version=03\nclean-compat-version=003\nid=" + Id + "\n", Header, DisplayName = "Versions with a sign or leading zeros")]
    [DataRow(Header + "version=3\nversion=03\nid=" + Id + "\nid=" + "0F8FAD5B-D9CB-469F-A165-70867728950E" + "\n", Header, DisplayName = "Known keys repeated with the same meaning")]
    [DataRow("version=3\nid=0F8FAD5B-D9CB-469F-A165-70867728950E\n", Header, DisplayName = "Id in upper case")]
    [DataRow("version=3\nid=0f8fad5bd9cb469fa16570867728950e\n", Header, DisplayName = "Id without hyphens")]
    [DataRow("version=3\nid={0f8fad5b-d9cb-469f-a165-70867728950e}\n", Header, DisplayName = "Id in braces")]
    [DataRow(Header + "created=2025-03-04T05:06:07.0891011Z\n", Header + "created=2025-03-04T05:06:07.0891011Z\n", DisplayName = "Created as written")]
    [DataRow(Header + "created=2025-03-04T05:06:07Z\n", Header + "created=2025-03-04T05:06:07.0000000Z\n", DisplayName = "Created to the second")]
    [DataRow(Header + "created=2025-03-04T07:06:07.5+02:00\n", Header + "created=2025-03-04T05:06:07.5000000Z\n", DisplayName = "Created with an offset")]
    [DataRow(Header + "created=2025-03-04 05:06:07Z\n", Header + "created=2025-03-04T05:06:07.0000000Z\n", DisplayName = "Created with a space")]
    [DataRow(Header + "backup-policy=TRUE\nupgrading=True\ndetaching= true \n", Header + "backup-policy=true\nupgrading=true\ndetaching=true\n", DisplayName = "Flags in any case")]
    [DataRow(Header + "Backup-Chain=tRUE\n", "version=3\nread-compat-version=3\nclean-compat-version=3\nbackup-chain=true\nid=" + Id + "\n", DisplayName = "Mark of a chain after the ID")]
    public void Read_AcceptedForm_IsReadAsTheCanonicalFile(string content, string canonical)
    {
        var result = Parse(content);

        result.Status.ShouldBe(InfoFileReadStatus.Valid, result.Problem);
        result.Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        result.File!.RepositoryId.ShouldBe(Guid.Parse(Id));
        result.File.UnknownLines.ShouldBeEmpty();
        result.File.GetText().ShouldBe(canonical);

        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, content);
        Write(InfoFile.Read(baseDir).File!, baseDir);
        ReadText(baseDir).ShouldBe(canonical);
    }

    [TestMethod]
    public void Read_FileSavedByNotepad_IsReadAndRewrittenCanonically()
    {
        // A byte order mark, CRLF line endings, a comment, blanks a hand left behind, and a trailing blank line.
        const string notepad =
            "\uFEFF# Repaired by hand.\r\n" +
            "version = 3\r\n" +
            "read-compat-version=3\r\n" +
            "clean-compat-version=3\r\n" +
            "id=" + Id + "\r\n" +
            "created=" + Created + "\r\n" +
            "upgrading=true \r\n" +
            "custom = kept\r\n" +
            "\r\n";

        var baseDir = CreateBaseDirectory();
        File.WriteAllBytes(InfoPath(baseDir).PathExport, Encoding.UTF8.GetBytes(notepad));

        var info = InfoFile.Read(baseDir).File.ShouldNotBeNull();
        info.Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        info.RepositoryId.ShouldBe(Guid.Parse(Id));
        info.Created.ShouldBe(_created);
        info.IsUpgrading.ShouldBeTrue();
        info.UnknownLines.ShouldBe(["# Repaired by hand.", "custom=kept"]);

        Write(info.WithUpgrading(false), baseDir);

        File.ReadAllBytes(InfoPath(baseDir).PathExport).ShouldBe(Encoding.UTF8.GetBytes(Header + $"created={Created}\n# Repaired by hand.\ncustom=kept\n"));
    }

    [TestMethod]
    public void Read_UnknownKeyTwice_IsKeptTwice()
    {
        var info = Parse(Header + "custom=1\ncustom=2\ncustom=1\n").File.ShouldNotBeNull();
        info.UnknownLines.ShouldBe(["custom=1", "custom=2", "custom=1"]);
    }

    [TestMethod]

    // A line that is not blank, a comment or key=value: version 2 skipped such a line, which is where a damaged flag line would vanish.
    [DataRow(Header + "garbage line\n", "Line 5 ('garbage line') is not blank, a comment or key=value")]
    [DataRow(Header + "upgrad\n", "Line 5 ('upgrad')")]
    [DataRow(Header + "=no key\n", "Line 5 ('=no key')")]
    [DataRow(Header + "  \t= value\n", "Line 5 ('  \t= value')")]
    [DataRow("\uFEFF# comment\r\n\r\nversion=3\r\nid=" + Id + "\r\nbroken\r\n", "Line 5 ('broken')")]
    [DataRow("version=x\nbroken\n", "Line 2 ('broken')")]
    [DataRow("version=2\nbroken\n", "Line 2 ('broken')")]

    // One of a newer version whose repository this library would read: its form is one that this library knows.
    [DataRow("version=4\nread-compat-version=3\nbroken\n", "Line 3 ('broken')")]
    [DataRow("broken\nversion=4\nread-compat-version=1\nclean-compat-version=4\n", "Line 1 ('broken')")]

    // The versions.
    [DataRow("version=\nid=" + Id + "\n", "Line 1 ('version='): the value of 'version' is not a version")]
    [DataRow("version=-3\nid=" + Id + "\n", "Line 1 ('version=-3')")]
    [DataRow("version=0\nid=" + Id + "\n", "Line 1 ('version=0')")]
    [DataRow("version=3.0\nid=" + Id + "\n", "Line 1 ('version=3.0')")]
    [DataRow("version=3 3\nid=" + Id + "\n", "Line 1 ('version=3 3')")]
    [DataRow("version=three\nid=" + Id + "\n", "Line 1 ('version=three')")]
    [DataRow("version=99999999999\nid=" + Id + "\n", "Line 1 ('version=99999999999')")]
    [DataRow("version=3\nread-compat-version=4\nid=" + Id + "\n", "Line 2 ('read-compat-version=4'): the value of 'read-compat-version' is greater than")]
    [DataRow("version=3\nclean-compat-version=x\nid=" + Id + "\n", "Line 2 ('clean-compat-version=x')")]
    [DataRow("version=3\nclean-compat-version=0\nid=" + Id + "\n", "Line 2 ('clean-compat-version=0')")]

    // The repository ID.
    [DataRow("version=3\n", "The file has no 'id' key")]
    [DataRow("version=3\nid=\n", "Line 2 ('id='): the value of 'id' is not a GUID")]
    [DataRow("version=3\nid=00000000-0000-0000-0000-000000000000\n", "Line 2 ('id=00000000-0000-0000-0000-000000000000')")]
    [DataRow("version=3\nid=0f8fad5b-d9cb-469f-a165\n", "Line 2 ('id=0f8fad5b-d9cb-469f-a165')")]

    // The creation time.
    [DataRow(Header + "created=\n", "Line 5 ('created='): the value of 'created' is not a time with a time zone")]
    [DataRow(Header + "created=2025-03-04T05:06:07.0891011\n", "Line 5 ('created=2025-03-04T05:06:07.0891011')")]
    [DataRow(Header + "created=yesterday\n", "Line 5 ('created=yesterday')")]
    [DataRow("version=2\ncreated=2025-03-04 05:06:07\n", "Line 2 ('created=2025-03-04 05:06:07')")]

    // The flags: a flag that is not set has no line.
    [DataRow(Header + "backup-policy=false\n", "Line 5 ('backup-policy=false'): the value of 'backup-policy' is not 'true'")]
    [DataRow(Header + "backup-policy=\n", "Line 5 ('backup-policy=')")]
    [DataRow(Header + "upgrading=1\n", "Line 5 ('upgrading=1')")]
    [DataRow(Header + "detaching=yes\n", "Line 5 ('detaching=yes')")]
    [DataRow(Header + "backup-chain=false\n", "Line 5 ('backup-chain=false'): the value of 'backup-chain' is not 'true'")]

    // A known key twice with different meanings.
    [DataRow("version=3\nversion=4\nid=" + Id + "\n", "Line 2 ('version=4'): the key 'version' appears again with a different value")]
    [DataRow(Header + "ID=7c9e6679-7425-40de-944b-e07fc1f90ae7\n", "Line 5 ('ID=7c9e6679-7425-40de-944b-e07fc1f90ae7')")]
    [DataRow(Header + "upgrading=true\nupgrading=false\n", "Line 6 ('upgrading=false')")]

    // The keys of version 3 in an earlier version.
    [DataRow(VersionTwo + "id=" + Id + "\n", "Line 5 ('id=" + Id + "'): the key 'id' is not part of format version 2")]
    [DataRow(VersionOne + "upgrading=true\n", "Line 3 ('upgrading=true'): the key 'upgrading' is not part of format version 1")]
    [DataRow(VersionTwo + "Detaching = true\n", "Line 5 ('Detaching = true')")]
    [DataRow(VersionTwo + "backup-policy=true\n", "'backup-policy' is not part of format version 2")]
    [DataRow(VersionTwo + "backup-chain=true\n", "'backup-chain' is not part of format version 2")]
    public void Read_Refused_IsMalformedAndNamesTheLine(string content, string problem)
    {
        var result = Parse(content);

        result.Status.ShouldBe(InfoFileReadStatus.Malformed);
        result.Problem.ShouldNotBeNull().ShouldContain(problem);
        result.File.ShouldBeNull();
        result.Versions.ShouldBe(default);
    }

    [TestMethod]
    public void Read_LongLine_IsQuotedCutShort()
    {
        string line = "garbage " + new string('x', 200);
        var result = Parse(Header + line + "\n");

        result.Status.ShouldBe(InfoFileReadStatus.Malformed);
        result.Problem.ShouldBe($"Line 5 ('{line[..80]}...') is not blank, a comment or key=value.");
    }

    // Nothing else is interpreted, whatever its form, where this library reads neither the info file nor the repository.
    [TestMethod]
    [DataRow("version=4\nbroken\n", 4)]
    [DataRow("[later]\nversion=4\nread-compat-version=4\n", 4)]
    [DataRow("version=5\nread-compat-version=4\nclean-compat-version=5\nlater=\uFFFF\n=\n", 4)]
    public void Read_NewerVersionWithLinesOfAnotherForm_IsNewer(string content, int readCompat)
    {
        var result = Parse(content);
        result.Status.ShouldBe(InfoFileReadStatus.NewerFormat);
        result.Versions.ReadCompat.ShouldBe(readCompat);
        result.File.ShouldBeNull();

        // Also where the text is not valid.
        InfoFile.Parse([.. Encoding.UTF8.GetBytes(content), 0xFF]).Status.ShouldBe(InfoFileReadStatus.NewerFormat);
        InfoFile.Parse([.. "version=4\nread-compat-version=3\nlater="u8, 0xFF]).Status.ShouldBe(InfoFileReadStatus.Malformed);
    }

    // The mark comes before a key that is required, so a file that was cut off is that of a chain or none at all.
    [TestMethod]
    public void Read_InfoFileOfAChainThatWasCutOff_IsNeverThatOfARepository()
    {
        byte[] content = Encoding.UTF8.GetBytes(InfoFile.CreateNewForBackupChain(Guid.Parse(Id), _created).GetText());

        for (int length = 0; length < content.Length; length++)
        {
            var result = InfoFile.Parse(content.AsSpan(0, length));

            if (result.File is { } info)
                info.IsBackupChain.ShouldBeTrue($"cut at {length}");
        }

        InfoFile.Parse(content).File.ShouldNotBeNull().IsBackupChain.ShouldBeTrue();
    }

    [TestMethod]
    public void Read_InvalidUtf8_IsMalformed()
    {
        byte[] invalid = [.. Encoding.UTF8.GetBytes(Header + "custom="), 0xFF, 0xFE, (byte)'\n'];
        var result = InfoFile.Parse(invalid);

        result.Status.ShouldBe(InfoFileReadStatus.Malformed);
        result.Problem.ShouldNotBeNull().ShouldContain("UTF-8");
    }

    [TestMethod]
    public void Read_EarlierVersionsInTolerantForm_AreReadAndUpgraded()
    {
        const string versionOne = "\uFEFF# made by FulcrumFS 1.0\r\nVersion = 01\r\n\r\n created = " + Created + " \r\n";
        const string versionTwo = "version=2\r\nread-compat-version=1\r\nclean-compat-version=2\r\ncreated=" + Created + "\r\n\r\n";

        var one = Parse(versionOne).File.ShouldNotBeNull();
        one.Versions.ShouldBe(new InfoFileVersions(1, 1, 1));
        one.Created.ShouldBe(_created);
        one.UnknownLines.ShouldBe(["# made by FulcrumFS 1.0"]);

        var two = Parse(versionTwo).File.ShouldNotBeNull();
        two.Versions.ShouldBe(new InfoFileVersions(2, 1, 2));
        two.Created.ShouldBe(_created);

        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, versionOne);

        var upgrading = InfoFile.Read(baseDir).File!.StartUpgrade();
        Write(upgrading, baseDir);

        ReadText(baseDir).ShouldBe(
            $"version=3\nread-compat-version=3\nclean-compat-version=3\nid={upgrading.RepositoryId:D}\ncreated={Created}\nupgrading=true\n# made by FulcrumFS 1.0\n");

        WriteText(baseDir, versionTwo);
        upgrading = InfoFile.Read(baseDir).File!.StartUpgrade();
        Write(upgrading, baseDir);

        ReadText(baseDir).ShouldBe($"version=3\nread-compat-version=3\nclean-compat-version=3\nid={upgrading.RepositoryId:D}\ncreated={Created}\nupgrading=true\n");
    }

    [TestMethod]
    public void Read_CompatibilityVersionsMissing_AreTheFormatVersion()
    {
        var result = Parse($"version=3\nid={Id}\n");

        result.Status.ShouldBe(InfoFileReadStatus.Valid);
        result.Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        result.File!.Created.ShouldBeNull();

        // Written again, they are written out.
        result.File.GetText().ShouldBe(Header);
    }

    [TestMethod]
    [DataRow("version=4\n", 4, 4, 4)]
    [DataRow("version=4\nread-compat-version=3\nclean-compat-version=4\n", 4, 3, 4)]
    [DataRow("version=5\nread-compat-version=2\nclean-compat-version=3\nid=anything\nupgrading=maybe\nnew-key=1\n", 5, 2, 3)]
    public void Read_NewerFormat_GivesOnlyItsVersions(string content, int format, int readCompat, int cleanCompat)
    {
        var result = Parse(content);

        result.Status.ShouldBe(InfoFileReadStatus.NewerFormat);
        result.Versions.ShouldBe(new InfoFileVersions(format, readCompat, cleanCompat));
        result.File.ShouldBeNull();
        result.Problem.ShouldBeNull();
    }

    [TestMethod]
    public void Read_NewerFormatWithBadVersions_IsMalformed()
    {
        Parse("version=4\nread-compat-version=5\n").Status.ShouldBe(InfoFileReadStatus.Malformed);
        Parse("version=4\nversion=5\n").Status.ShouldBe(InfoFileReadStatus.Malformed);

        // The same version twice means one thing, and the reading rules are the same for every version.
        var result = Parse("﻿Version = +4\r\nversion=04\r\n# from a newer library\r\nread-compat-version=3\r\nnew-key=1");
        result.Status.ShouldBe(InfoFileReadStatus.NewerFormat);
        result.Versions.ShouldBe(new InfoFileVersions(4, 3, 4));
    }

    [TestMethod]
    public void Read_NoFile_Throws()
    {
        var baseDir = CreateBaseDirectory();
        Should.Throw<FileNotFoundException>(() => InfoFile.Read(baseDir));
    }

    [TestMethod]
    public void Read_LeftoverTempFile_IsIgnoredAndTheNextWriteReplacesIt()
    {
        var baseDir = CreateBaseDirectory();
        var info = InfoFile.CreateNew(_created);
        Write(info, baseDir);

        // A crash after the temporary file was written, partly or wholly, and before the rename.
        var tempFile = baseDir.CombineFile(InfoFile.TempFileName, PathOptions.None);
        File.WriteAllText(tempFile.PathExport, "version=3\nread-compat-ver");

        var result = InfoFile.Read(baseDir);
        result.Status.ShouldBe(InfoFileReadStatus.Valid);
        result.File!.GetText().ShouldBe(info.GetText());

        var changed = result.File.WithBackupPolicyAttached(true);
        Write(changed, baseDir);

        tempFile.Exists.ShouldBeFalse();
        ReadText(baseDir).ShouldBe(changed.GetText());
    }

    [TestMethod]
    public void Write_LeftoverTempFileFromVersionTwo_IsOverwritten()
    {
        var baseDir = CreateBaseDirectory();
        WriteText(baseDir, VersionTwo);
        File.WriteAllText(baseDir.CombineFile(InfoFile.TempFileName, PathOptions.None).PathExport, VersionTwo + VersionTwo + VersionTwo);

        var upgrading = InfoFile.Read(baseDir).File!.StartUpgrade();
        Write(upgrading, baseDir);

        ReadText(baseDir).ShouldBe(upgrading.GetText());
        baseDir.CombineFile(InfoFile.TempFileName, PathOptions.None).Exists.ShouldBeFalse();
    }

    [TestMethod]
    [DoNotParallelize]
    public void Write_FlushesTheWholeTempFileBeforeTheRenameAndTheDirectoryAfterIt()
    {
        var baseDir = CreateBaseDirectory();
        Write(InfoFile.CreateNew(_created), baseDir);
        string before = ReadText(baseDir);

        var changed = InfoFile.Read(baseDir).File!.WithBackupPolicyAttached(true);
        var tempFile = baseDir.CombineFile(InfoFile.TempFileName, PathOptions.None);
        var flushes = new List<(string Path, string Info, string? Temp)>();

        DurableIO.Observer = path =>
        {
            if (path.StartsWith(baseDir.PathExport, StringComparison.Ordinal))
                flushes.Add((path, ReadText(baseDir), tempFile.Exists ? ReadShared(tempFile) : null));
        };

        try
        {
            changed.Write(baseDir);
        }
        finally
        {
            DurableIO.Observer = null;
        }

        flushes.Count.ShouldBe(2);

        // The temporary file is flushed whole while the info file is still the old one, and the directory after the rename.
        flushes[0].Path.ShouldBe(tempFile.PathExport);
        flushes[0].Info.ShouldBe(before);
        flushes[0].Temp.ShouldBe(changed.GetText());

        flushes[1].Path.ShouldBe(baseDir.PathExport);
        flushes[1].Info.ShouldBe(changed.GetText());
        flushes[1].Temp.ShouldBeNull();
    }

    [TestMethod]
    [DoNotParallelize]
    public void Write_FailsBeforeTheRename_LeavesTheOldFileAndNoTempFile()
    {
        var baseDir = CreateBaseDirectory();
        var info = InfoFile.CreateNew(_created);
        Write(info, baseDir);

        var tempFile = baseDir.CombineFile(InfoFile.TempFileName, PathOptions.None);

        DurableIO.Observer = path =>
        {
            if (path == tempFile.PathExport)
                throw new IOException("Simulated failure after the temporary file was flushed.");
        };

        try
        {
            Should.Throw<IOException>(() => info.WithDetaching(true).Write(baseDir));
        }
        finally
        {
            DurableIO.Observer = null;
        }

        ReadText(baseDir).ShouldBe(info.GetText());
        tempFile.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void Write_WhileAReaderHasTheFileOpen_FailsOnWindowsAndChangesNothing()
    {
        var baseDir = CreateBaseDirectory();
        var info = InfoFile.CreateNew(_created);
        Write(info, baseDir);

        // Opened as Read opens it. Windows does not replace a file that has a handle open, even one that shares deletion; Unix does.
        using (InfoPath(baseDir).OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            if (OperatingSystem.IsWindows())
                Should.Throw<IOException>(() => info.WithDetaching(true).Write(baseDir));
            else
                info.WithDetaching(true).Write(baseDir);
        }

        InfoFile.Read(baseDir).File!.IsDetaching.ShouldBe(!OperatingSystem.IsWindows());
        baseDir.CombineFile(InfoFile.TempFileName, PathOptions.None).Exists.ShouldBeFalse();

        // Once the reader has closed it, the rewrite succeeds.
        Write(info.WithDetaching(true), baseDir);
        InfoFile.Read(baseDir).File!.IsDetaching.ShouldBeTrue();
    }

    // Writes the file as a caller of the library does: again, for a moment, while Windows refuses the rename because something outside the test has the
    // info file open, as a scanner has a file that was just written (see the remarks of InfoFile.Write).
    private static void Write(InfoFile info, IAbsoluteDirectoryPath baseDir)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                info.Write(baseDir);
                return;
            }
            catch (UnauthorizedIOAccessException) when (attempt < 100)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static InfoFileReadResult Parse(string content) => InfoFile.Parse(Encoding.UTF8.GetBytes(content));

    private static IAbsoluteFilePath InfoPath(IAbsoluteDirectoryPath baseDir) => baseDir.CombineFile(FileRepoPaths.InfoFileName, PathOptions.None);

    private static void WriteText(IAbsoluteDirectoryPath baseDir, string text) => File.WriteAllBytes(InfoPath(baseDir).PathExport, Encoding.UTF8.GetBytes(text));

    private static string ReadText(IAbsoluteDirectoryPath baseDir) => ReadShared(InfoPath(baseDir));

    private static string ReadShared(IAbsoluteFilePath file)
    {
        using var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, new UTF8Encoding(false));

        return reader.ReadToEnd();
    }

    private static IAbsoluteDirectoryPath CreateBaseDirectory()
    {
        var baseDir = _appDir.CombineDirectory("InfoFile_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture), PathOptions.None);

        if (baseDir.Exists)
            baseDir.Delete(true);

        baseDir.Create();
        return baseDir;
    }
}
