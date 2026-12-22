namespace FulcrumFS.Images;

/// <summary>
/// Options for validating a source image during processing.
/// </summary>
public sealed record ImageSourceValidationOptions
{
    /// <summary>
    /// Gets or initializes the maximum width of the source image in pixels. Must be at least 1. Default is <see langword="null"/>, which means no maximum.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MaxWidth
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value ?? 1, 1, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the maximum height of the source image in pixels. Must be at least 1. Default is <see langword="null"/>, which means no maximum.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MaxHeight
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value ?? 1, 1, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the maximum number of pixels in the source image. Must be at least 1. Default is <see langword="null"/>, which means no maximum.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MaxPixels
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value ?? 1, 1, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the maximum size in bytes of the decoded pixels of the source image. Must be at least 1. Default is <see langword="null"/>, which
    /// means no maximum.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The size is width x height x bytes per pixel x frames, so one large frame and many small ones are held to the same limit. The other maximums apply to
    /// the size of a frame and do not limit how many there are. The bytes per pixel are those of the decoded image in memory, not of the file: 3 for a JPEG,
    /// 4 for a BMP, and between 1 (grayscale) and 8 (16 bits per channel with transparency) for a PNG.</para>
    /// <para>
    /// Only the frames that are kept count. Frames beyond <see cref="ImageProcessingOptions.MaxFrames"/> do not, and when the result format does not support
    /// multiple frames, only the first frame does.</para>
    /// <para>
    /// This limits the decoded pixels, not the peak memory of processing: the decoder needs working memory of its own, and a resize holds the source and the
    /// result at the same time.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public long? MaxDecodedSize
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value ?? 1, 1, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the minimum width of the source image in pixels. Must be at least 1. Default is <see langword="null"/>, which means no minimum.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MinWidth
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value ?? 1, 1, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the minimum height of the source image in pixels. Must be at least 1. Default is <see langword="null"/>, which means no minimum.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MinHeight
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value ?? 1, 1, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the minimum number of pixels in the source image. Must be at least 1. Default is <see langword="null"/>, which means no minimum.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MinPixels
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value ?? 1, 1, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets the problems of the options, where a minimum is greater than its maximum, which <see cref="ImageProcessingOptions"/> reports in one exception.
    /// </summary>
    internal List<string> GetProblems()
    {
        List<string> problems = [];

        if (MinWidth > MaxWidth)
            problems.Add($"{nameof(ImageSourceValidationOptions)}.{nameof(MinWidth)} ({MinWidth}) is greater than {nameof(MaxWidth)} ({MaxWidth}).");

        if (MinHeight > MaxHeight)
            problems.Add($"{nameof(ImageSourceValidationOptions)}.{nameof(MinHeight)} ({MinHeight}) is greater than {nameof(MaxHeight)} ({MaxHeight}).");

        if (MinPixels > MaxPixels)
            problems.Add($"{nameof(ImageSourceValidationOptions)}.{nameof(MinPixels)} ({MinPixels}) is greater than {nameof(MaxPixels)} ({MaxPixels}).");

        return problems;
    }
}
