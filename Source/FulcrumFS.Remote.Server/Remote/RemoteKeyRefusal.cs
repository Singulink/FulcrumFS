namespace FulcrumFS.Remote;

/// <summary>
/// Why a key was refused, for the log of the service. A client is told only that the key is not valid.
/// </summary>
internal enum RemoteKeyRefusal
{
    /// <summary>
    /// The request has no <c>Authorization</c> header.
    /// </summary>
    Missing,

    /// <summary>
    /// The header is not <c>Bearer {id}.{secret}</c> with a secret of the form that the service makes, or there is more than one.
    /// </summary>
    Malformed,

    /// <summary>
    /// No key has the ID.
    /// </summary>
    UnknownId,

    /// <summary>
    /// The key with the ID has another secret.
    /// </summary>
    WrongSecret,
}
