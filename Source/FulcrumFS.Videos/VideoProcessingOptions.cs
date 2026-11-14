using System.Collections.Immutable;
using Singulink.Collections;
using Singulink.Enums;

#pragma warning disable SA1513 // Closing brace should be followed by blank line
#pragma warning disable SA1623 // Property summary documentation should match accessors

namespace FulcrumFS.Videos;

/// <summary>
/// Represents options for configuring <see cref="VideoProcessor" />'s video file processing.
/// </summary>
public sealed record VideoProcessingOptions
{
    // Private constructor for our pre-defined configs.
    private VideoProcessingOptions()
    {
    }

    /// <summary>
    /// Gets a predefined instance of <see cref="VideoProcessingOptions"/> that always re-encodes to standardized H.264 video stream/s (60fps max, 8 bits per
    /// channel, 4:2:0 chroma subsampling, SDR, square pixels, and progressive frames) and standardized AAC audio stream/s (48kHz max, stereo max) in an MP4
    /// container, while attempting to preserve all metadata other than thumbnails by default. Does not preserve unrecognized streams.
    /// </summary>
    /// <remarks>
    /// <para>
    /// To ensure you get a stream that corresponds to a real level (e.g., 6.2), you must set the appropriate resolution limit (based on your frame rate
    /// limit) yourself via <see cref="ResizeOptions" />.</para>
    /// <para>
    /// The result might vary slightly from platform to platform. Hardware acceleration is disabled by default to keep this variance to a minimum - see
    /// <see cref="HardwareAccelerationKind" /> if you want to trade more variance for processing speed.</para>
    /// </remarks>
    public static VideoProcessingOptions StandardizedH264AACMP4 { get; } = new VideoProcessingOptions()
    {
        ResultVideoCodecs = [VideoCodec.H264],
        ResultAudioCodecs = [AudioCodec.AAC],
        ResultFormats = [MediaContainerFormat.MP4],
        ForceProgressiveDownload = true,
        TryPreserveUnrecognizedStreams = false,
        MetadataStrippingMode = VideoMetadataStrippingMode.ThumbnailOnly,
        VideoReencodeMode = StreamReencodeMode.Always,
        AudioReencodeMode = StreamReencodeMode.Always,
        MaximumBitsPerChannel = BitsPerChannel.Bits8,
        MaximumChromaSubsampling = ChromaSubsampling.Subsampling420,
        FpsOptions = new(VideoFpsMode.LimitByIntegerDivision, 60),
        RemapHDRToSDR = true,
        MaxChannels = AudioChannels.Stereo,
        MaxSampleRate = AudioSampleRate.Hz48000,
        ForceSquarePixels = true,
        ForceProgressiveFrames = true,
    };

    /// <summary>
    /// Gets a predefined instance of <see cref="VideoProcessingOptions"/> that always re-encodes to standardized HEVC video stream/s (60fps max, 8 bits per
    /// channel, 4:2:0 chroma subsampling, SDR, square pixels, progressive frames, and hvc1 tag) and standardized AAC audio stream/s (48kHz max, stereo max) in
    /// an MP4 container, while attempting to preserve all metadata other than thumbnails by default. Does not preserve unrecognized streams.
    /// </summary>
    /// <remarks>
    /// <para>
    /// To ensure you get a stream that corresponds to a real level (e.g., 6.2), you must set the appropriate resolution limit (based on your frame rate
    /// limit) yourself via <see cref="ResizeOptions" />.</para>
    /// <para>
    /// The result might vary slightly from platform to platform. Hardware acceleration is disabled by default to keep this variance to a minimum - see
    /// <see cref="HardwareAccelerationKind" /> if you want to trade more variance for processing speed.</para>
    /// </remarks>
    public static VideoProcessingOptions StandardizedHEVCAACMP4 { get; } = new VideoProcessingOptions()
    {
        ResultVideoCodecs = [VideoCodec.HEVC],
        ResultAudioCodecs = [AudioCodec.AAC],
        ResultFormats = [MediaContainerFormat.MP4],
        ForceProgressiveDownload = true,
        TryPreserveUnrecognizedStreams = false,
        MetadataStrippingMode = VideoMetadataStrippingMode.ThumbnailOnly,
        VideoReencodeMode = StreamReencodeMode.Always,
        AudioReencodeMode = StreamReencodeMode.Always,
        MaximumBitsPerChannel = BitsPerChannel.Bits8,
        MaximumChromaSubsampling = ChromaSubsampling.Subsampling420,
        FpsOptions = new(VideoFpsMode.LimitByIntegerDivision, 60),
        RemapHDRToSDR = true,
        MaxChannels = AudioChannels.Stereo,
        MaxSampleRate = AudioSampleRate.Hz48000,
        ForceSquarePixels = true,
        ForceProgressiveFrames = true,
    };

