namespace FulcrumFS;

/// <summary>
/// Represents an exception that the add of a new file throws when its main pipeline left the source unchanged and is set to reject that.
/// </summary>
/// <remarks>
/// <para>
/// The add of a new file throws this exception when no processor of its main pipeline changed the source and the pipeline's
/// <see cref="FileProcessingPipeline.UnchangedMainSourceMode"/> is <see cref="UnchangedMainSourceMode.Throw"/>. Nothing is stored then. A variant
/// pipeline that leaves its source unchanged never ends in this exception: the variant is stored as an alias of its source.</para>
/// <para>
/// A processor reports that it made no changes through the <see cref="FileProcessingResult"/> it returns, not by throwing this exception. A processor that
/// throws it fails the add, as any other <see cref="FileProcessingException"/> does.</para>
/// </remarks>
public class FileSourceUnchangedException : FileProcessingException
{
    private const string DefaultMessage = "File processing did not result in any changes to the source file.";

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSourceUnchangedException"/> class with a default message.
    /// </summary>
    public FileSourceUnchangedException() : base(DefaultMessage)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSourceUnchangedException"/> class with a specified error message.
    /// </summary>
    public FileSourceUnchangedException(string? message) : base(message ?? DefaultMessage)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSourceUnchangedException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    public FileSourceUnchangedException(string? message, Exception? innerException) : base(message ?? DefaultMessage, innerException)
    {
    }
}
