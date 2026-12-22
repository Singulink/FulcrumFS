using System.Diagnostics;
using Microsoft.IO;
using Singulink.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Memory;
using SixLabors.ImageSharp.Metadata;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace FulcrumFS.Images;

#pragma warning disable SA1513 // Closing brace should be followed by blank line

/// <summary>
/// Provides functionality to process image files with specified options.
/// </summary>
public sealed class ImageProcessor : FileProcessor
{
    // Sources larger than this are copied to a work file, and results expected to be larger than this are encoded to one.
    private const int MaxInMemorySize = 20 * 1024 * 1024; // 20 MB

    /// <inheritdoc/>
    public override IReadOnlyList<string> AllowedFileExtensions => field ??= [.. Options.Formats.SelectMany(format => format.SourceFormat.Extensions)];

    /// <summary>
    /// Gets the options used by this image processor.
    /// </summary>
    public ImageProcessingOptions Options { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ImageProcessor"/> class using the specified options.
    /// </summary>
    public ImageProcessor(ImageProcessingOptions options)
    {
        Options = options;
    }

    /// <inheritdoc/>
    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        var stream = await context.GetSourceAsSeekableStreamAsync(preferInMemory: true, MaxInMemorySize).ConfigureAwait(false);

        var sourceFormat = Image.DetectFormat(stream);

        if (Options.Formats.FirstOrDefault(fo => fo.SourceFormat.LibFormat == sourceFormat) is not { } formatMapping)
        {
            string allowedFormats = string.Join(", ", Options.Formats.Select(f => f.SourceFormat.Name));
            throw new FileProcessingException($"Image format '{sourceFormat.Name}' is not allowed. Allowed formats: {allowedFormats}");
        }

        stream.Position = 0;
        var info = Image.Identify(stream);

        (ushort orientation, bool swapDimensions) = GetOrientationInfo(info.Metadata);

        int maxFrames = formatMapping.ResultFormat.SupportsMultipleFrames ? Options.MaxFrames : 1;

        if (Options.SourceValidation is not null)
            Validate(info, Options.SourceValidation, swapDimensions, formatMapping.SourceFormat, maxFrames);

        stream.Position = 0;

        using var image = Load(stream, info, formatMapping.SourceFormat, maxFrames, Options.SourceValidation?.MaxDecodedSize);
        bool hasRequiredChange = false;

        // Max frames. The PNG decoder can load more than the one extra frame it is asked for (see Load).

        while (image.Frames.Count > maxFrames)
        {
            image.Frames.RemoveFrame(image.Frames.Count - 1);
            hasRequiredChange = true;
        }

        // Reorientation

        if (Options.ReorientMode is not ImageReorientMode.None && orientation is not 1)
        {
            image.Mutate(x => x.AutoOrient());
            image.Metadata.ExifProfile!.SetValue(ExifTag.Orientation, orientation = 1);

            swapDimensions = false;
            hasRequiredChange |= Options.ReorientMode is ImageReorientMode.RequireNormal;
        }

        // Metadata stripping

        switch (Options.MetadataStrippingMode)
        {
            case ImageMetadataStrippingMode.None:
                break;
            case ImageMetadataStrippingMode.ThumbnailOnly:
                StripThumbnailMetadata(image.Metadata);
                break;
            default:
                bool changed = StripAllMetadata(image.Metadata, orientation);

                if (Options.MetadataStrippingMode is ImageMetadataStrippingMode.Required)
                    hasRequiredChange |= changed || formatMapping.SourceFormat.HasExtraStrippableMetadata(image.Metadata);

                break;
        }

        context.CancellationToken.ThrowIfCancellationRequested();

        // Transparency support

        bool sourceSupportsTransparency = image.PixelType.AlphaRepresentation is not PixelAlphaRepresentation.None;
        bool resultSupportsTransparency = sourceSupportsTransparency && formatMapping.ResultFormat.SupportsTransparency;

        // Resize

        if (Options.Resize is not null)
            hasRequiredChange |= Resize(image, Options.Resize, Options.BackgroundColor, swapDimensions, resultSupportsTransparency);

        context.CancellationToken.ThrowIfCancellationRequested();

        // Background color

        if (sourceSupportsTransparency && !Options.BackgroundColor.SkipIfTransparencySupported)
        {
            image.Mutate(x => x.BackgroundColor(Options.BackgroundColor.ToLibColor()));
            hasRequiredChange = true;
        }

        context.CancellationToken.ThrowIfCancellationRequested();

        // Re-encode

        if (formatMapping.SourceFormat != formatMapping.ResultFormat)
            hasRequiredChange = true;

        string resultExtension = formatMapping.ResultFormat.PrimaryExtension;

        int sourceQuality = formatMapping.SourceFormat.GetJpegEquivalentQuality(info.Metadata);
        int resultQuality = Math.Min(sourceQuality, Options.Quality.ToJpegEquivalentQuality());

        (bool reencode, bool discardIfLarger) = Options.ReencodeMode switch {
            ImageReencodeMode.Always => (true, false),
            ImageReencodeMode.SelectSmallest => (true, !hasRequiredChange),
            ImageReencodeMode.AvoidReencoding => (hasRequiredChange, !hasRequiredChange),
            _ => throw new UnreachableException("Unexpected re-encode behavior."),
        };

        bool hasChanges = false;

        if (reencode)
        {
            // Estimate output size based on (result pixels / source pixels) and a 20% compression factor.
            long estimatedOutputLength = stream.Length * image.Width / info.Width * image.Height / info.Height * 4 / 5;
            Stream outputStream;
            IAbsoluteFilePath? workFile = null;

            if (estimatedOutputLength > MaxInMemorySize)
            {
                workFile = context.GetNewWorkFile(resultExtension);
                workFile.ParentDirectory.Create();
                outputStream = workFile.OpenStream(FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
            }
            else
            {
                outputStream = new RecyclableMemoryStream(MemoryStreamManager, "FulcrumFS.Images", estimatedOutputLength);
            }

            try
            {
                var resultCompressionLevel = Options.CompressionLevel;
                var resultEncoder = formatMapping.ResultFormat.GetEncoder(resultCompressionLevel, resultQuality, Options.MetadataStrippingMode);
                image.Save(outputStream, resultEncoder);
            }
            catch (Exception)
            {
                outputStream.Dispose();
                throw;
            }

            if (discardIfLarger && outputStream.Length > stream.Length)
            {
                outputStream.Dispose();
                workFile?.Delete();
            }
            else
            {
                stream = outputStream;
                hasChanges = true;
            }
        }

        stream.Position = 0;
        return FileProcessingResult.Stream(stream, resultExtension, hasChanges);
    }

    private static (ushort Orientation, bool SwapDimensions) GetOrientationInfo(ImageMetadata metadata)
    {
        if (metadata.ExifProfile?.TryGetValue(ExifTag.Orientation, out var exifOrientation) is not true)
            return (1, false);

        return exifOrientation.Value switch {
            >= 5 and <= 8 and var v => (v, true), // Rotated 90 or 270 degrees.
            >= 1 and <= 4 and var v => (v, false), // Normal or flipped.
            _ => (1, false), // Default to normal orientation.
        };
    }

    private static void Validate(
        ImageInfo info,
        ImageSourceValidationOptions validation,
        bool swapDimensions,
        ImageFormat sourceFormat,
        int maxFrames)
    {
        (int width, int height) = swapDimensions ? (info.Height, info.Width) : (info.Width, info.Height);

        long pixels = (long)info.Width * info.Height;

        if (width > validation.MaxWidth || height > validation.MaxHeight)
            throw new FileProcessingException($"The image is too large. Maximum size is {validation.MaxWidth}x{validation.MaxHeight}.");

        if (pixels > validation.MaxPixels)
            throw new FileProcessingException("The image is too large.");

        if (validation.MaxDecodedSize is long maxDecodedSize)
        {
            // Formats that have a single frame report no frames.
            int frames = Math.Clamp(info.FrameCount, 1, maxFrames);

            if (frames > GetFramesWithinSize(maxDecodedSize, info.Size, sourceFormat.GetDecodedBytesPerPixel(info.Metadata)))
                throw CreateDecodedSizeException(maxDecodedSize);
        }

        if (width < validation.MinWidth || height < validation.MinHeight)
            throw new FileProcessingException($"The image is too small. Minimum size is {validation.MinWidth}x{validation.MinHeight}.");

        if (pixels < validation.MinPixels)
            throw new FileProcessingException("The image is too small.");
    }

    /// <summary>
    /// Decodes an image that passed validation, with at least one frame more than <paramref name="maxFrames"/> if there are more, so that the caller can tell
    /// that frames have to be removed.
    /// </summary>
    private static Image Load(Stream stream, ImageInfo info, ImageFormat sourceFormat, int maxFrames, long? maxDecodedSizeOrNull)
    {
        if (maxDecodedSizeOrNull is not long maxDecodedSize)
            return Image.Load(new DecoderOptions { MaxFrames = (uint)maxFrames + 1 }, stream);

        // Validation refused what the file reports to be too large. This does not rely on that: it stops the decoder at one frame more than fits, and then
        // checks what was decoded.

        int bytesPerPixel = sourceFormat.GetDecodedBytesPerPixel(info.Metadata);
        uint maxLoadFrames = (uint)Math.Min(maxFrames, GetFramesWithinSize(maxDecodedSize, info.Size, bytesPerPixel)) + 1;

        var configuration = Configuration.Default;
        LimitedMemoryAllocator? allocator = null;

        if (sourceFormat.SupportsMultipleFrames)
        {
            // The PNG decoder applies its frame limit to the frame control chunks, not to the frames. It loads one frame more when the default image is not
            // part of the animation, and a file can be made to have any number of frames without a frame control chunk, also hidden from Identify inside
            // another chunk. So the memory that the decoder can allocate is limited as well: to the maximum decoded size, the two frames that can be loaded
            // besides the ones that fit, and working memory for two chunks of the file, a few rows of pixels and some small buffers.
            var frameSize = (Int128)info.Width * info.Height * bytesPerPixel;
            var workingSize = ((Int128)stream.Length * 2) + ((Int128)info.Width * 32) + (64 * 1024);
            long allocationLimit = (long)Int128.Min(maxDecodedSize + (frameSize * 2) + workingSize, long.MaxValue);

            configuration = configuration.Clone();
            configuration.MemoryAllocator = allocator = new LimitedMemoryAllocator(configuration.MemoryAllocator, allocationLimit);
        }

        Image image;

        try
        {
            image = Image.Load(new DecoderOptions { Configuration = configuration, MaxFrames = maxLoadFrames }, stream);
        }
        catch (InvalidImageContentException ex) when (allocator is not null && ex.InnerException is InvalidMemoryOperationException)
        {
            throw CreateDecodedSizeException(maxDecodedSize, ex);
        }

        // The image keeps using the allocator, and processing it is not limited.
        allocator?.RemoveLimit();

        if (Math.Min(image.Frames.Count, maxFrames) > GetFramesWithinSize(maxDecodedSize, image.Size, image.PixelType.BitsPerPixel / 8))
        {
            image.Dispose();
            throw CreateDecodedSizeException(maxDecodedSize);
        }

        return image;
    }

    /// <summary>
    /// Gets the number of frames whose decoded pixels fit in the specified size, which is 0 if not even one does.
    /// </summary>
    private static long GetFramesWithinSize(long maxDecodedSize, Size frameSize, int bytesPerPixel)
    {
        // Dividing twice gives the same result as dividing by the size of a frame in bytes, which can be out of the range of a long. An empty image is left for
        // the decoder to refuse.
        long pixels = Math.Max((long)frameSize.Width * frameSize.Height, 1);
        return maxDecodedSize / bytesPerPixel / pixels;
    }

    private static FileProcessingException CreateDecodedSizeException(long maxDecodedSize, Exception? innerException = null)
    {
        return new FileProcessingException($"The image is too large. Maximum decoded size is {maxDecodedSize} bytes.", innerException);
    }

    private static bool StripAllMetadata(ImageMetadata metadata, ushort orientation)
    {
        bool changed = false;

        if (metadata.XmpProfile is not null ||
            metadata.IccProfile is not null ||
            metadata.CicpProfile is not null ||
            metadata.IptcProfile is not null)
        {
            metadata.XmpProfile = null;
            metadata.IccProfile = null;
            metadata.CicpProfile = null;
            metadata.IptcProfile = null;

            changed = true;
        }

        if (metadata.ExifProfile is not null)
        {
            if (orientation is 1)
            {
                // Orientation is normal so can be stripped as well since it's the default.
                metadata.ExifProfile = null;
                changed = true;
            }
            else if (metadata.ExifProfile.Values.Count > 1)
            {
                // Image has more than just non-default orientation, create a new profile with just the orientation.
                metadata.ExifProfile = new ExifProfile();
                metadata.ExifProfile.SetValue(ExifTag.Orientation, orientation);

                changed = true;
            }
        }

        return changed;
    }

    private static void StripThumbnailMetadata(ImageMetadata metadata)
    {
        if (metadata.ExifProfile is not null)
        {
            metadata.ExifProfile.RemoveValue(ExifTag.JPEGInterchangeFormat);
            metadata.ExifProfile.RemoveValue(ExifTag.JPEGInterchangeFormatLength);
        }
    }

    private static bool Resize(
        Image image,
        ImageResizeOptions options,
        ImageBackgroundColor fallbackBgColor,
        bool swapDimensions,
        bool supportsTransparency)
    {
        if (GetResizeInfo(image, options, swapDimensions) is not { } resizeInfo)
            return false;

        var padBgColor = options.PadColor ?? fallbackBgColor;
        var padColor = supportsTransparency && padBgColor.SkipIfTransparencySupported ? Color.Transparent : padBgColor.ToLibColor();

        var resizeOptions = new ResizeOptions {
            Size = new Size(resizeInfo.Width, resizeInfo.Height),
            PadColor = padColor,
            Mode = resizeInfo.Mode,
        };

        int beforeWidth = image.Width;
        int beforeHeight = image.Height;

        image.Mutate(x => x.Resize(resizeOptions));
        return image.Width != beforeWidth || image.Height != beforeHeight;
    }

    private static (int Width, int Height, ResizeMode Mode)? GetResizeInfo(Image image, ImageResizeOptions options, bool swapDimensions)
    {
        (int resizeWidth, int resizeHeight) = swapDimensions ? (options.Height, options.Width) : (options.Width, options.Height);

        if (options.MatchSourceOrientation && (image.Width >= image.Height) != (resizeWidth >= resizeHeight))
            (resizeWidth, resizeHeight) = (resizeHeight, resizeWidth);

        ResizeMode mode;

        if (options.Mode is ImageResizeMode.FitDown)
        {
            if (image.Width <= resizeWidth && image.Height <= resizeHeight)
                return null;

            double sizeByX = (double)image.Width / resizeWidth;
            double sizeByY = (double)image.Height / resizeHeight;

            if (sizeByX > sizeByY)
                resizeHeight = (int)Math.Round(image.Height / sizeByX);
            else
                resizeWidth = (int)Math.Round(image.Width / sizeByY);

            mode = ResizeMode.Max;
        }
        else if (options.Mode is ImageResizeMode.CropDown)
        {
            double srcAspectRatio = (double)image.Width / image.Height;
            double destAspectRatio = (double)resizeWidth / resizeHeight;

            int srcWidth, srcHeight;

            if (srcAspectRatio >= destAspectRatio)
            {
                srcHeight = image.Height;
                srcWidth = (int)Math.Round(srcHeight * destAspectRatio);
            }
            else
            {
                srcWidth = image.Width;
                srcHeight = (int)Math.Round(srcWidth / destAspectRatio);
            }

            if (srcWidth < resizeWidth)
            {
                resizeWidth = srcWidth;
                resizeHeight = srcHeight;
            }

            if (image.Width == resizeWidth && image.Height == resizeHeight)
                return null;

            mode = ResizeMode.Crop;
        }
        else if (options.Mode is ImageResizeMode.PadDown)
        {
            double srcAspectRatio = (double)image.Width / image.Height;
            double destAspectRatio = (double)resizeWidth / resizeHeight;

            if (srcAspectRatio >= destAspectRatio)
            {
                if (resizeWidth > image.Width)
                {
                    resizeWidth = image.Width;
                    resizeHeight = (int)Math.Round(resizeWidth / destAspectRatio);
                }
            }
            else
            {
                if (resizeHeight > image.Height)
                {
                    resizeHeight = image.Height;
                    resizeWidth = (int)Math.Round(resizeHeight * destAspectRatio);
                }
            }

            if (image.Width == resizeWidth && image.Height == resizeHeight)
                return null;

            mode = ResizeMode.Pad;
        }
        else
        {
            throw new UnreachableException("Unexpected resize mode.");
        }

        return (resizeWidth, resizeHeight, mode);
    }
}