    /// <summary>
    /// Gets a predefined instance of <see cref="VideoProcessingOptions"/> that always preserves the original streams and file when possible.
    /// </summary>
    public static VideoProcessingOptions Preserve { get; } = new VideoProcessingOptions()
    {
        ResultVideoCodecs = VideoCodec.AllSourceCodecs,
        ResultAudioCodecs = AudioCodec.AllSourceCodecs,
        ResultFormats = MediaContainerFormat.AllSourceFormats,
        ForceProgressiveDownload = false,
        TryPreserveUnrecognizedStreams = true,
        MetadataStrippingMode = VideoMetadataStrippingMode.None,
        VideoReencodeMode = StreamReencodeMode.AvoidReencoding,
        AudioReencodeMode = StreamReencodeMode.AvoidReencoding,
        MaximumBitsPerChannel = BitsPerChannel.Preserve,
        MaximumChromaSubsampling = ChromaSubsampling.Preserve,
        FpsOptions = null,
        RemapHDRToSDR = false,
        MaxChannels = AudioChannels.Preserve,
        MaxSampleRate = AudioSampleRate.Preserve,
        ForceSquarePixels = false,
        ForceProgressiveFrames = false,
    };

    /// <summary>
    /// <para>
    /// Gets or initializes the source video codecs for this mapping (it matches any of these, but all streams must match).</para>
    /// <para>
    /// Default is <see cref="VideoCodec.AllSourceCodecs" />.</para>
    /// </summary>
    public IReadOnlyList<VideoCodec> SourceVideoCodecs
    {
        get;
        init
        {
            ImmutableArray<VideoCodec> result = [.. value];

            if (result.Length is 0)
                throw new ArgumentException("The value is empty.", nameof(value));

            if (result.Any((x) => x is null))
                throw new ArgumentException("The value contains null.", nameof(value));

            if (result.Distinct().Count() != result.Length)
                throw new ArgumentException("The value contains duplicates.", nameof(value));

            field = EquatableArray.Create(result);
        }
    } = EquatableArray.Create<VideoCodec>(VideoCodec.AllSourceCodecs);

    /// <summary>
    /// <para>
    /// Gets or initializes the source audio codecs for this mapping (it matches any of these).</para>
    /// <para>
    /// Default is <see cref="AudioCodec.AllSourceCodecs" />.</para>
    /// </summary>
    /// <remarks>
    /// Audio streams that do not match are dropped when at least one audio stream matches (e.g. the spatial-audio track iPhones record alongside the
    /// standard AAC track) or when <see cref="RemoveAudioStreams" /> is set; otherwise the file is rejected.
    /// </remarks>
    public IReadOnlyList<AudioCodec> SourceAudioCodecs
    {
        get;
        init
        {
            ImmutableArray<AudioCodec> result = [.. value];

            if (result.Length is 0)
                throw new ArgumentException("The value is empty.", nameof(value));

            if (result.Any((x) => x is null))
                throw new ArgumentException("The value contains null.", nameof(value));

            if (result.Distinct().Count() != result.Length)
                throw new ArgumentException("The value contains duplicates.", nameof(value));

            field = EquatableArray.Create(result);
        }
    } = EquatableArray.Create<AudioCodec>(AudioCodec.AllSourceCodecs);

