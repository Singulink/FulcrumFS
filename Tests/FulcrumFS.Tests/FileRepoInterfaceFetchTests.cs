using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The fetches of FileRepo through the interfaces hand out the local types, the explicit members of those types give the same objects as their
// public ones, every way of opening a file opens it with the options of its access pattern, and a fetched file reads its size once.
[PrefixTestClass]
public sealed class FileRepoInterfaceFetchTests
{
    private static readonly IAbsoluteFilePath _sampleFile = DirectoryPath.GetAppBase().CombineDirectory("SampleFiles").CombineFile("sample.jpg");

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task Group_ExplicitMembers_ReturnTheSameObjectsAsTheProperties()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);
        await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);
        IRepoFileGroup groupView = group;

        groupView.FileId.ShouldBe(group.FileId);
        groupView.MainFile.ShouldBeSameAs(group.MainFile);
        groupView.VariantFiles.ShouldBeSameAs(group.VariantFiles);
        groupView.DanglingAliases.ShouldBeSameAs(group.DanglingAliases);

        var main = group.MainFile;
        IRepoFile mainView = main;

        (mainView.FileId, mainView.VariantId, mainView.Extension).ShouldBe((main.FileId, main.VariantId, main.Extension));
    }

    [TestMethod]
    public async Task Fetches_ThroughTheInterfaces_ReturnTheLocalTypes()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        IReadOnlyFileRepo readOnlyView = repo;
        IFileRepo view = repo;

        var fileId = await AddSampleFileAsync(repo);
        await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);

        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var thumb = await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken);

        ShouldDescribeTheSameFile((await readOnlyView.GetAsync(fileId, TestContext.CancellationToken)).ShouldBeOfType<RepoFileInfo>(), main);
        ShouldDescribeTheSameFile((await readOnlyView.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken)).ShouldBeOfType<RepoFileInfo>(), thumb);

        var group = (await readOnlyView.GetGroupAsync(fileId, TestContext.CancellationToken)).ShouldBeOfType<RepoFileGroupInfo>();
        ShouldDescribeTheSameFile(group.MainFile, main);
        ShouldDescribeTheSameFile(group.VariantFiles.ShouldHaveSingleItem(), thumb);
        group.DanglingAliases.ShouldBeEmpty();

        await using (var stream = await readOnlyView.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken))
            stream.ShouldBeOfType<FileStream>().Name.ShouldBe(main.Path.PathExport);

        await using (var stream = await readOnlyView.OpenVariantAsync(fileId, "thumb", FileAccessPattern.Sequential, TestContext.CancellationToken))
            stream.ShouldBeOfType<FileStream>().Name.ShouldBe(thumb.Path.PathExport);

        var added = await view.AddVariantAsync(fileId, "small", VariantPipelines.RealData([4]), TestContext.CancellationToken);
        var addedSmall = added.ShouldBeAssignableTo<IReadOnlyList<RepoFileInfo>>().ShouldHaveSingleItem();
        ShouldDescribeTheSameFile(addedSmall, await repo.GetVariantAsync(fileId, "small", TestContext.CancellationToken));

        var gotOrAdded = await view.GetOrAddVariantAsync(fileId, "small", VariantPipelines.RealData([5]), TestContext.CancellationToken);
        ShouldDescribeTheSameFile(gotOrAdded.ShouldBeAssignableTo<IReadOnlyList<RepoFileInfo>>().ShouldHaveSingleItem(), addedSmall);

        var tried = await view.TryAddVariantAsync(fileId, "tiny", "small", VariantPipelines.Alias(), TestContext.CancellationToken);
        ShouldDescribeTheSameFile(
            tried.ShouldBeAssignableTo<IReadOnlyList<RepoFileInfo>>().ShouldHaveSingleItem(), await repo.GetVariantAsync(fileId, "tiny", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task OpenReadAsync_ReturnsTheStreamOfOpen_AndReportsFailuresThroughTheTask()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        RepoFileInfo info = await repo.GetAsync(fileId, TestContext.CancellationToken);
        IRepoFile file = info;

        await using (var stream = await file.OpenReadAsync(FileAccessPattern.Sequential, TestContext.CancellationToken))
        {
            var fileStream = stream.ShouldBeOfType<FileStream>();
            fileStream.Name.ShouldBe(info.Path.PathExport);
            fileStream.CanSeek.ShouldBeTrue();
            fileStream.CanWrite.ShouldBeFalse();

            // Opened with the sharing of Open, the file can be deleted while the stream is open.
            info.Path.Delete();
        }

        // Opening never throws from the call itself: a cancellation or a failure to open completes the returned task instead.
        using (var cts = new CancellationTokenSource())
        {
            await cts.CancelAsync();
            file.OpenReadAsync(FileAccessPattern.Sequential, cts.Token).IsCanceled.ShouldBeTrue();
        }

        var failed = file.OpenReadAsync(FileAccessPattern.Sequential, TestContext.CancellationToken);
        failed.IsFaulted.ShouldBeTrue();
        failed.Exception!.InnerException.ShouldBeAssignableTo<IOException>();
    }

    [TestMethod]
    [DataRow(FileAccessPattern.Sequential)]
    [DataRow(FileAccessPattern.Random)]
    public async Task Open_EveryWay_OpensTheFileWithTheOptionsOfTheAccessPattern(FileAccessPattern accessPattern)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        IReadOnlyFileRepo view = repo;

        var fileId = await AddSampleFileAsync(repo);
        await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);

        byte[] sample = await File.ReadAllBytesAsync(_sampleFile.PathExport, TestContext.CancellationToken);
        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var thumb = await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken);

        await using (var stream = main.Open(accessPattern))
            await ShouldBeOpenedForAsync(stream, accessPattern, sample);

        await using (var stream = await ((IRepoFile)main).OpenReadAsync(accessPattern, TestContext.CancellationToken))
            await ShouldBeOpenedForAsync(stream, accessPattern, sample);

        await using (var stream = await repo.OpenAsync(fileId, accessPattern, TestContext.CancellationToken))
            await ShouldBeOpenedForAsync(stream, accessPattern, sample);

        await using (var stream = await view.OpenAsync(fileId, accessPattern, TestContext.CancellationToken))
            await ShouldBeOpenedForAsync(stream, accessPattern, sample);

        await using (var stream = await repo.OpenVariantAsync(fileId, "thumb", accessPattern, TestContext.CancellationToken))
            await ShouldBeOpenedForAsync(stream, accessPattern, [1, 2, 3]);

        await using (var stream = await view.OpenVariantAsync(fileId, "thumb", accessPattern, TestContext.CancellationToken))
            await ShouldBeOpenedForAsync(stream, accessPattern, [1, 2, 3]);

        await using (var stream = await ((IRepoFile)thumb).OpenReadAsync(accessPattern, TestContext.CancellationToken))
            await ShouldBeOpenedForAsync(stream, accessPattern, [1, 2, 3]);
    }

    [TestMethod]
    public async Task Open_OfAFetchedFile_SharesItsDeletion_SoTheGroupCanBeTidiedWhileAStreamIsOpen()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);
        await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);

        await using (var stream = await repo.OpenVariantAsync(fileId, "thumb", FileAccessPattern.Sequential, TestContext.CancellationToken))
        {
            (await repo.DeleteVariantsAsync(fileId, ["thumb"], TestContext.CancellationToken)).ShouldBe(["thumb"]);

            // The retirement removed the data file under the open stream, which reads on.
            Entry(repo, fileId, "thumb.jpg").Exists.ShouldBeFalse();
            (await ReadAllAsync(stream, TestContext.CancellationToken)).ShouldBe([1, 2, 3]);
        }
    }

    [TestMethod]
    public async Task Length_IsReadOnce_SoItIsStillKnownAfterTheFileIsRemoved_WhileAFreshInstanceThrows()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);
        long sampleLength = _sampleFile.Length;

        // Two fetches of the same file: one reads the size before the file is removed, the other only after.
        var read = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var fresh = await repo.GetAsync(fileId, TestContext.CancellationToken);

        read.Length.ShouldBe(sampleLength);

        await using (var stream = await ((IRepoFile)read).OpenReadAsync(FileAccessPattern.Random, TestContext.CancellationToken))
            stream.Length.ShouldBe(read.Length);

        read.Path.Delete();

        // The size is kept once read; Path is the live view of the file on disk.
        read.Length.ShouldBe(sampleLength);
        Should.Throw<Exception>(() => read.Path.Length).ShouldBeAssignableTo<IOException>();
        Should.Throw<Exception>(() => fresh.Length).ShouldBeAssignableTo<IOException>();
    }

    [TestMethod]
    public async Task GetLengthAsync_ReadsTheSizeOnce_SoItIsStillKnownAfterTheFileIsRemoved()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);
        long sampleLength = _sampleFile.Length;

        // Two fetches of the same file: one asks for its size before the file is removed, the other only after.
        IRepoFile cached = await repo.GetAsync(fileId, TestContext.CancellationToken);
        RepoFileInfo fresh = await repo.GetAsync(fileId, TestContext.CancellationToken);

        (await cached.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(sampleLength);

        fresh.Path.Delete();

        // The second call answers from the instance without touching the file system, which no longer has the file; so does the local Length.
        (await cached.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(sampleLength);
        ((RepoFileInfo)cached).Length.ShouldBe(sampleLength);

        // The instance that never read the size has to read it now and fails. Like opening, the failure completes the returned task instead of being thrown.
        var failed = ((IRepoFile)fresh).GetLengthAsync(TestContext.CancellationToken).AsTask();
        failed.IsFaulted.ShouldBeTrue();
        failed.Exception!.InnerException.ShouldBeAssignableTo<IOException>();
        Should.Throw<Exception>(() => fresh.Length).ShouldBeAssignableTo<IOException>();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        cached.GetLengthAsync(cts.Token).AsTask().IsCanceled.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Open_WithAnUndefinedAccessPattern_Throws()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);
        var info = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var undefined = (FileAccessPattern)2;

        Should.Throw<ArgumentOutOfRangeException>(() => info.Open(undefined)).ParamName.ShouldBe("accessPattern");
        (await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await repo.OpenAsync(fileId, undefined, TestContext.CancellationToken)))
            .ParamName.ShouldBe("accessPattern");
        (await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await ((IReadOnlyFileRepo)repo).OpenAsync(fileId, undefined, TestContext.CancellationToken))).ParamName.ShouldBe("accessPattern");

        var failed = ((IRepoFile)info).OpenReadAsync(undefined, TestContext.CancellationToken);
        failed.IsFaulted.ShouldBeTrue();
        failed.Exception!.InnerException.ShouldBeOfType<ArgumentOutOfRangeException>();
    }

    // The info types have reference equality, so a fetch through an interface is checked against the public fetch by what both instances describe.
    private static void ShouldDescribeTheSameFile(RepoFileInfo actual, RepoFileInfo expected)
    {
        (actual.FileId, actual.VariantId, actual.Path).ShouldBe((expected.FileId, expected.VariantId, expected.Path));
    }

    private async Task<FileId> AddSampleFileAsync(FileRepo repo)
    {
        byte[] content = await File.ReadAllBytesAsync(_sampleFile.PathExport, TestContext.CancellationToken);
        return (await AddFileAsync(repo, content, ".jpg", cancellationToken: TestContext.CancellationToken)).FileId;
    }

    // Only Windows makes the option observable, and only one of the two: it reports FileOptions.SequentialScan in the mode of the handle but not
    // FileOptions.RandomAccess, so a stream opened for random access is recognized by the missing sequential flag. Linux and macOS turn both options
    // into posix_fadvise advice, which cannot be read back, so there the check is that the stream is asynchronous, seekable and reads the content.
    private async Task ShouldBeOpenedForAsync(Stream stream, FileAccessPattern accessPattern, byte[] content)
    {
        var fileStream = stream.ShouldBeOfType<FileStream>();
        (fileStream.IsAsync, fileStream.CanSeek).ShouldBe((true, true));

        if (OperatingSystem.IsWindows())
            WindowsFileMode.IsSequentialOnly(fileStream.SafeFileHandle).ShouldBe(accessPattern is FileAccessPattern.Sequential);

        (await ReadAllAsync(fileStream, TestContext.CancellationToken)).ShouldBe(content);
    }

    private static class WindowsFileMode
    {
        // The FileModeInformation class of NtQueryInformationFile, and the FILE_SEQUENTIAL_ONLY flag that FileOptions.SequentialScan sets in the mode.
        private const int FileModeInformation = 16;
        private const uint FileSequentialOnly = 0x4;

        public static bool IsSequentialOnly(SafeFileHandle handle)
        {
            NtQueryInformationFile(handle, out _, out uint mode, sizeof(uint), FileModeInformation).ShouldBe(0);
            return (mode & FileSequentialOnly) is not 0;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationFile(
            SafeFileHandle fileHandle,
            out IoStatusBlock ioStatusBlock,
            out uint fileInformation,
            uint length,
            int fileInformationClass);

        // IO_STATUS_BLOCK holds two pointer-sized values, which the check does not need.
        [StructLayout(LayoutKind.Sequential, Size = 16)]
        private struct IoStatusBlock;
    }
}
