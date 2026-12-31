using FulcrumFS.Journal;

namespace FulcrumFS;

// What a handler of the corruption event is told: each kind of damage in a group, and each damaged file of the journal by its path from the base
// directory of the repository.
[PrefixTestClass]
public sealed class RepoCorruptionInfoTests
{
    private static readonly DateTime Time = new(2026, 11, 11, 2, 0, 4, DateTimeKind.Utc);

    // Damage in a group

    [TestMethod]
    public void GroupDamage_DanglingAlias_IsADanglingAlias_OfItsFileAndVariant()
    {
        var file = FileId.CreateSequential();
        var damage = new RepoGroupDamage(
            RepoGroupDamageKind.DanglingAlias, file, "thumb", "thumb.gone.txt.alias", SourceVariantId: "gone", SourceExtension: ".txt");

        var info = damage.ToCorruptionInfo();

        (info.Kind, info.FileId, info.VariantId, info.JournalFilePath, info.Exception)
            .ShouldBe((RepoCorruptionKind.DanglingAlias, file, "thumb", null, null));
        info.Message.ShouldBe($"File ID '{file}' variant 'thumb' is an alias whose source (variant 'gone') was not found.");
    }

    [TestMethod]
    public void GroupDamage_MalformedAlias_IsAMalformedAlias_WithTheVariantThatItsNameGives()
    {
        var file = FileId.CreateSequential();
        var info = new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, file, "small", "small.x.alias").ToCorruptionInfo();

