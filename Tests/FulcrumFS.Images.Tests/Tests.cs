using System.Buffers.Binary;
using System.IO.Compression;
using PrefixClassName.MsTest;
using Shouldly;
using Singulink.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;

namespace FulcrumFS.Images;

[PrefixTestClass]
public sealed class Tests
{
    public required TestContext TestContext { get; set; }

    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly IAbsoluteFilePath _imageFile = _appDir.CombineDirectory("Images").CombineFile("test-1024x768.jpg");
    private static readonly IAbsoluteDirectoryPath _repoDir = _appDir.CombineDirectory("RepoRoot");

    // Deleted files are removed at commit, as the delete mode Immediate removed them before. Housekeeping is manual so that no run changes what a test
    // finds on disk, and the floor of free space is off so that no test depends on how full the volume is.
    private static readonly FileRepo _repo = new(_repoDir, RepoFormatVersion.Latest, DeletedFileRemoval.AtCommit, options => {
        options.Housekeeping = HousekeepingSchedule.Manual;
        options.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(60);
        options.MinimumFreeSpace = 0;
    });

    [ClassInitialize]
    public static async Task ResetRepository(TestContext context)
    {
        if (_repoDir.Exists)
            _repoDir.Delete(true);

        await _repo.EnsureCreatedAsync(context.CancellationToken);
    }

    [ClassCleanup]
    public static async Task DisposeRepository() => await _repo.DisposeAsync();