    /// <summary>
    /// Gets or initializes the allowable result video codecs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any streams of the video not matching one of these codecs will be re-encoded to use one of them.</para>
    /// <para>
    /// Video streams already using one of these codecs may be copied without re-encoding, depending on <see cref="VideoReencodeMode" />.</para>
    /// <para>
    /// When video streams are re-encoded, they are re-encoded to the first codec in this list.</para>
    /// <para>
    /// Providing an empty list is not allowed.</para>
    /// </remarks>
    public required IReadOnlyList<VideoCodec> ResultVideoCodecs
    {
        get;
        init
        {
            ImmutableArray<VideoCodec> result = [.. value];

            if (!result.Any())
                throw new ArgumentException("The value is empty.", nameof(value));

            if (result.Any((x) => x is null))
                throw new ArgumentException("The value contains null.", nameof(value));

            if (result.Distinct().Count() != result.Length)
                throw new ArgumentException("The value contains duplicates.", nameof(value));

            if (!result[0].SupportsEncoding)
                throw new ArgumentException("The first codec of the value does not support encoding.", nameof(value));

            field = EquatableArray.Create(result);
        }
    }

    /// <summary>
    /// Gets or initializes the allowable result audio codecs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any streams of the audio not matching one of these codecs will be re-encoded to use one of them.</para>
    /// <para>
    /// Audio streams already using one of these codecs may be copied without re-encoding, depending on <see cref="AudioReencodeMode" />.</para>
    /// <para>
    /// When audio streams are re-encoded, they are re-encoded to the first codec in this list.</para>
    /// <para>
    /// Providing an empty list is not allowed.</para>
    /// </remarks>
    public required IReadOnlyList<AudioCodec> ResultAudioCodecs
    {
        get;
        init
        {
            ImmutableArray<AudioCodec> result = [.. value];

            if (!result.Any())
                throw new ArgumentException("The value is empty.", nameof(value));

            if (result.Any((x) => x is null))
                throw new ArgumentException("The value contains null.", nameof(value));

            if (result.Distinct().Count() != result.Length)
                throw new ArgumentException("The value contains duplicates.", nameof(value));

            if (!result[0].SupportsEncoding)
                throw new ArgumentException("The first codec of the value does not support encoding.", nameof(value));

            field = EquatableArray.Create(result);
        }
    }

    /// <summary>
    /// <para>
    /// Gets or initializes the source media container formats that the video processor can process.</para>
    /// <para>
    /// Default is <see cref="MediaContainerFormat.AllSourceFormats" />.</para>
    /// </summary>
    /// <remarks>
    /// A source file is processed as the first format in the list that has the file's extension and accepts its content. A file is refused when no format
    /// in the list has its extension, or when none of the formats that have its extension accept its content.
    /// </remarks>
    public IReadOnlyList<MediaContainerFormat> SourceFormats
    {
        get;
        init
        {
            ImmutableArray<MediaContainerFormat> result = [.. value];

            if (result.Length is 0)
                throw new ArgumentException("The value is empty.", nameof(value));

            if (result.Any((x) => x is null))
                throw new ArgumentException("The value contains null.", nameof(value));

            if (result.Distinct().Count() != result.Length)
                throw new ArgumentException("The value contains duplicates.", nameof(value));

            field = EquatableArray.Create(result);
        }
    } = EquatableArray.Create<MediaContainerFormat>(MediaContainerFormat.AllSourceFormats);

