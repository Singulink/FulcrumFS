using Shouldly;
using Singulink.IO;

#pragma warning disable SA1118 // Parameter should not span multiple lines

namespace FulcrumFS.Videos;

// This file contains the tests directly related to container processing handling.

partial class Tests
{
    [TestMethod]
    public async Task TestUnwantedOutputFormatRemuxes()
    {
        // Tests that files in formats not matching ResultFormats are remuxed (not re-encoded) to a supported format.
        // Uses video2.mkv with MP4-only result format to verify streams are preserved but container changes.

        using var repoCtx = GetRepo(out var repo);

        await CheckProcessing(
            repo,
            VideoProcessingOptions.Preserve with
            {
                ForceValidateAllStreams = DefaultForceValidateAllStreams,
                ResultFormats = [MediaContainerFormat.MP4],
            },
            "video2.mkv",
            exceptionMessage: null,
            expectedChanges: (NewStreamCount: 2, StreamMapping:
            [
                (From: 0, To: 0, ExtensionToCheckWith: ".mp4", Equal: true), // Video stream
                (From: 1, To: 1, ExtensionToCheckWith: ".mp4", Equal: true), // Audio stream
            ]));
    }

    [TestMethod]
    public async Task TestWantedOutputFormatDoesntRemuxUnnecessarily()
    {
        // Tests that files already in an allowed ResultFormats container are not unnecessarily remuxed.

        using var repoCtx = GetRepo(out var repo);

        await CheckProcessing(
            repo,
            VideoProcessingOptions.Preserve with
            {
                ForceValidateAllStreams = DefaultForceValidateAllStreams,
                ResultFormats = [MediaContainerFormat.MP4, MediaContainerFormat.Mkv],
            },
            "video2.mkv",
            exceptionMessage: null,
            expectedChanges: null);
    }

    [TestMethod]
    public async Task TestForceProgressiveDownload()
    {
        // Tests that ForceProgressiveDownload correctly moves the moov atom before mdat for streaming compatibility.
        // Verifies the original file has moov after mdat, and the processed file has moov before mdat - this provides improved streaming performance, but does
        // not make it seekable.

        using var repoCtx = GetRepo(out var repo);

        var pipeline = new VideoProcessor(VideoProcessingOptions.Preserve with
        {
            ForceValidateAllStreams = DefaultForceValidateAllStreams,
            ForceProgressiveDownload = true,
        }).ToPipeline();

        await using var stream = _videoFilesDir.CombineFile("video1.mp4").OpenAsyncStream(access: FileAccess.Read, share: FileShare.Read);

        FileId fileId;

        await using var txn = await repo.BeginTransactionAsync();
        fileId = (await txn.AddAsync(stream, true, pipeline, TestContext.CancellationToken)).FileId;
        await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);

        var videoPath = (await repo.GetAsync(fileId)).Path;
        videoPath.Exists.ShouldBeTrue();