    [TestMethod]
    public async Task SourceValidation()
    {
        var pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Jpeg)],
            SourceValidation = new() {
                MaxPixels = 500 * 500,
            },
        }).ToPipeline();

        await using var stream = _imageFile.OpenAsyncStream();

        var ex = await Should.ThrowAsync<FileProcessingException>(async () => {
            await using var txn = await _repo.BeginTransactionAsync();
            await txn.AddAsync(stream, true, pipeline, TestContext.CancellationToken);
        });

        ex.Message.ShouldBe("The image is too large.");

        pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Jpeg)],
            SourceValidation = new() {
                MaxWidth = 500,
                MaxHeight = 500,
            },
        }).ToPipeline();

        stream.Position = 0;

        ex = await Should.ThrowAsync<FileProcessingException>(async () => {
            await using var tx = await _repo.BeginTransactionAsync();
            await tx.AddAsync(stream, true, pipeline, TestContext.CancellationToken);
        });

        ex.Message.ShouldBe("The image is too large. Maximum size is 500x500.");
    }

    [TestMethod]
    [DataRow(65536, 65536)] // 2^32 pixels, which is 0 when counted in an int.
    [DataRow(46341, 46341)] // Just over int.MaxValue pixels, which is negative when counted in an int.
    public async Task SourceValidation_PixelCountBeyondIntRange_IsTooLarge(int width, int height)
    {
        var pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Png)],
            SourceValidation = new() {
                MaxPixels = 100_000_000,
            },
        }).ToPipeline();

        // Validation reads the size from the header and runs before anything is decoded, so a PNG with only a header is enough.
        await using var stream = new MemoryStream(CreatePngHeaderOnly(width, height));

        var ex = await Should.ThrowAsync<FileProcessingException>(async () => {
            await using var txn = await _repo.BeginTransactionAsync();
            await txn.AddAsync(stream, ".png", true, pipeline, TestContext.CancellationToken);
        });

        ex.Message.ShouldBe("The image is too large.");
    }

    [TestMethod]
    public async Task MaxDecodedSize_SingleFrame_CountsPixelsAsDecoded()
    {
        const int Size = 16;

        (string Name, string Extension, byte[] Source, int BytesPerPixel)[] cases = [
            ("PNG, 1 bit grayscale", ".png", CreatePng(Size, PngColorType.Grayscale, 1), 1),
            ("PNG, 8 bit grayscale", ".png", CreatePng(Size, PngColorType.Grayscale, 8), 1),
            ("PNG, 8 bit grayscale, transparent color", ".png", CreatePng(Size, PngColorType.Grayscale, 8, transparentColor: true), 2),
            ("PNG, 16 bit grayscale", ".png", CreatePng(Size, PngColorType.Grayscale, 16), 2),
            ("PNG, 16 bit grayscale, transparent color", ".png", CreatePng(Size, PngColorType.Grayscale, 16, transparentColor: true), 4),
            ("PNG, 8 bit grayscale and alpha", ".png", CreatePng(Size, PngColorType.GrayscaleWithAlpha, 8), 2),
            ("PNG, 16 bit grayscale and alpha", ".png", CreatePng(Size, PngColorType.GrayscaleWithAlpha, 16), 4),
            ("PNG, 1 bit palette", ".png", CreatePng(Size, PngColorType.Palette, 1), 4),
            ("PNG, 8 bit palette", ".png", CreatePng(Size, PngColorType.Palette, 8), 4),
            ("PNG, 8 bit RGB", ".png", CreatePng(Size, PngColorType.Rgb, 8), 3),
            ("PNG, 8 bit RGB, transparent color", ".png", CreatePng(Size, PngColorType.Rgb, 8, transparentColor: true), 4),
            ("PNG, 16 bit RGB", ".png", CreatePng(Size, PngColorType.Rgb, 16), 6),
            ("PNG, 16 bit RGB, transparent color", ".png", CreatePng(Size, PngColorType.Rgb, 16, transparentColor: true), 8),
            ("PNG, 8 bit RGB and alpha", ".png", CreatePng(Size, PngColorType.RgbWithAlpha, 8), 4),
            ("PNG, 16 bit RGB and alpha", ".png", CreatePng(Size, PngColorType.RgbWithAlpha, 16), 8),
            ("JPEG, color", ".jpg", Encode(new JpegEncoder { ColorType = JpegColorType.YCbCrRatio420 }), 3),
            ("JPEG, grayscale", ".jpg", Encode(new JpegEncoder { ColorType = JpegColorType.Luminance }), 3),
            ("JPEG, CMYK", ".jpg", Encode(new JpegEncoder { ColorType = JpegColorType.Cmyk }), 3),
            ("BMP, 1 bit", ".bmp", Encode(new BmpEncoder { BitsPerPixel = BmpBitsPerPixel.Bit1 }), 4),
            ("BMP, 24 bit", ".bmp", Encode(new BmpEncoder { BitsPerPixel = BmpBitsPerPixel.Bit24 }), 4),
            ("BMP, 32 bit", ".bmp", Encode(new BmpEncoder { BitsPerPixel = BmpBitsPerPixel.Bit32 }), 4),
        ];

        foreach (var (name, extension, source, bytesPerPixel) in cases)
        {
            // The expected number is the one that the decoder uses, so an update of ImageSharp that changes it shows here.
            using (var decoded = Image.Load(source))
                decoded.PixelType.BitsPerPixel.ShouldBe(bytesPerPixel * 8, name);

            int decodedSize = Size * Size * bytesPerPixel;

            using (await ProcessAsync(source, extension, LimitDecodedSize(decodedSize))) { }

            await ShouldBeRefusedAsync(source, extension, LimitDecodedSize(decodedSize - 1), name);
        }

        static byte[] Encode(IImageEncoder encoder)
        {
            using var image = new Image<Rgba32>(Size, Size);
            var stream = new MemoryStream();
            image.Save(stream, encoder);
            return stream.ToArray();
        }
    }

    [TestMethod]
    public async Task MaxDecodedSize_Animation_CountsEveryFrame()
    {
        const int Frames = 10;
        const int FrameSize = 16 * 16 * 4;

        byte[] source = CreateAnimatedPng(16, Frames);
        Image.Identify(source).FrameCount.ShouldBe(Frames);

        using (var decoded = Image.Load(source))
            decoded.PixelType.BitsPerPixel.ShouldBe(4 * 8);

        using (var result = await ProcessAsync(source, ".png", LimitDecodedSize(FrameSize * Frames)))
            result.Frames.Count.ShouldBe(Frames);

        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize((FrameSize * Frames) - 1));

        // One more frame than fits.
        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize(FrameSize * (Frames - 1)));

        // A single frame with as many pixels as all the frames together is held to the same limit.
        byte[] singleFrame = CreatePng(160, PngColorType.Rgb, 8);

        using (await ProcessAsync(singleFrame, ".png", LimitDecodedSize(160 * 160 * 3))) { }

        await ShouldBeRefusedAsync(singleFrame, ".png", LimitDecodedSize(FrameSize * Frames));
    }

    [TestMethod]
    [DataRow(1000, 1000, 1000 * 1000 * 3)]
    [DataRow(65535, 65535, int.MaxValue)]
    [DataRow(int.MaxValue, int.MaxValue, long.MaxValue)] // The size of a frame is out of the range of a long.
    public async Task MaxDecodedSize_TooLarge_IsRefusedBeforeDecoding(int width, int height, long limit)
    {
        // The image data of these files is invalid, which fails with another exception if the decoder gets to it.
        byte[] source = CreatePngFromChunks(width, height, png => {
            WriteFrameControlChunk(png, width, height);
            WriteChunk(png, "IDAT"u8, [0, 0]);
            WriteFrameControlChunk(png, width, height);
            WriteChunk(png, "fdAT"u8, [0, 0, 0, 0]);
        });

        Image.Identify(source).FrameCount.ShouldBe(2);
        Should.Throw<Exception>(() => Image.Load(source)).ShouldNotBeOfType<FileProcessingException>();

        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize(limit));
    }

    [TestMethod]
    public async Task MaxDecodedSize_FramesThatAreNotKept_DoNotCount()
    {
        const int FrameSize = 16 * 16 * 4;
        byte[] source = CreateAnimatedPng(16, 100);

        // MaxFrames is the smaller limit, or both are the same.
        using (var result = await ProcessAsync(source, ".png", LimitDecodedSize(FrameSize) with { MaxFrames = 1 }))
            result.Frames.Count.ShouldBe(1);

        using (var result = await ProcessAsync(source, ".png", LimitDecodedSize(FrameSize * 50) with { MaxFrames = 5 }))
            result.Frames.Count.ShouldBe(5);

        using (var result = await ProcessAsync(source, ".png", LimitDecodedSize(FrameSize * 5) with { MaxFrames = 5 }))
            result.Frames.Count.ShouldBe(5);

        // MaxDecodedSize is the smaller limit.
        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize(FrameSize * 4) with { MaxFrames = 5 });

        // A result format with a single frame only keeps the first.
        var toJpeg = LimitDecodedSize(FrameSize) with { Formats = [new(ImageFormat.Png, ImageFormat.Jpeg)] };

        using (var result = await ProcessAsync(source, ".png", toJpeg))
            result.Frames.Count.ShouldBe(1);

        await ShouldBeRefusedAsync(source, ".png", toJpeg with { SourceValidation = new() { MaxDecodedSize = FrameSize - 1 } });
    }

    [TestMethod]
    [DataRow(PngColorType.RgbWithAlpha, PngBitDepth.Bit8, PngInterlaceMode.None, FrameDisposalMode.RestoreToPrevious, 4)]
    [DataRow(PngColorType.RgbWithAlpha, PngBitDepth.Bit16, PngInterlaceMode.Adam7, FrameDisposalMode.RestoreToBackground, 8)]
    [DataRow(PngColorType.Rgb, PngBitDepth.Bit8, PngInterlaceMode.Adam7, FrameDisposalMode.DoNotDispose, 3)]
    [DataRow(PngColorType.Palette, PngBitDepth.Bit8, PngInterlaceMode.None, FrameDisposalMode.RestoreToPrevious, 4)]
    public async Task MaxDecodedSize_LargeAnimationAtTheLimit_IsNotRefused(
        PngColorType colorType,
        PngBitDepth bitDepth,
        PngInterlaceMode interlaceMode,
        FrameDisposalMode disposalMode,
        int bytesPerPixel)
    {
        // The frames are large beside the working memory that the decode is allowed, so a decode that needed a frame more than the limit on its memory
        // accounts for (to restore a previous frame or to blend one, for example) would be refused here.
        const int Size = 512;
        const int Frames = 8;

        using var image = new Image<Rgba64>(Size, Size, new Rgba64(ushort.MaxValue, 0, 0, ushort.MaxValue));

        for (int i = 1; i < Frames; i++)
            image.Frames.CreateFrame(new Rgba64((ushort)(i * 8000), ushort.MaxValue, 0, (ushort)(ushort.MaxValue / 2)));

        foreach (var frame in image.Frames)
        {
            var frameMetadata = frame.Metadata.GetPngMetadata();
            frameMetadata.DisposalMode = disposalMode;
            frameMetadata.BlendMode = FrameBlendMode.Over;
        }

        var stream = new MemoryStream();
        image.SaveAsPng(stream, new PngEncoder { ColorType = colorType, BitDepth = bitDepth, InterlaceMethod = interlaceMode });
        byte[] source = stream.ToArray();

        Image.Identify(source).FrameCount.ShouldBe(Frames);
        source.Length.ShouldBeLessThan(Size * Size * bytesPerPixel / 4);

        long decodedSize = (long)Size * Size * bytesPerPixel * Frames;

        using (var decoded = Image.Load(source))
            ((long)decoded.Width * decoded.Height * (decoded.PixelType.BitsPerPixel / 8) * decoded.Frames.Count).ShouldBe(decodedSize);

        using (var result = await ProcessAsync(source, ".png", LimitDecodedSize(decodedSize)))
            result.Frames.Count.ShouldBe(Frames);

        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize(decodedSize - 1));
    }

    [TestMethod]
    public async Task MaxFrames_WithAPreferredReorientation_StillRemovesFrames()
    {
        // The reorientation is not a required change with PreferNormal, and it must not make the processor forget that frames were removed, which is one:
        // the source would then be kept as it is, with all its frames.
        using var image = new Image<Rgba32>(16, 8);
        image.Frames.CreateFrame(new Rgba32(1, 0, 0));
        image.Frames.CreateFrame(new Rgba32(2, 0, 0));

        var exifProfile = new ExifProfile();
        exifProfile.SetValue(ExifTag.Orientation, (ushort)6);
        image.Metadata.ExifProfile = exifProfile;

        var stream = new MemoryStream();
        image.SaveAsPng(stream);

        var options = ImageProcessingOptions.Preserve with {
            MaxFrames = 1,
            ReorientMode = ImageReorientMode.PreferNormal,
            ReencodeMode = ImageReencodeMode.AvoidReencoding,
        };

        using var result = await ProcessAsync(stream.ToArray(), ".png", options);
        result.Frames.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task MaxDecodedSize_FramesHiddenFromTheHeader_AreRefusedByTheDecode()
    {
        const int FrameSize = 16 * 16 * 3;

        // 1 frame that is reported and 50 that are not.
        byte[] source = CreatePngWithHiddenFrames(16, 50, frameControl: true);
        Image.Identify(source).FrameCount.ShouldBe(1);

        using (var decoded = Image.Load(source))
            decoded.Frames.Count.ShouldBe(51);

        using (var result = await ProcessAsync(source, ".png", LimitDecodedSize(FrameSize * 51)))
            result.Frames.Count.ShouldBe(51);

        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize(FrameSize * 50));
        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize(FrameSize));

        using (var result = await ProcessAsync(source, ".png", LimitDecodedSize(FrameSize) with { MaxFrames = 1 }))
            result.Frames.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task MaxDecodedSize_FramesThatTheDecoderDoesNotCount_AreRefusedByTheDecode()
    {
        const int FrameSize = 64 * 64 * 3;

        // Without a frame control chunk of their own, the frames are loaded whatever limit the decoder is given.
        byte[] source = CreatePngWithHiddenFrames(64, 50, frameControl: false);
        Image.Identify(source).FrameCount.ShouldBe(1);

        using (var decoded = Image.Load(new DecoderOptions { MaxFrames = 1 }, source))
            decoded.Frames.Count.ShouldBe(51);

        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize(FrameSize));

        // Only one frame is kept, but the others do not fit either and the decoder cannot be told to leave them out.
        await ShouldBeRefusedAsync(source, ".png", LimitDecodedSize(FrameSize) with { MaxFrames = 1 });

        using (var result = await ProcessAsync(source, ".png", LimitDecodedSize(FrameSize * 51) with { MaxFrames = 1 }))
            result.Frames.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task MaxDecodedSize_DoesNotLimitProcessing()
    {
        // The source is exactly at the limit, and the resize holds the source and a result of almost the same size.
        using var result = await ProcessAsync(CreateAnimatedPng(64, 100), ".png", LimitDecodedSize(64 * 64 * 4 * 100) with {
            Resize = new(ImageResizeMode.FitDown, 63, 63),
        });

        result.Size.ShouldBe(new Size(63, 63));
        result.Frames.Count.ShouldBe(100);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(256 * 256 * 3 * 3)] // Exactly the frames that are kept, so the ones that the decoder loads besides them do not fit.
    public async Task MaxFrames_DefaultImageOutsideAnimation_KeepsMaxFrames(int? maxDecodedSize)
    {
        // The decoder does not count the default image of an animation that does not include it, so it loads one more frame than it is asked for.
        byte[] frameData = CreateFrameData(256, bitsPerPixel: 24);

        byte[] source = CreatePngFromChunks(256, 256, png => {
            WriteChunk(png, "IDAT"u8, frameData);

            for (int i = 0; i < 9; i++)
            {
                WriteFrameControlChunk(png, 256, 256);
                WriteChunk(png, "fdAT"u8, [0, 0, 0, 0, .. frameData]);
            }
        });

        using (var decoded = Image.Load(new DecoderOptions { MaxFrames = 3 }, source))
            decoded.Frames.Count.ShouldBe(4);

        var options = ImageProcessingOptions.Preserve with {
            ReencodeMode = ImageReencodeMode.Always,
            SourceValidation = new() { MaxDecodedSize = maxDecodedSize },
        };

        using (var result = await ProcessAsync(source, ".png", options with { MaxFrames = 3 }))
            result.Frames.Count.ShouldBe(3);

        using (var result = await ProcessAsync(source, ".png", options with { MaxFrames = 1 }))
            result.Frames.Count.ShouldBe(1);
    }

    [TestMethod]
    [DataRow(3000, true)] // A 27 MB source, so the result is expected to be larger than the 20 MB kept in memory.
    [DataRow(1000, false)]
    public async Task Result_IsEncodedToWorkFileOnlyWhenLarge(int size, bool expectWorkFile)
    {
        using var sourceImage = CreatePatternImage(size, size);
        var processor = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Bmp)],
            ReencodeMode = ImageReencodeMode.Always,
        });

        var workDir = _appDir.CombineDirectory("Work").CombineDirectory(Guid.NewGuid().ToString("N"));
        var source = new MemoryStream();
        sourceImage.SaveAsBmp(source, new BmpEncoder { BitsPerPixel = BmpBitsPerPixel.Bit24 });
        source.Position = 0;

        await using var context = new FileProcessingContext(
            FileId.CreateSecure(), null, workDir, source, ".bmp", leaveOpen: false, TestContext.CancellationToken);
        await processor.ToPipeline().ExecuteAsync(context, progressCallback: null, knownRepoFileSource: false, isMainPipeline: true);

        var result = await context.GetSourceAsSeekableStreamAsync(preferInMemory: false, maxInMemoryCopySize: 0);
        (result is FileStream).ShouldBe(expectWorkFile);

        using var resultImage = Image.Load<Rgb24>(result);
        ShouldHaveSamePixels(resultImage, sourceImage);
    }

    [TestMethod]
    public async Task LargeResult_StoredAsFileAndVariant()
    {
        // The main file (from a 27 MB source) and the variant (from the 36 MB main file) are both encoded to work files.
        using var sourceImage = CreatePatternImage(3000, 3000);
        using var source = new MemoryStream();
        sourceImage.SaveAsBmp(source, new BmpEncoder { BitsPerPixel = BmpBitsPerPixel.Bit24 });
        source.Position = 0;

        var pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Bmp)],
            ReencodeMode = ImageReencodeMode.Always,
        }).ToPipeline();

        FileId fileId;

        await using (var txn = await _repo.BeginTransactionAsync())
        {
            fileId = (await txn.AddAsync(source, ".bmp", true, pipeline, TestContext.CancellationToken)).FileId;
            await _repo.AddVariantAsync(fileId, "copy", pipeline, TestContext.CancellationToken);
            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        using (var image = Image.Load<Rgb24>((await _repo.GetAsync(fileId)).Path.PathExport))
            ShouldHaveSamePixels(image, sourceImage);

        using (var variant = Image.Load<Rgb24>((await _repo.GetVariantAsync(fileId, "copy")).Path.PathExport))
            ShouldHaveSamePixels(variant, sourceImage);
    }

    [TestMethod]
    public async Task CreateAndDelete()
    {
        await using var stream = _imageFile.OpenStream();

        FileId fileId;

        await using (var txn = await _repo.BeginTransactionAsync())
        {
            var added = await txn.AddAsync(stream, leaveOpen: false, new ImageProcessor(ImageProcessingOptions.Preserve).ToPipeline(), TestContext.CancellationToken);
            fileId = added.FileId;

            await _repo.AddVariantAsync(added.FileId, "thumbnail", new ImageProcessor(ImageProcessingOptions.Preserve with {
                Resize = new(ImageResizeMode.FitDown, 100, 100),
            }).ToPipeline(), TestContext.CancellationToken);

            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        var imagePath = (await _repo.GetAsync(fileId)).Path;
        imagePath.Exists.ShouldBeTrue();

        var thumbnailPath = (await _repo.GetVariantAsync(fileId, "thumbnail")).Path;
        imagePath.Exists.ShouldBeTrue();

        await using (var txn = await _repo.BeginTransactionAsync())
        {
            await txn.DeleteAsync(fileId, TestContext.CancellationToken);
            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        imagePath.Exists.ShouldBeFalse();
        thumbnailPath.Exists.ShouldBeFalse();

        imagePath.ParentDirectory.Exists.ShouldBeFalse();
        imagePath.ParentDirectory.ParentDirectory!.Exists.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Quality()
    {
        FileId fileId;

        await using (var txn = await _repo.BeginTransactionAsync())
        {
            await using (var stream = _imageFile.OpenAsyncStream())
            {
                var added = await txn.AddAsync(stream, true, GetPipeline(ImageQuality.Highest), TestContext.CancellationToken);
                fileId = added.FileId;
            }

            await _repo.AddVariantAsync(fileId, "high", GetPipeline(ImageQuality.High), TestContext.CancellationToken);
            await _repo.AddVariantAsync(fileId, "medium", GetPipeline(ImageQuality.Medium), TestContext.CancellationToken);
            await _repo.AddVariantAsync(fileId, "low", GetPipeline(ImageQuality.Low), TestContext.CancellationToken);

            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        var highest = (await _repo.GetAsync(fileId)).Path;
        var high = (await _repo.GetVariantAsync(fileId, "high")).Path;
        var medium = (await _repo.GetVariantAsync(fileId, "medium")).Path;
        var low = (await _repo.GetVariantAsync(fileId, "low")).Path;

        highest.Length.ShouldBeGreaterThan(high.Length);
        high.Length.ShouldBeGreaterThan(medium.Length);
        medium.Length.ShouldBeGreaterThan(low.Length);

        static FileProcessingPipeline GetPipeline(ImageQuality quality) => new ImageProcessor(new() {
            Formats = [new(ImageFormat.Jpeg)],
            Resize = new(ImageResizeMode.FitDown, 300, 300),
            Quality = quality,
        }).ToPipeline();
    }

    [TestMethod]
    public async Task NoUpsizing()
    {
        await using var stream = _imageFile.OpenAsyncStream();

        FileId fileId;

        await using (var txn = await _repo.BeginTransactionAsync())
        {
            var added = await txn.AddAsync(stream, leaveOpen: false, new ImageProcessor(ImageProcessingOptions.Preserve).ToPipeline());
            fileId = added.FileId;

            await _repo.AddVariantAsync(fileId, "max", new ImageProcessor(ImageProcessingOptions.Preserve with {
                Resize = new(ImageResizeMode.FitDown, 2000, 2000),
            }).ToPipeline(), TestContext.CancellationToken);

            await _repo.AddVariantAsync(fileId, "crop", new ImageProcessor(ImageProcessingOptions.Preserve with {
                Resize = new(ImageResizeMode.CropDown, 2000, 2000),
            }).ToPipeline(), TestContext.CancellationToken);

            await _repo.AddVariantAsync(fileId, "pad1", new ImageProcessor(ImageProcessingOptions.Preserve with {
                Resize = new(ImageResizeMode.PadDown, 800, 800),
                BackgroundColor = ImageBackgroundColor.FromRgb(0, 255, 0, true),
            }).ToPipeline(), TestContext.CancellationToken);

            await _repo.AddVariantAsync(fileId, "pad2", new ImageProcessor(ImageProcessingOptions.Preserve with {
                Resize = new(ImageResizeMode.PadDown, 2000, 2000) {
                    PadColor = ImageBackgroundColor.FromRgb(255, 0, 0, true),
                },
            }).ToPipeline(), TestContext.CancellationToken);

            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        using (var image = Image.Load((await _repo.GetAsync(fileId)).Path.PathExport))
        {
            image.Width.ShouldBe(1024);
            image.Height.ShouldBe(768);
        }

        using (var max = Image.Load((await _repo.GetVariantAsync(fileId, "max")).Path.PathExport))
        {
            max.Width.ShouldBe(1024);
            max.Height.ShouldBe(768);
        }

        using (var crop = Image.Load((await _repo.GetVariantAsync(fileId, "crop")).Path.PathExport))
        {
            crop.Width.ShouldBe(768);
            crop.Height.ShouldBe(768);
        }

        using (var pad1 = Image.Load((await _repo.GetVariantAsync(fileId, "pad1")).Path.PathExport))
        {
            pad1.Width.ShouldBe(800);
            pad1.Height.ShouldBe(800);
        }

        using (var pad2 = Image.Load((await _repo.GetVariantAsync(fileId, "pad2")).Path.PathExport))
        {
            pad2.Width.ShouldBe(1024);
            pad2.Height.ShouldBe(1024);
        }
    }

    [TestMethod]
    public async Task UnchangedMainSourceModeThrow()
    {
        var pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Jpeg)],
            Resize = new(ImageResizeMode.FitDown, 2000, 2000),
            ReencodeMode = ImageReencodeMode.AvoidReencoding,
        }).ToPipeline(unchangedMainSourceMode: UnchangedMainSourceMode.Throw);

        await using var stream = _imageFile.OpenAsyncStream();

        var ex = await Should.ThrowAsync<FileSourceUnchangedException>(async () => {
            await using var txn = await _repo.BeginTransactionAsync();
            await txn.AddAsync(stream, true, pipeline, TestContext.CancellationToken);
        });

        ex.Message.ShouldBe("File processing did not result in any changes to the source file.");
    }

    [TestMethod]
    public async Task UnsupportedExtension()
    {
        var pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Png)],
        }).ToPipeline();

        await using var stream = _imageFile.OpenAsyncStream();

        var ex = await Should.ThrowAsync<FileProcessingException>(async () => {
            await using var txn = await _repo.BeginTransactionAsync();
            await txn.AddAsync(stream, true, pipeline, TestContext.CancellationToken);
        });

        ex.Message.ShouldBe("Extension '.jpg' is not allowed. Allowed extensions: .png, .apng");
    }

    [TestMethod]
    public async Task UnsupportedFormat()
    {
        var pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Png)],
        }).ToPipeline();

        await using var stream = _imageFile.OpenAsyncStream();

        var ex = await Should.ThrowAsync<FileProcessingException>(async () => {
            await using var txn = await _repo.BeginTransactionAsync();
            await txn.AddAsync(stream, ".png", true, pipeline, TestContext.CancellationToken);
        });

        ex.Message.ShouldBe("Image format 'JPEG' is not allowed. Allowed formats: PNG");
    }

    [TestMethod]
    public async Task SourceQualityIsNotExceeded()
    {
        // A source encoded at a low quality: encoding it again at a higher one would only make the file larger, so the quality read from the source caps the
        // quality of the result, whatever the options ask for.
        using var source = new MemoryStream();

        using (var image = Image.Load(_imageFile.PathExport))
            image.SaveAsJpeg(source, new JpegEncoder { Quality = 30 });

        source.Position = 0;
        Image.Identify(source).Metadata.GetJpegMetadata().Quality.ShouldBeInRange(28, 32);
        source.Position = 0;

        var pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Jpeg)],
            Quality = ImageQuality.Highest,
            ReencodeMode = ImageReencodeMode.Always,
        }).ToPipeline();

        FileId fileId;

        await using (var txn = await _repo.BeginTransactionAsync())
        {
            fileId = (await txn.AddAsync(source, ".jpg", true, pipeline, TestContext.CancellationToken)).FileId;
            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        Image.Identify((await _repo.GetAsync(fileId)).Path.PathExport).Metadata.GetJpegMetadata().Quality.ShouldBeInRange(28, 32);
    }

    [TestMethod]
    public async Task BackgroundColorReplacesTransparency()
    {
        // A fully transparent image converted to a format without transparency takes the background color, channel for channel.
        using var source = new MemoryStream();

        using (var image = new Image<Rgba32>(32, 32))
            image.SaveAsPng(source);

        source.Position = 0;

        var pipeline = new ImageProcessor(new() {
            Formats = [new(ImageFormat.Png, ImageFormat.Jpeg)],
            BackgroundColor = ImageBackgroundColor.FromRgb(20, 200, 90),
            Quality = ImageQuality.Highest,
        }).ToPipeline();

        FileId fileId;

        await using (var txn = await _repo.BeginTransactionAsync())
        {
            fileId = (await txn.AddAsync(source, ".png", true, pipeline, TestContext.CancellationToken)).FileId;
            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        var path = (await _repo.GetAsync(fileId)).Path;
        path.Extension.ShouldBe(".jpg");

        using var result = Image.Load<Rgb24>(path.PathExport);
        result.Width.ShouldBe(32);
        result.Height.ShouldBe(32);

        // JPEG is lossy, so each channel is allowed a small difference.
        var pixel = result[16, 16];
        ((int)pixel.R).ShouldBeInRange(16, 24);
        ((int)pixel.G).ShouldBeInRange(196, 204);
        ((int)pixel.B).ShouldBeInRange(86, 94);
    }

    [TestMethod]
    public void SourceValidationOptions_OutOfRange_ReportValue()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MaxWidth = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MaxHeight = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MaxPixels = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MaxDecodedSize = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MaxDecodedSize = -1 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MinWidth = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MinHeight = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MinPixels = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => ImageProcessingOptions.Preserve with { MaxFrames = 0 }).ParamName.ShouldBe("value");

        new ImageSourceValidationOptions().MaxDecodedSize.ShouldBeNull();
        new ImageSourceValidationOptions { MaxDecodedSize = 1 }.MaxDecodedSize.ShouldBe(1);
        new ImageSourceValidationOptions { MaxDecodedSize = long.MaxValue }.MaxDecodedSize.ShouldBe(long.MaxValue);
    }

    [TestMethod]
    public void ProcessingOptions_SourceValidationMinAboveMax_ListsEveryProblem()
    {
        var ex = Should.Throw<ArgumentException>(() => ImageProcessingOptions.Preserve with {
            SourceValidation = new() { MinWidth = 200, MaxWidth = 100, MinHeight = 20, MaxHeight = 10, MinPixels = 4, MaxPixels = 2 },
        });

        ex.ParamName.ShouldBe("value");
        ex.Message.ShouldStartWith(
            "ImageSourceValidationOptions.MinWidth (200) is greater than MaxWidth (100). ImageSourceValidationOptions.MinHeight (20) is greater than " +
            "MaxHeight (10). ImageSourceValidationOptions.MinPixels (4) is greater than MaxPixels (2).");

        // Equal bounds, bounds of which only one is set, and no validation are valid.
        _ = ImageProcessingOptions.Preserve with { SourceValidation = new() { MinWidth = 100, MaxWidth = 100, MinHeight = 50 } };
        _ = ImageProcessingOptions.Preserve with { SourceValidation = null };
    }

    [TestMethod]
    public void ResizeOptions_OutOfRange_NameTheConstructorParameter_AndValueInTheSetters()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageResizeOptions(ImageResizeMode.FitDown, 0, 100)).ParamName.ShouldBe("width");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageResizeOptions(ImageResizeMode.FitDown, 100, 0)).ParamName.ShouldBe("height");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageResizeOptions((ImageResizeMode)42, 100, 100)).ParamName.ShouldBe("mode");

        var resize = new ImageResizeOptions(ImageResizeMode.CropDown, 640, 480, matchSourceOrientation: true);
        (resize.Mode, resize.Width, resize.Height, resize.MatchSourceOrientation).ShouldBe((ImageResizeMode.CropDown, 640, 480, true));

        Should.Throw<ArgumentOutOfRangeException>(() => resize with { Width = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => resize with { Height = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => resize with { Mode = (ImageResizeMode)42 }).ParamName.ShouldBe("value");
    }

    [TestMethod]
    public void ProcessingOptions_UndefinedReorientMode_Throws()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => ImageProcessingOptions.Preserve with { ReorientMode = (ImageReorientMode)42 });
        (ImageProcessingOptions.Preserve with { ReorientMode = ImageReorientMode.PreferNormal }).ReorientMode.ShouldBe(ImageReorientMode.PreferNormal);
    }

    private static Image<Rgb24> CreatePatternImage(int width, int height)
    {
        var image = new Image<Rgb24>(width, height);

        image.ProcessPixelRows(accessor => {
            for (int y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);

                for (int x = 0; x < row.Length; x++)
                    row[x] = new Rgb24((byte)x, (byte)y, (byte)(x + y));
            }
        });

        return image;
    }

    private static void ShouldHaveSamePixels(Image<Rgb24> actual, Image<Rgb24> expected)
    {
        actual.Width.ShouldBe(expected.Width);
        actual.Height.ShouldBe(expected.Height);

        var actualPixels = new Rgb24[actual.Width * actual.Height];
        var expectedPixels = new Rgb24[expected.Width * expected.Height];
        actual.CopyPixelDataTo(actualPixels);
        expected.CopyPixelDataTo(expectedPixels);

        actualPixels.AsSpan().SequenceEqual(expectedPixels).ShouldBeTrue();
    }

    private static ImageProcessingOptions LimitDecodedSize(long maxDecodedSize) => ImageProcessingOptions.Preserve with {
        ReencodeMode = ImageReencodeMode.Always,
        SourceValidation = new() { MaxDecodedSize = maxDecodedSize },
    };

    private async Task<Image> ProcessAsync(byte[] source, string extension, ImageProcessingOptions options)
    {
        await using var stream = new MemoryStream(source);
        FileId fileId;

        await using (var txn = await _repo.BeginTransactionAsync())
        {
            fileId = (await txn.AddAsync(stream, extension, true, new ImageProcessor(options).ToPipeline(), TestContext.CancellationToken)).FileId;
            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        return Image.Load((await _repo.GetAsync(fileId)).Path.PathExport);
    }

    private async Task ShouldBeRefusedAsync(byte[] source, string extension, ImageProcessingOptions options, string? customMessage = null)
    {
        await using var stream = new MemoryStream(source);

        var ex = await Should.ThrowAsync<FileProcessingException>(async () => {
            await using var txn = await _repo.BeginTransactionAsync();
            await txn.AddAsync(stream, extension, true, new ImageProcessor(options).ToPipeline(), TestContext.CancellationToken);
        }, customMessage);

        ex.Message.ShouldBe($"The image is too large. Maximum decoded size is {options.SourceValidation!.MaxDecodedSize} bytes.", customMessage);
    }

    private static byte[] CreateAnimatedPng(int size, int frames)
    {
        using var image = new Image<Rgba32>(size, size);

        for (int i = 1; i < frames; i++)
            image.Frames.CreateFrame(new Rgba32((byte)i, 0, 0));

        var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Creates a PNG with one frame that is reported, and frames inside the chunk of its image data, after the end of the data. The decoder finds them because
    /// it does not skip the rest of a chunk when it has all the pixels it needs.
    /// </summary>
    private static byte[] CreatePngWithHiddenFrames(int size, int hiddenFrames, bool frameControl)
    {
        byte[] frameData = CreateFrameData(size, bitsPerPixel: 24);

        var imageData = new MemoryStream();
        imageData.Write(frameData);
        imageData.Write(new byte[16 * 1024]); // More than the decoder reads ahead.

        for (int i = 0; i < hiddenFrames; i++)
        {
            // Frame data that follows other frame data continues it, so without a frame control chunk another chunk has to separate them.
            if (frameControl)
                WriteFrameControlChunk(imageData, size, size);
            else
                WriteChunk(imageData, "tEXt"u8, [(byte)'a', 0]);

            WriteChunk(imageData, "fdAT"u8, [0, 0, 0, 0, .. frameData]);
        }

        return CreatePngFromChunks(size, size, png => {
            WriteFrameControlChunk(png, size, size);
            WriteChunk(png, "IDAT"u8, imageData.ToArray());
        });
    }

    private static byte[] CreatePngHeaderOnly(int width, int height)
    {
        // An empty zlib stream.
        return CreatePngFromChunks(width, height, png => WriteChunk(png, "IDAT"u8, [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]));
    }

    private static byte[] CreatePng(int size, PngColorType colorType, byte bitDepth, bool transparentColor = false)
    {
        int channels = colorType switch {
            PngColorType.Grayscale or PngColorType.Palette => 1,
            PngColorType.GrayscaleWithAlpha => 2,
            PngColorType.Rgb => 3,
            _ => 4,
        };

        return CreatePngFromChunks(size, size, png => {
            if (colorType is PngColorType.Palette)
                WriteChunk(png, "PLTE"u8, new byte[3 << bitDepth]);

            if (transparentColor)
                WriteChunk(png, "tRNS"u8, new byte[2 * channels]);

            WriteChunk(png, "IDAT"u8, CreateFrameData(size, channels * bitDepth));
        }, colorType, bitDepth);
    }

    private static byte[] CreatePngFromChunks(
        int width,
        int height,
        Action<MemoryStream> writeChunks,
        PngColorType colorType = PngColorType.Rgb,
        byte bitDepth = 8)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = bitDepth;
        header[9] = (byte)colorType;

        WriteChunk(png, "IHDR"u8, header);
        writeChunks(png);
        WriteChunk(png, "IEND"u8, []);

        return png.ToArray();
    }

    private static byte[] CreateFrameData(int size, int bitsPerPixel)
    {
        var data = new MemoryStream();

        // Each row starts with the type of its filter, where 0 is none.
        using (var zlib = new ZLibStream(data, CompressionLevel.Optimal))
            zlib.Write(new byte[size * (1 + (((size * bitsPerPixel) + 7) / 8))]);

        return data.ToArray();
    }

    private static void WriteFrameControlChunk(MemoryStream png, int width, int height)
    {
        byte[] frameControl = new byte[26];
        BinaryPrimitives.WriteInt32BigEndian(frameControl.AsSpan(4), width);
        BinaryPrimitives.WriteInt32BigEndian(frameControl.AsSpan(8), height);
        WriteChunk(png, "fcTL"u8, frameControl);
    }

    private static void WriteChunk(MemoryStream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
        png.Write(buffer);

        byte[] typeAndData = [.. type, .. data];
        png.Write(typeAndData);

        BinaryPrimitives.WriteUInt32BigEndian(buffer, Crc32(typeAndData));
        png.Write(buffer);

        static uint Crc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFF;

            foreach (byte b in data)
            {
                crc ^= b;

                for (int i = 0; i < 8; i++)
                    crc = (crc & 1) is not 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }

            return ~crc;
        }
    }
}