    /// <summary>
    /// Gets or initializes the result media container formats that the video processor can output.
    /// </summary>
    /// <remarks>
    /// If re-encoding is required, or other modifications (e.g., metadata changes) are requested, and the source format does not support writing, the first
    /// format in the list is used, so it must be writable as per <see cref="MediaContainerFormat.SupportsWriting" /> - otherwise, non-writable formats will
    /// only be emitted when copying the file in full with no modifications.
    /// </remarks>
    public required IReadOnlyList<MediaContainerFormat> ResultFormats
    {
        get;
        init
        {
            ImmutableArray<MediaContainerFormat> result = [.. value];

            if (result.Length is 0)
                throw new ArgumentException("The value is empty.", nameof(value));

            if (result.Any((x) => x is null))
                throw new ArgumentException("The value contains null.", nameof(value));

            if (result.Distinct().Count() != result.Length)
                throw new ArgumentException("The value contains duplicates.", nameof(value));

            if (!result[0].SupportsWriting)
                throw new ArgumentException("The first format of the value does not support writing.", nameof(value));

            field = EquatableArray.Create(result);
        }
    }

    /// <summary>
    /// <para>
    /// Gets or initializes a value indicating whether to ensure the 'moov atom' in an MP4 file is at the beginning of the file.</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    /// <remarks>
    /// This does not enable true streaming, but it does allow playback to begin before the entire streams are downloaded.
    /// </remarks>
    public bool ForceProgressiveDownload { get; init; }

    /// <summary>
    /// <para>
    /// Gets or initializes a value indicating whether to try to preserve unrecognized streams in the output video.</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each unrecognised stream that is not compatible with the output container format will be dropped when <see langword="true" />, or all will be dropped
    /// when <see langword="false" />.</para>
    /// <para>
    /// Unrecognized streams include attachments, subtitles, data streams, and any streams not recognized by ffmpeg. We reserve the right to recognize
    /// additional stream types in the future, such as subtitle streams.</para>
    /// <para>
    /// Some metadata might appear as unrecognized streams (e.g., as a data stream).</para>
    /// </remarks>
    public bool TryPreserveUnrecognizedStreams { get; init; }

    /// <summary>
    /// <para>
    /// Gets or initializes which metadata and thumbnails are stripped from the file.</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// Metadata includes container metadata, stream metadata, chapters, stream groups and programs; but does not include side data (including rotation
    /// info / transformation matrix), attachments, and dispositions.</para>
    /// <para>
    /// Currently stream groups and programs do not always copy correctly in preserving metadata mode.</para>
    /// <para>
    /// Also, not all "metadata" is successfully copied either, some fields may be missing, changed, or added, even in preserve mode.</para>
    /// <para>
    /// Incompatible/unrecognized metadata may be remapped on a best-effort basis, may be lost, or might cause an exception to be thrown when remuxing.
    /// </para><para>
    /// Attachments currently show up under unrecognized streams, so they are currently controlled by <see cref="TryPreserveUnrecognizedStreams" />
    /// between different container formats or re-encoding streams.</para>
    /// <para>
    /// Metadata is correctly preserved when the source file is copied as-is, but in other cases, metadata copying is subject to the aforementioned
    /// considerations.</para>
    /// <para>
    /// Some metadata might appear as unrecognized streams (e.g., as a data stream), which is controlled by
    /// <see cref="TryPreserveUnrecognizedStreams" />.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="VideoMetadataStrippingMode"/> value.</exception>
    public VideoMetadataStrippingMode MetadataStrippingMode
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the options for validating audio streams in the source video before processing. Default is
    /// <see cref="AudioStreamValidationOptions.None" />.
    /// </summary>
    /// <exception cref="ArgumentException">A minimum of the value is greater than its maximum. The message lists every problem.</exception>
    public AudioStreamValidationOptions AudioSourceValidation
    {
        get;
        init
        {
            ThrowIfProblems(value.GetProblems(), nameof(value));
            field = value;
        }
    } = AudioStreamValidationOptions.None;

    /// <summary>
    /// <para>
    /// Gets or initializes the options for validating video streams in the source video before processing.</para>
    /// <para>
    /// Default is <see cref="VideoStreamValidationOptions.None" />.</para>
    /// </summary>
    /// <exception cref="ArgumentException">A minimum of the value is greater than its maximum. The message lists every problem.</exception>
    public VideoStreamValidationOptions VideoSourceValidation
    {
        get;
        init
        {
            ThrowIfProblems(value.GetProblems(), nameof(value));
            field = value;
        }
    } = VideoStreamValidationOptions.None;

