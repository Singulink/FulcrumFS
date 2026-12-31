using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The names and paths under backup/, those of a chain, and the name of a checksum marker.
[PrefixTestClass]
public sealed class BackupNameTests
{
    private static readonly IAbsoluteDirectoryPath _baseDirectory = DirectoryPath.GetAppBase().CombineDirectory("repo", PathOptions.None);
    private static readonly BackupDirectory _backup = new RepoLayout(_baseDirectory).Backup;

    [TestMethod]
    public void Paths_OfTheBackupDirectory()
    {
        GetPath(_backup.Directory).ShouldBe("backup");
        GetPath(_backup.PolicyFile).ShouldBe("backup/policy");
        GetPath(_backup.SequenceFile).ShouldBe("backup/seq");
        GetPath(_backup.ChangesDirectory).ShouldBe("backup/changes");
        GetPath(_backup.TargetsDirectory).ShouldBe("backup/targets");
        GetPath(_backup.GetChangeSetFile(42)).ShouldBe("backup/changes/0000000042.changes");
        GetPath(_backup.GetCursorFile("off-site_2")).ShouldBe("backup/targets/off-site_2");
        GetPath(_backup.GetBaseFile("off-site_2")).ShouldBe("backup/targets/off-site_2.base");
        GetPath(BackupDirectory.GetTemporaryFile(_backup.PolicyFile)).ShouldBe("backup/policy.tmp");
        GetPath(BackupDirectory.GetTemporaryFile(_backup.GetBaseFile("a"))).ShouldBe("backup/targets/a.base.tmp");
    }

    [TestMethod]
    public void Paths_OfATarget_TakeOnlyANormalizedId()
    {
        foreach (string id in (string[])[string.Empty, "A", "../policy", "a.base", new string('a', 65)])
        {
            Should.Throw<ArgumentException>(() => _backup.GetCursorFile(id), id);
            Should.Throw<ArgumentException>(() => _backup.GetBaseFile(id), id);
        }
    }

    [TestMethod]
    public void TargetFileNames_AreParsedAsTheyAreWritten()
    {
        BackupDirectory.TryParseTargetFileName(_backup.GetCursorFile("base").Name, out string? id, out bool isBase).ShouldBeTrue();
        id.ShouldBe("base");
        isBase.ShouldBeFalse();

        BackupDirectory.TryParseTargetFileName(_backup.GetBaseFile("a").Name, out id, out isBase).ShouldBeTrue();
        id.ShouldBe("a");
        isBase.ShouldBeTrue();

        foreach (string name in (string[])[string.Empty, ".base", "A", "A.base", "a.BASE", "a.base.base", "a.tmp", "a.base.tmp", "a b", new string('a', 65)])
            BackupDirectory.TryParseTargetFileName(name, out _, out _).ShouldBeFalse(name);
    }

    [TestMethod]
    public void TemporaryChangeSetNames_AreRandom_AndRecognized()
    {
        var file = _backup.GetNewTemporaryChangeSetFile(42);

        GetPath(file).ShouldStartWith("backup/changes/0000000042.");
        file.Name.Length.ShouldBe(10 + 1 + 16 + 4);
        BackupDirectory.IsTemporaryChangeSetName(file.Name).ShouldBeTrue();
        BackupRunFileName.TryParse(file.Name, out _).ShouldBeFalse();
        _backup.GetNewTemporaryChangeSetFile(42).Name.ShouldNotBe(file.Name);
        Should.Throw<ArgumentException>(() => _backup.GetNewTemporaryChangeSetFile(0));

        BackupDirectory.IsTemporaryChangeSetName("0000000042.4f9c2a7d31b8e605.tmp").ShouldBeTrue();

        foreach (string name in (string[])["0000000042.tmp", "0000000042.changes", "0000000000.4f9c2a7d31b8e605.tmp", "0000000042.4F9C2A7D31B8E605.tmp",
            "0000000042-4f9c2a7d31b8e605.tmp", "0000000042.4f9c2a7d31b8e605.TMP", "0000000042.4f9c2a7d31b8e605.tmpx",])
        {
            BackupDirectory.IsTemporaryChangeSetName(name).ShouldBeFalse(name);
        }
    }

