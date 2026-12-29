namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that is thrown when an operation cannot proceed because the repository is in a corrupted state that requires external intervention. An
/// example is a variant that has two data files in the same generation. An implementation may also report the corruption to whoever hosts the repository,
/// as the local one does through its <c>CorruptionDetected</c> event, whose <see cref="RepoCorruptionInfo.Kind"/> is the specific kind that triggered
/// this throw.
/// </summary>
public class RepoCorruptedException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoCorruptedException"/> class with the specified message.
    /// </summary>
    public RepoCorruptedException(string message) : base(message) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoCorruptedException"/> class with the specified message and inner exception.
    /// </summary>
    public RepoCorruptedException(string message, Exception? innerException) : base(message, innerException) { }
}
