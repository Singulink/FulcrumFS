using FulcrumFS.Backup;

namespace FulcrumFS;

// Restores from the S3-style target against a service in memory. It gives the checksum of an object that was put whole, and none of one that was put in parts or
// that is read from an offset.
[PrefixTestClass]
public sealed class S3TargetRestoreWriterTests : RestoreWriterTests
{
    private protected override RestoreWriterTestHarness CreateHarness(BackupTargetContent content)
    {
        var host = new S3BackupTargetTestHost(new FakeS3Service());
        return new(host, hasChecksums: true, content) { MaxLengthWithChecksum = host.Settings.PartLength };
    }
}