    /// <summary>
    /// <para>
    /// Gets or initializes a value indicating whether to force validation of all streams, as opposed to assuming they're valid.</para>
    /// <para>
    /// Default is <see langword="true" />.</para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// This can be useful to catch potentially invalid streams or other issues that might cause problems during playback, or potentially indicate a malicious
    /// stream (e.g., maybe some players interpret that particular invalid sequence in a problematic way), but has a significant performance impact (i.e.,
    /// slower processing) due to requiring to decode all streams, compared to assuming they're valid and using the copy codec where possible (the performance
    /// difference is lower as a percent when re-encoding is already required).</para>
    /// <para>
    /// When enabled, duration is also validated based on the actual measured duration of each stream, rather than just the claimed duration.</para>
    /// <para>
    /// It can be safe to disable this when the source video is from a trusted source, if you prefer better performance over ensuring catching potential
    /// errors.</para>
    /// </remarks>
    public bool ForceValidateAllStreams { get; init; } = true;

    /// <summary>
    /// <para>
    /// Gets or initializes a value indicating whether to remove all audio streams from the output video.</para>
    /// <para>
    /// Default is <see langword="false" />.</para>
    /// </summary>
    public bool RemoveAudioStreams { get; init; }

    /// <summary>
    /// <para>
    /// Gets or initializes the behavior for re-encoding video streams.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="StreamReencodeMode"/> value.</exception>
    public required StreamReencodeMode VideoReencodeMode
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    }

    /// <summary>
    /// <para>
    /// Gets or initializes the behavior for re-encoding audio streams.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="StreamReencodeMode"/> value.</exception>
    public required StreamReencodeMode AudioReencodeMode
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the quality to use for video encoding. Default is <see cref="VideoQuality.Medium" />.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="FulcrumFS.Videos.VideoQuality"/> value.</exception>
    public VideoQuality VideoQuality
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    } = VideoQuality.Medium;

    /// <summary>
    /// Gets or initializes the quality to use for audio encoding. Default is <see cref="AudioQuality.Medium" />.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="FulcrumFS.Videos.AudioQuality"/> value.</exception>
    public AudioQuality AudioQuality
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    } = AudioQuality.Medium;

    /// <summary>
    /// Gets or initializes the maximum bits per channel to use for video encoding.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="BitsPerChannel"/> value.</exception>
    public required BitsPerChannel MaximumBitsPerChannel
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the maximum chroma subsampling to use for video encoding.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="ChromaSubsampling"/> value.</exception>
    public required ChromaSubsampling MaximumChromaSubsampling
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    }

    /// <summary>
    /// <para>
    /// Gets or initializes the compression level to use for video encoding.</para>
    /// <para>
    /// Default is <see cref="VideoCompressionLevel.Medium" />.</para>
    /// </summary>
    /// <remarks>
    /// Does not affect quality, only affects file size and encoding speed trade-off.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="FulcrumFS.Videos.VideoCompressionLevel"/> value.</exception>
    public VideoCompressionLevel VideoCompressionLevel
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    } = VideoCompressionLevel.Medium;

    /// <summary>
    /// <para>
    /// Gets or initializes the options for resizing the video.</para>
    /// <para>
    /// If set to <see langword="null" />, the video will not be resized unless required.</para>
    /// <para>
    /// Default is <see langword="null" />.</para>
    /// </summary>
    public VideoResizeOptions? ResizeOptions { get; init; }

    /// <summary>
    /// <para>
    /// Gets or initializes the options for limiting the frames per second (FPS) of the video.</para>
    /// <para>
    /// If set to <see langword="null" />, the video will not be resampled.</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    public VideoFpsOptions? FpsOptions { get; init; }

    /// <summary>
    /// <para>
    /// Gets or initializes a value indicating whether to remap HDR to SDR for any HDR streams.</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// This uses a basic tone-mapping algorithm and may not produce optimal results for all content.</para>
    /// <para>
    /// If the video is re-encoded, it will always be converted to SDR regardless of this setting, as currently we do not support encoding to HDR.</para>
    /// </remarks>
    public bool RemapHDRToSDR { get; init; }

    /// <summary>
    /// <para>
    /// Gets or initializes the maximum number of audio channels to include in the output stream.</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    /// <remarks>
    /// If the source has more channels than this value, channels will be downmixed.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="AudioChannels"/> value.</exception>
    public AudioChannels MaxChannels
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    }

    /// <summary>
    /// <para>
    /// Gets or initializes the maximum sample rate (in Hz) for the audio stream (any rates above this will be downsampled).</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="AudioSampleRate"/> value.</exception>
    public AudioSampleRate MaxSampleRate
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    }

    /// <summary>
    /// <para>
    /// Gets or initializes a value indicating whether to force square pixels in the output video streams.</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// When set to <see langword="true" />, if the source video has non-square pixels (i.e., a sample aspect ratio different from 1:1), the video will
    /// be rescaled to have square pixels.</para>
    /// <para>
    /// When set to <see langword="false" />, scaling the video will preserve the original display aspect ratio by adjusting the pixel dimensions and
    /// sample aspect ratio accordingly.</para>
    /// </remarks>
    public bool ForceSquarePixels { get; init; }

    /// <summary>
    /// <para>
    /// Gets or initializes a value indicating whether to force progressive frames in the output video streams, as opposed to interlaced frames.</para>
    /// <para>
    /// The value comes from the preset that the options start from (<see cref="StandardizedH264AACMP4" />, <see cref="StandardizedHEVCAACMP4" /> or
    /// <see cref="Preserve" />).</para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// When set to <see langword="true" />, any interlaced video in the source will be deinterlaced.</para>
    /// <para>
    /// When set to <see langword="false" />, the original video may still be deinterlaced if deemed necessary by the processing pipeline, e.g., for
    /// scaling.</para>
    /// </remarks>
    public bool ForceProgressiveFrames { get; init; }