        (info.Kind, info.FileId, info.VariantId, info.JournalFilePath, info.Exception)
            .ShouldBe((RepoCorruptionKind.MalformedAlias, file, "small", null, null));
        info.Message.ShouldBe($"File ID '{file}' alias marker 'small.x.alias' is malformed; treating as nonexistent.");
    }

    [TestMethod]
    public void GroupDamage_MalformedAlias_WhoseNameGivesNoVariant_HasNone()
    {
        var file = FileId.CreateSequential();
        var info = new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, file, null, ".alias").ToCorruptionInfo();

        (info.Kind, info.FileId, info.VariantId).ShouldBe((RepoCorruptionKind.MalformedAlias, file, null));
    }

    [TestMethod]
    public void GroupDamage_DuplicateEntry_IsADuplicateVariantEntry_OfTheVariant_OrOfTheMainFile()
    {
        var file = FileId.CreateSequential();
        var variant = new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, file, "thumb", "thumb.$main.txt.alias", "thumb.txt").ToCorruptionInfo();
        var main = new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, file, null, "$main.jpg", "$main.txt").ToCorruptionInfo();

        (variant.Kind, variant.FileId, variant.VariantId, variant.JournalFilePath).ShouldBe((RepoCorruptionKind.DuplicateVariantEntry, file, "thumb", null));
        variant.Message.ShouldBe($"File ID '{file}' has multiple files mapping to variant 'thumb': 'thumb.$main.txt.alias', 'thumb.txt'.");

        (main.Kind, main.FileId, main.VariantId).ShouldBe((RepoCorruptionKind.DuplicateVariantEntry, file, null));
    }

    [TestMethod]
    public void Notice_OfDamageInAGroup_IsThatDamage()
    {
        var damage = new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, FileId.CreateSequential(), "small", "small.x.alias");
        var info = RepoOwnerNotice.ForDamagedGroup(damage).ToCorruptionInfo();

        (info.Kind, info.FileId, info.VariantId, info.Message).ShouldBe((RepoCorruptionKind.MalformedAlias, damage.FileId, "small", damage.Message));
    }

    // Damage in a file of the journal

    [TestMethod]
    public void Notice_OfADamagedSegmentOrCarry_NamesTheFile()
    {
        var segment = RepoOwnerNotice.ForDamagedJournalFile(JournalFileName.Segment(42)).ToCorruptionInfo();
        var carry = RepoOwnerNotice.ForDamagedJournalFile(JournalFileName.Carry(43)).ToCorruptionInfo();

        ShouldBeJournalFile(segment, "journal/0000000042.log");
        ShouldBeJournalFile(carry, "journal/0000000043.carry");
    }

    [TestMethod]
    public void Notice_OfADamagedLostFile_NamesTheFileInTheLostFolder()
    {
        JournalTransactionId.TryParse("4f9c2a7d31b8e605", out var transaction).ShouldBeTrue();
        var info = RepoOwnerNotice.ForDamagedLostFile(new JournalLostFileName(transaction, Time)).ToCorruptionInfo();

        ShouldBeJournalFile(info, "journal/lost/4f9c2a7d31b8e605.20261111T020004Z.lost");
        info.Message.ShouldContain("It is kept");

        info = RepoOwnerNotice.ForDamagedLostFile(new JournalLostFileName(transaction, Time), isDeleted: true).ToCorruptionInfo();

        ShouldBeJournalFile(info, "journal/lost/4f9c2a7d31b8e605.20261111T020004Z.lost");
        info.Message.ShouldContain("it is deleted");
        info.Message.ShouldNotContain("kept");
    }

    [TestMethod]
    public void Notice_OfADamagedWaitingFile_NamesTheFileInTheFolderOfItsDay()
    {
        var info = RepoOwnerNotice.ForDamagedWaitingFile(JournalWaitingFileName.ForRun(Time, 41)).ToCorruptionInfo();

        ShouldBeJournalFile(info, "journal/waiting/20261111/20261111T020004Z.0000000041.del");
    }

    [TestMethod]
    public void Notice_OfADamagedCleanupJournal_NamesTheFileInTheCleanupFolder_AndSaysWhereItIsSetAside()
    {
        var info = RepoOwnerNotice.ForDamagedCleanupJournal("0f1e2d3c.journal").ToCorruptionInfo();

        ShouldBeJournalFile(info, "cleanup/0f1e2d3c.journal");
        info.Message.ShouldContain("set aside, unchanged, in the directory 'upgrade-leftovers'");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Notice_OfAMissingDirectoryOfTheTargets_NamesTheDirectory_AndSaysWhatBecomesOfTheChains(bool areChainsKept)
    {
        var info = RepoOwnerNotice.ForMissingTargetsDirectory(areChainsKept).ToCorruptionInfo();

        (info.Kind, info.FileId, info.VariantId, info.JournalFilePath).ShouldBe((RepoCorruptionKind.MissingBackupState, null, null, "backup/targets"));
        info.Message.ShouldContain("'backup/targets'");
        info.Message.ShouldContain(areChainsKept ? "goes on with them" : "is not written to any more");
    }

    [TestMethod]
    public void Notice_ThatIsNotAboutDamage_IsNoCorruption()
    {
        var overdue = new RepoHousekeepingOverdueInfo(RepoHousekeepingOverdueReason.JournalTooLong, null, 20_000_000);

        Should.Throw<InvalidOperationException>(() => RepoOwnerNotice.ForHousekeepingOverdue(overdue).ToCorruptionInfo());
    }

    // The constructors, which repository implementations call

    [TestMethod]
    public void Constructor_ForAGroup_HasNoJournalFile()
    {
        var file = FileId.CreateSequential();
        var exception = new InvalidDataException("Detail.");
        var info = new RepoCorruptionInfo(RepoCorruptionKind.DuplicateVariantEntry, file, "thumb", "Message.", exception);

        (info.Kind, info.FileId, info.VariantId, info.JournalFilePath, info.Message, info.Exception)
            .ShouldBe((RepoCorruptionKind.DuplicateVariantEntry, file, "thumb", null, "Message.", exception));
    }

    [TestMethod]
    public void Constructor_ForAJournalFile_HasNoFileOrVariant()
    {
        var info = new RepoCorruptionInfo(RepoCorruptionKind.DamagedJournalFile, "journal/0000000001.log", "Message.");

        (info.Kind, info.FileId, info.VariantId, info.JournalFilePath, info.Message, info.Exception)
            .ShouldBe((RepoCorruptionKind.DamagedJournalFile, null, null, "journal/0000000001.log", "Message.", null));
    }

    [TestMethod]
    public void Constructors_RejectAKindThatIsNotDefined()
    {
        var kind = (RepoCorruptionKind)99;

        Should.Throw<ArgumentOutOfRangeException>(() => new RepoCorruptionInfo(kind, FileId.CreateSequential(), null, "Message."));
        Should.Throw<ArgumentOutOfRangeException>(() => new RepoCorruptionInfo(kind, "journal/0000000001.log", "Message."));
    }

    [TestMethod]
    public void Constructors_RejectAKindOfTheOtherConstructor()
    {
        // Damage in a file of the journal has a path and no file ID, and damage in a group a file ID and no path.
        Should.Throw<ArgumentException>(() => new RepoCorruptionInfo(RepoCorruptionKind.DamagedJournalFile, FileId.CreateSequential(), null, "Message."))
            .ParamName.ShouldBe("kind");

        Should.Throw<ArgumentException>(() => new RepoCorruptionInfo(RepoCorruptionKind.MissingBackupState, FileId.CreateSequential(), null, "Message."))
            .ParamName.ShouldBe("kind");

        foreach (var kind in Enum.GetValues<RepoCorruptionKind>().Except([RepoCorruptionKind.DamagedJournalFile, RepoCorruptionKind.MissingBackupState]))
            Should.Throw<ArgumentException>(() => new RepoCorruptionInfo(kind, "journal/0000000001.log", "Message.")).ParamName.ShouldBe("kind");
    }

    private static void ShouldBeJournalFile(RepoCorruptionInfo info, string path)
    {
        (info.Kind, info.FileId, info.VariantId, info.JournalFilePath, info.Exception)
            .ShouldBe((RepoCorruptionKind.DamagedJournalFile, null, null, path, null));
        info.Message.ShouldContain($"'{path}'");
    }
}
