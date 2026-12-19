using System.Buffers.Binary;
using PrefixClassName.MsTest;
using Shouldly;
using Singulink.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Jpeg;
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
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MinWidth = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MinHeight = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageSourceValidationOptions { MinPixels = 0 }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => ImageProcessingOptions.Preserve with { MaxFrames = 0 }).ParamName.ShouldBe("value");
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

    private static byte[] CreatePngHeaderOnly(int width, int height)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // Bit depth
        header[9] = 2; // Color type: RGB

        WriteChunk("IHDR"u8, header);
        WriteChunk("IDAT"u8, [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]); // An empty zlib stream.
        WriteChunk("IEND"u8, []);

        return png.ToArray();

        void WriteChunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
            png.Write(buffer);

            byte[] typeAndData = [.. type, .. data];
            png.Write(typeAndData);

            BinaryPrimitives.WriteUInt32BigEndian(buffer, Crc32(typeAndData));
            png.Write(buffer);
        }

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
