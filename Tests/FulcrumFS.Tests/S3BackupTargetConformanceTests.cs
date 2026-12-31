namespace FulcrumFS;

// The S3-style target against a service in memory, which every run of the tests has.
[PrefixTestClass]
public sealed class S3BackupTargetConformanceTests : BackupTargetConformanceTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync() => new(new S3BackupTargetTestHost(new FakeS3Service()));
}

// And against a real one, which decides whether a service is supported. Inconclusive if there is none (see S3TestService).
[PrefixTestClass]
public sealed class S3BackupTargetServiceConformanceTests : BackupTargetConformanceTests
{
    private protected override async ValueTask<BackupTargetTestHost> CreateHostAsync() => new S3BackupTargetTestHost(await S3TestService.GetAsync());
}
