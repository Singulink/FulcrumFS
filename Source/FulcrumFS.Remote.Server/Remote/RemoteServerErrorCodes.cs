namespace FulcrumFS.Remote;

/// <summary>
/// The error codes of the FulcrumFS service, which its clients go by. They are part of the contract between the two.
/// </summary>
internal static class RemoteServerErrorCodes
{
    /// <summary>
    /// The request has no key, or one that is not valid (401). It does not say which. The code <c>sign-in-required</c> of the HTTP library means that the
    /// session of a user has ended, and is not used.
    /// </summary>
    public const string AccessKeyInvalid = "access-key-invalid";

    /// <summary>
    /// The key is valid and does not reach the area that the request is for (403), which may not exist.
    /// </summary>
    public const string AccessKeyWrongArea = "access-key-wrong-area";

    /// <summary>
    /// The key reaches the area and lacks the right that the request needs (403).
    /// </summary>
    public const string AccessKeyRightMissing = "access-key-right-missing";
}