#if DEBUG
    // Internal property to force usage of libfdk_aac or native aac encoding for testing purposes:
    internal bool? ForceLibFDKAACUsage { get; set; }
#endif

    /// <summary>
    /// Gets or initializes the hardware acceleration mode to use for operations (such as decode or scaling). Default is
    /// <see cref="HardwareAccelerationKind.None" /> (no hardware acceleration).
    /// </summary>
    /// <remarks>
    /// <para>
    /// No hardware acceleration keeps variation between devices to a minimum.
    /// Enabling hardware acceleration allows more variation in the result to improve hardware acceleration utilisation ability.
    /// </para>
    /// <para>
    /// If you have an AMD or Intel GPU, you may want to explicitly set this to a specific mode that prioritizes your GPU, rather than
    /// <see cref="HardwareAccelerationKind.Auto" />, as it is assumed that AMD and Intel acceleration modes represent a CPU's integrated media engine instead,
    /// which would be undesirable to use over a high-power device like a GPU.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="FulcrumFS.Videos.HardwareAccelerationKind"/> value.</exception>
    public HardwareAccelerationKind HardwareAccelerationKind
    {
        get;
        init
        {
            value.ThrowIfNotDefined();
            field = value;
        }
    }
#if CUSTOM_HWACCEL_MODE_DECODEONLY
        // Note: decodeonly test builds default to DecodeOnly so that the decodeonly mode is exercised without per-test configuration.
        = HardwareAccelerationKind.DecodeOnly;
#elif CUSTOM_HWACCEL_MODE
        // Note: forced hardware acceleration test builds default to Auto so that the forced mode is exercised without per-test configuration.
        = HardwareAccelerationKind.Auto;
#else
        = HardwareAccelerationKind.None;
#endif

    private static void ThrowIfProblems(List<string> problems, string paramName)
    {
        if (problems.Count > 0)
            throw new ArgumentException(string.Join(" ", problems), paramName);
    }
}
