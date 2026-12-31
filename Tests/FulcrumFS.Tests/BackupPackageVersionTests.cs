using FulcrumFS.Backup;

namespace FulcrumFS;

// The check that a package has the version of the shared one, which the constructor of BackupTarget makes for the package of the target, and which
// FileRepoBackupServices and FileRepoBackup make for the package that works on the targets.
[PrefixTestClass]
public sealed class BackupPackageVersionTests
{
    // The commit after the plus sign is no part of the version: in a development tree only some of the projects may have been built again since the last one.
    [TestMethod]
    [DataRow("3.0.0", "3.0.0")]
    [DataRow("3.0.0+63dd503", "3.0.0+18ff8a7")]
    [DataRow("3.0.0-beta.2+63dd503", "3.0.0-beta.2")]
    public void SameVersion_IsAccepted(string version, string sharedVersion)
    {
        Should.NotThrow(() => BackupPackageVersion.ThrowIfDifferent("FulcrumFS.S3", version, "FulcrumFS", sharedVersion));
    }

    [TestMethod]
    [DataRow("3.0.1", "3.0.0")]
    [DataRow("3.0.0", "3.0.1")]
    [DataRow("3.0.0-beta.1", "3.0.0-beta.2")]
    [DataRow("3.0.0-beta.1+63dd503", "3.0.0+63dd503")]
    public void OtherVersion_IsRefused_WithBothVersionsAndWhatToDo(string version, string sharedVersion)
    {
        string message = Should.Throw<InvalidOperationException>(
            () => BackupPackageVersion.ThrowIfDifferent("FulcrumFS.S3", version, "FulcrumFS", sharedVersion)).Message;

        message.ShouldContain($"'FulcrumFS.S3' has the version {version.Split('+')[0]},");
        message.ShouldContain($"'FulcrumFS' has the version {sharedVersion.Split('+')[0]}.");
        message.ShouldContain("All FulcrumFS packages of an application must have the same version");
    }

    // The targets of the packages, and those of this project, which is built with the version of the packages.
    [TestMethod]
    public void Constructor_LooksAtTheAssemblyOfTheTarget()
    {
        foreach (var type in (Type[])[typeof(S3BackupTarget), typeof(FileSystemBackupTarget), typeof(FakeBackupTarget)])
            Should.NotThrow(() => BackupPackageVersion.ThrowIfDifferent(type.Assembly));

        _ = new FakeBackupTarget(0);

        // One with a version of its own.
        string message = Should.Throw<InvalidOperationException>(() => BackupPackageVersion.ThrowIfDifferent(typeof(Should).Assembly)).Message;
        message.ShouldContain("'Shouldly'");
    }
}
