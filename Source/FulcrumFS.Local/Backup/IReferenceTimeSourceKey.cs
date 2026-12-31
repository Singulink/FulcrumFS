namespace FulcrumFS.Backup;

internal interface IReferenceTimeSourceKey
{
    /// <summary>
    /// Gets a value that is equal, by <c>Equals</c> and <c>GetHashCode</c>, for two sources that ask the same servers in the same way, so that they share one
    /// validation in the process.
    /// </summary>
    object ValidationKey { get; }
}