        // Check that the original file was not progressive download, and the new one is (note: the check is very basic & could be fooled by spurious moov/mdat
        // bytes, but is sufficient for this test's purposes).
        // Note: we could use ffprobe -v trace, but it seems to get frozen on Linux, so we just "parse" it ourselves.
        // Note: unless we get unlucky & end up with multiple instances of the moov/mdat bytes in the file (which we check for), this is more reliable than
        // ffprobe anyway, because it directly gives the exact position in the file, whereas ffprobe prints things more than once & makes it less trivial to get
        // the file offset out of its output.
        /*
            ---------------------------------------------------------------------------------------------------------------------------------------------------------
            WARNING: PLEASE DO NOT CHANGE THIS CODE WITHOUT THOROUGHLY TESTING IT ON LINUX IN CI AND LOCALLY - IGNORING THIS HAS WASTED A LOT OF TIME MORE THAN ONCE.
            ---------------------------------------------------------------------------------------------------------------------------------------------------------
        */
        byte[] originalFile = await File.ReadAllBytesAsync(_videoFilesDir.CombineFile("video1.mp4").PathExport, TestContext.CancellationToken);
        byte[] modifiedFile = await File.ReadAllBytesAsync(videoPath.PathExport, TestContext.CancellationToken);
        int idxMoovOriginal = originalFile.IndexOf("moov"u8);
        int idxMoovModified = modifiedFile.IndexOf("moov"u8);
        int idxMdatOriginal = originalFile.IndexOf("mdat"u8);
        int idxMdatModified = modifiedFile.IndexOf("mdat"u8);
        idxMoovOriginal.ShouldBeGreaterThanOrEqualTo(0);
        idxMoovModified.ShouldBeGreaterThanOrEqualTo(0);
        idxMdatOriginal.ShouldBeGreaterThanOrEqualTo(0);
        idxMdatModified.ShouldBeGreaterThanOrEqualTo(0);
        originalFile.LastIndexOf("moov"u8).ShouldBe(idxMoovOriginal);
        modifiedFile.LastIndexOf("moov"u8).ShouldBe(idxMoovModified);
        originalFile.LastIndexOf("mdat"u8).ShouldBe(idxMdatOriginal);
        modifiedFile.LastIndexOf("mdat"u8).ShouldBe(idxMdatModified);
        idxMoovOriginal.ShouldBeGreaterThan(idxMdatOriginal);
        idxMoovModified.ShouldBeLessThan(idxMdatModified);
    }

    [TestMethod]
    public async Task TestMP4FileWithMkvExtensionWithCopying()
    {
        // Tests handling of an MP4 file masquerading with .mkv extension when file is unchanged (direct copy).
        // The processor should reject the file because its content does not match the declared extension.

        using var repoCtx = GetRepo(out var repo);

        await CheckProcessing(
            repo,
            VideoProcessingOptions.Preserve with
            {
                ForceValidateAllStreams = DefaultForceValidateAllStreams,
            },
            "video1.mp4",
            exceptionMessage: "The video format is inconsistent with its file extension.",
            expectedChanges: null,
            addAsyncExtensionOverride: ".mkv");
    }

    [TestMethod]
    public async Task TestMP4FileWithMkvExtensionWithRemuxing()
    {
        // Tests handling of an MP4 file masquerading with .mkv extension when remuxing (via ForceProgressiveDownload).
        // The processor should reject the file because its content does not match the declared extension.

        using var repoCtx = GetRepo(out var repo);

        await CheckProcessing(
            repo,
            VideoProcessingOptions.Preserve with
            {
                ForceValidateAllStreams = DefaultForceValidateAllStreams,
                ForceProgressiveDownload = true,
            },
            "video1.mp4",
            exceptionMessage: "The video format is inconsistent with its file extension.",
            expectedChanges: null,
            addAsyncExtensionOverride: ".mkv");
    }

    [TestMethod]
    public async Task TestMP4FileWithMkvExtensionWithReencoding()
    {
        // Tests handling of an MP4 file masquerading with .mkv extension when re-encoding.
        // The processor should reject the file because its content does not match the declared extension.

        using var repoCtx = GetRepo(out var repo);

        await CheckProcessing(
            repo,
            VideoProcessingOptions.Preserve with
            {
                ForceValidateAllStreams = DefaultForceValidateAllStreams,
                VideoReencodeMode = StreamReencodeMode.Always,
                AudioReencodeMode = StreamReencodeMode.Always,
            },
            "video1.mp4",
            exceptionMessage: "The video format is inconsistent with its file extension.",
            expectedChanges: null,
            addAsyncExtensionOverride: ".mkv");
    }

    [TestMethod]
    public async Task TestQuickTimeFileWithMp4ExtensionWithAllSourceFormats()
    {
        // Tests that a QuickTime file (ftyp brand 'qt  ') with .mp4 extension is accepted by MP4Loose when the strict MP4 format listed before it refuses it.

        using var repoCtx = GetRepo(out var repo);

        await CheckProcessing(
            repo,
            VideoProcessingOptions.Preserve with
            {
                ForceValidateAllStreams = DefaultForceValidateAllStreams,
                SourceFormats = MediaContainerFormat.AllSourceFormats,
            },
            "video3.mov",
            exceptionMessage: null,
            expectedChanges: null,
            addAsyncExtensionOverride: ".mp4");
    }

    [TestMethod]
    public async Task TestQuickTimeFileWithMp4ExtensionWithStrictMP4Only()
    {
        // Tests that a QuickTime file (ftyp brand 'qt  ') with .mp4 extension is refused when strict MP4 is the only source format.

        using var repoCtx = GetRepo(out var repo);

        await CheckProcessing(
            repo,
            VideoProcessingOptions.Preserve with
            {
                ForceValidateAllStreams = DefaultForceValidateAllStreams,
                SourceFormats = [MediaContainerFormat.MP4],
            },
            "video3.mov",
            exceptionMessage: "The video format is inconsistent with its file extension.",
            expectedChanges: null,
            addAsyncExtensionOverride: ".mp4");
    }
}