    [TestMethod]
    [DataRow("0000000001.changes", (int)BackupRunFileKind.ChangeSet, 1L)]
    [DataRow("9999999999.manifest", (int)BackupRunFileKind.Manifest, 9_999_999_999L)]
    [DataRow("0000000042.plan", (int)BackupRunFileKind.ManifestPlan, 42L)]
    public void RunFileName_RoundTrip(string text, int kind, long run)
    {
        var name = new BackupRunFileName((BackupRunFileKind)kind, run);

        name.ToString().ShouldBe(text);
        BackupRunFileName.TryParse(text, out var parsed).ShouldBeTrue();
        parsed.ShouldBe(name);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0000000042")]
    [DataRow("0000000000.changes")]
    [DataRow("42.changes")]
    [DataRow("00000000042.changes")]
    [DataRow("0000000042.CHANGES")]
    [DataRow("0000000042.change")]
    [DataRow("0000000042.tmp")]
    [DataRow("0000000042.manifest.plan")]
    [DataRow("+000000042.changes")]
    [DataRow("000000004\u0662.changes")]
    public void RunFileName_ThatTheRepositoryDidNotWrite_IsNotParsed(string text) => BackupRunFileName.TryParse(text, out _).ShouldBeFalse();

    [TestMethod]
    public void Keys_OfAChain()
    {
        var repository = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var chain = Guid.Parse("c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8");
        var file = Guid.Parse("01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3");

        BackupChainLayout.GetChainKey(repository, chain).ShouldBe("0f8fad5b-d9cb-469f-a165-70867728950e/c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8");
        BackupChainLayout.InfoFileKey.ShouldBe("fulcrumfs.info");
        BackupChainLayout.ChainInfoFileKey.ShouldBe("chain.info");
        BackupChainLayout.TempDirectoryKey.ShouldBe("temp");
        BackupChainLayout.GetGroupKey(file).ShouldBe("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3");
        BackupChainLayout.GetIndeterminateKey(file).ShouldBe("indeterminate/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3");
        BackupChainLayout.GetManifestKey(42).ShouldBe("backups/0000000042.manifest");
        BackupChainLayout.GetPlanKey(42).ShouldBe("backups/0000000042.plan");

        // The same layout as a repository has.
        GetPath(new RepoLayout(_baseDirectory).GetGroupDirectory(file)).ShouldBe(BackupChainLayout.GetGroupKey(file));

        BackupChainLayout.TryParseDirectoryName("0f8fad5b-d9cb-469f-a165-70867728950e", out var parsed).ShouldBeTrue();
        parsed.ShouldBe(repository);

        foreach (string name in (string[])[string.Empty, "temp", "0F8FAD5B-D9CB-469F-A165-70867728950E", "0f8fad5bd9cb469fa16570867728950e",
            "00000000-0000-0000-0000-000000000000",])
        {
            BackupChainLayout.TryParseDirectoryName(name, out _).ShouldBeFalse(name);
        }
    }

    [TestMethod]
    [DataRow("chain.info", true)]
    [DataRow("backups/0000000042.manifest", true)]
    [DataRow("backups/0000000042.plan", true)]
    [DataRow("indeterminate/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3", false)]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/$main.jpg", false)]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/con@2.c#", false)]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/x.$main.jpg.alias", false)]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/x.\u00FC\U00010428", false)]
    public void Keys_OfAChain_AreRecognized(string key, bool isPutByACommit)
    {
        BackupChainLayout.IsKey(key).ShouldBeTrue();
        BackupChainLayout.IsCommitKey(key).ShouldBe(isPutByACommit);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("/")]
    [DataRow("/chain.info")]
    [DataRow("Chain.info")]
    [DataRow("chain.info/")]
    [DataRow("../chain.info")]
    [DataRow("fulcrumfs.info")]
    [DataRow("temp/chain.info")]
    [DataRow("backups")]
    [DataRow("backups/")]
    [DataRow("backups/0000000042.changes")]
    [DataRow("backups/0000000042.tmp")]
    [DataRow("backups/x/0000000042.plan")]
    [DataRow("indeterminate/")]
    [DataRow("indeterminate/x")]
    [DataRow("indeterminate/01936F5E-2B7C-7A41-9C3D-5E8F70A1B2C3")]
    [DataRow("indeterminate/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/x")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/..")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/x/y")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/x\\y")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/c:x")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/X")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/x.\u00DC")]
    [DataRow("files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/x.\U00010400")]
    [DataRow("files\\2b\\7c\\01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3\\x")]
    [DataRow("files/00/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/$main")]
    [DataRow("files/2b/7c/00000000-0000-0000-0000-000000000000/$main")]
    public void Keys_OfNoChain_AreNotRecognized(string text)
    {
        BackupChainLayout.IsKey(text).ShouldBeFalse();
        BackupChainLayout.IsCommitKey(text).ShouldBeFalse();
    }

    // Not data rows: an unpaired surrogate does not survive the way of a row to its test.
    [TestMethod]
    public void Keys_ThatAreNoWellFormedText_AreNotRecognized()
    {
        const string Group = "files/2b/7c/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3/";

        foreach (string name in (string[])["x.\uD801", "x.\uDC28", "x.\uD801y", "x.\uDC28\uD801"])
            BackupChainLayout.IsKey(Group + name).ShouldBeFalse();
    }

    [TestMethod]
    public void KeyOrder_IsThatOfTheBytes()
    {
        string[] keys =
        [
            string.Empty, "$", "-", ".", "/", "a", "a.", "a.\u00FC", "a.\uD7FF", "a.\uE000", "a.\uFF5A", "a.\uFFFF", "a.\U00010000", "a.\U00010001",
            "a.\U00010428", "a.\U0010FFFF", "a.\U0010FFFFb", "ab", "b",
        ];

        foreach (string x in keys)
        {
            foreach (string y in keys)
            {
                int expected = Math.Sign(Encoding.UTF8.GetBytes(x).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y)));

                Math.Sign(BackupKeyOrder.Compare(x, y)).ShouldBe(expected, $"'{x}' and '{y}'");
                Math.Sign(((IComparer<string>)BackupKeyOrder.Comparer).Compare(x, y)).ShouldBe(expected);
            }
        }
    }

    [TestMethod]
    [DataRow("thumb#crc32c.e3069283", "thumb", 0, 0xE3069283u)]
    [DataRow("thumb@2#crc32c.00000000", "thumb", 2, 0u)]
    [DataRow("a-b_c@2147483647#crc32c.ffffffff", "a-b_c", int.MaxValue, uint.MaxValue)]
    [DataRow("$main#crc32c.0000000a", null, 0, 10u)]
    public void ChecksumMarker_RoundTrip(string name, string? variantId, int generation, uint checksum)
    {
        BackupChecksumMarker.GetName(variantId, generation, checksum).ShouldBe(name);

        BackupChecksumMarker.TryParseName(name, out string? parsedVariantId, out int parsedGeneration, out uint parsedChecksum).ShouldBeTrue();
        parsedVariantId.ShouldBe(variantId);
        parsedGeneration.ShouldBe(generation);
        parsedChecksum.ShouldBe(checksum);

        // Whoever lists a group takes it for a name that means nothing.
        RepoGroupEntry.Parse(name).Kind.ShouldBe(RepoGroupEntryKind.Other);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("#crc32c.e3069283")]
    [DataRow("thumb.jpg")]
    [DataRow("thumb#crc32c.E3069283")]
    [DataRow("thumb#crc32c.e306928")]
    [DataRow("thumb#crc32c.e30692833")]
    [DataRow("thumb#crc32.e3069283")]
    [DataRow("thumb#CRC32C.e3069283")]
    [DataRow("Thumb#crc32c.e3069283")]
    [DataRow("thumb@0#crc32c.e3069283")]
    [DataRow("thumb@01#crc32c.e3069283")]
    [DataRow("thumb.jpg#crc32c.e3069283")]
    [DataRow("$main@1#crc32c.e3069283")]
    [DataRow("$deleted#crc32c.e3069283")]
    public void ChecksumMarker_NameThatIsNotOne_IsNotParsed(string name)
    {
        BackupChecksumMarker.TryParseName(name, out _, out _, out _).ShouldBeFalse();
    }

    [TestMethod]
    public void ChecksumMarker_OfWhatIsNoDataFile_HasNoName()
    {
        Should.Throw<ArgumentException>(() => BackupChecksumMarker.GetName(null, 1, 0));
        Should.Throw<ArgumentException>(() => BackupChecksumMarker.GetName("Thumb", 0, 0));
        Should.Throw<ArgumentException>(() => BackupChecksumMarker.GetName("$main", 0, 0));
        Should.Throw<ArgumentException>(() => BackupChecksumMarker.GetName("thumb", -1, 0));
    }

    private static string GetPath(IAbsolutePath path)
    {
        return path.PathDisplay[_baseDirectory.PathDisplay.Length..].Replace('\\', '/').Trim('/');
    }
}
