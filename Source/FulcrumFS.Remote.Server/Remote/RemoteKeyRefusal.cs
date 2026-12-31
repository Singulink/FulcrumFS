namespace FulcrumFS.Remote;

/// <summary>
/// Why a request was refused, for the log of the service. A client is told of the first four only that the key is not valid.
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

    /// <summary>
    /// The key is valid and does not reach what the request is for.
    /// </summary>
    WrongArea,

    /// <summary>
    /// The key does not have the right that the endpoint needs.
    /// </summary>
    RightMissing,
}
