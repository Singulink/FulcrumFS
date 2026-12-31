using System.Net;
using Amazon.Runtime;
using Amazon.S3;

namespace FulcrumFS.Backup;

/// <summary>
/// What a request that failed means for a backup target (the plan's 10.1 and 10.11).
/// </summary>
/// <param name="Kind">What went wrong.</param>
/// <param name="CanRepeat">Whether the target makes the request again by itself.</param>
/// <param name="IsOver">Whether the request is known to be over: the service has said that nothing comes of it any more, or never got it. If not, the request
/// may have been carried out, and may still be carried out at any time.</param>
/// <param name="Reason">What went wrong in words, or <see langword="null"/> if the kind says it.</param>
internal readonly record struct S3Failure(BackupTargetErrorKind Kind, bool CanRepeat, bool IsOver, string? Reason = null)
{
    private const string NoSuchKeyCode = "NoSuchKey";
    private const string NoSuchUploadCode = "NoSuchUpload";
    private const string NoSuchBucketCode = "NoSuchBucket";
    private const string ConditionalRequestConflictCode = "ConditionalRequestConflict";

    /// <summary>
    /// Maps what a request threw. Returns <see langword="false"/> for an exception that is not a failure of a request.
    /// </summary>
    public static bool TryMap(Exception exception, out S3Failure failure)
    {
        switch (exception)
        {
            case AmazonServiceException service:
                failure = Map(service.ErrorCode, service.StatusCode);
                return true;

            // The client did not make the request. What it throws this for at an answer is only the content of a reading that has another checksum.
            case AmazonClientException:
                failure = new(
                    BackupTargetErrorKind.AccessDenied, CanRepeat: false, IsOver: true,
                    "the client could not make the request, as when it finds no credentials or cannot renew them");

                return true;

            // There was no connection yet to send the request on.
            case HttpRequestException
            {
                HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or
                    HttpRequestError.ProxyTunnelError,
            }:
                failure = new(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsOver: true);
                return true;

            // Whatever was sent and got no answer. That it was cancelled says no more than that nobody waits for the answer.
            case HttpRequestException or IOException or TimeoutException or OperationCanceledException:
                failure = new(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsOver: false);
                return true;

            default:
                failure = default;
                return false;
        }
    }

    /// <summary>
    /// Maps the error code and the status of an answer. The code decides where it is known, because an answer to a deletion of several keys has one for each
    /// key and no status, and because the completion of an upload can fail with the status of a success.
    /// </summary>
    /// <remarks>
    /// Where an answer has no code the client puts the name of its status there, such as <c>ServiceUnavailable</c>, <c>Conflict</c> or <c>NotFound</c>. A 404
    /// that does not name what is missing is no answer of a service about an object, but that of something else at its address, such as a load balancer that has
    /// lost the service.
    /// </remarks>
    public static S3Failure Map(string? code, HttpStatusCode? status)
    {
        switch (code)
        {
            case NoSuchKeyCode:
                return Final(BackupTargetErrorKind.NotFound);

            // Of one key of a deletion.
            case "NotFound" when status is null or 0:
                return Final(BackupTargetErrorKind.NotFound);

            // Not that something in the bucket is missing, which would be taken for a chain that was lost.
            case NoSuchBucketCode:
                return Final(BackupTargetErrorKind.Unreachable, "the bucket is not there");

            // The upload was completed or aborted by a request whose answer was lost, or the service has removed it. It has to be made again as a whole.
            case NoSuchUploadCode:
                return Final(BackupTargetErrorKind.Unreachable);

            case "PreconditionFailed":
                return Final(BackupTargetErrorKind.Conflict);

            // Nothing was written: another request for the key was under way, the service wants fewer requests, or the content did not arrive.
            case ConditionalRequestConflictCode or "OperationAborted" or "SlowDown" or "TooManyRequests" or "Throttling" or "ThrottlingException" or
                "RequestLimitExceeded" or "RequestTimeout" or "IncompleteBody" or "ClientDisconnect" or "Redirect" or "TemporaryRedirect":
                return Refusable();

            // The second is also what a proxy says that lost the service behind it, with a request that the service may have carried out.
            case "InternalError" or "ServiceUnavailable":
                return Unknown();

            // The content was compared with its length and checksum before it was sent, so it was damaged on its way.
            case "BadDigest" or "InvalidDigest" or "XAmzContentSHA256Mismatch" or "XAmzContentChecksumMismatch":
                return Final(BackupTargetErrorKind.Mismatch);

            case "QuotaExceeded" or "InsufficientStorage" or "StorageFull" or "XMinioStorageFull":
                return Final(BackupTargetErrorKind.OutOfSpace);

            case "ObjectLocked" or "ObjectLockedByBucketPolicy" or "InvalidObjectState" or "InvalidBucketState":
                return Final(BackupTargetErrorKind.Refused);

            case "PermanentRedirect" or "AuthorizationHeaderMalformed":
                return WrongPlace();

            case "NotImplemented":
                return Final(BackupTargetErrorKind.Unsupported);

            case "KeyTooLongError" or "InvalidObjectName":
                return Final(BackupTargetErrorKind.Unsupported, "the key is too long for the service, or has characters that it does not take");

            case "AccessDenied" or "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "ExpiredToken" or "InvalidToken" or "TokenRefreshRequired":
                return Final(BackupTargetErrorKind.AccessDenied);

            // The client takes the time of the service from the answer and signs the next request with it, unless that is switched off.
            case "RequestTimeTooSkewed" or "ExpiredRequest":
                return new(
                    BackupTargetErrorKind.AccessDenied, CanRepeat: true, IsOver: true, "the clock of this machine is too far from the time of the service");
        }

        return (int?)status switch
        {
            301 or 302 or 308 => WrongPlace(),
            307 => Refusable(),
            401 or 403 => Final(BackupTargetErrorKind.AccessDenied),
            404 => NothingThere,
            412 => Final(BackupTargetErrorKind.Conflict),
            408 or 429 => Refusable(),

            // Of the kinds of conflict only another request that was under way goes by, and those have their codes above.
            409 => string.IsNullOrEmpty(code) || code == nameof(HttpStatusCode.Conflict) ? Refusable() : Final(BackupTargetErrorKind.Refused),
            501 => Final(BackupTargetErrorKind.Unsupported),
            507 => Final(BackupTargetErrorKind.OutOfSpace),

            // A request that is wrong in a way that no repetition mends.
            >= 400 and < 500 => Final(BackupTargetErrorKind.Refused),

            _ => Unknown(),
        };

        static S3Failure Final(BackupTargetErrorKind kind, string? reason = null) => new(kind, CanRepeat: false, IsOver: true, reason);

        static S3Failure Refusable() => new(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsOver: true);

        static S3Failure Unknown() => new(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsOver: false);

        static S3Failure WrongPlace()
        {
            return Final(BackupTargetErrorKind.Refused, "the bucket is in another region or at another address than the target is set up with");
        }
    }

    /// <summary>
    /// Gets what a 404 means that does not say that an object is missing, or that answers a request which looks for none. It says nothing of what became of the
    /// request, and may be over soon.
    /// </summary>
    public static S3Failure NothingThere { get; } = new(
        BackupTargetErrorKind.Unreachable, CanRepeat: true, IsOver: false, "what answers at the address of the service does not know the request, as if no service was there");

    /// <summary>
    /// Returns <see langword="true"/> if a kind of failure says that the call has changed nothing. That is not so if one of its requests was not answered.
    /// </summary>
    /// <remarks>
    /// A conflict is not among them: where a request before it was not answered, whose object is there was looked up.
    /// </remarks>
    public static bool SaysNothingChanged(BackupTargetErrorKind kind)
    {
        return kind is not (BackupTargetErrorKind.Unreachable or BackupTargetErrorKind.LeaseLost or BackupTargetErrorKind.LeaseHeld or BackupTargetErrorKind.Conflict);
    }

    /// <summary>
    /// Creates the exception of a call that failed after one of its requests was not answered.
    /// </summary>
    public static BackupTargetException CreateOpenException(BackupTargetException exception)
    {
        return new(
            BackupTargetErrorKind.Unreachable,
            $"{exception.Message} A request before that got no answer, so whether it was carried out is not known.", exception);
    }

    /// <summary>
    /// Returns <see langword="true"/> if the service has said that there is no such object, and not that there is no such bucket or nothing that is known.
    /// </summary>
    public static bool IsMissingObject(Exception exception) => exception is AmazonServiceException { ErrorCode: NoSuchKeyCode };

    /// <summary>
    /// Returns <see langword="true"/> if the service has said that there is no such upload: it was completed or aborted.
    /// </summary>
    public static bool IsMissingUpload(BackupTargetException exception) => exception.InnerException is AmazonServiceException { ErrorCode: NoSuchUploadCode };

    /// <inheritdoc cref="IsMissingObject(Exception)"/>
    public static bool IsMissingObject(BackupTargetException exception) => exception.InnerException is { } inner && IsMissingObject(inner);

    /// <summary>
    /// Returns <see langword="true"/> if a request for one of an upload's steps failed in a way that needs the whole upload to be made again.
    /// </summary>
    public static bool IsUploadLost(BackupTargetException exception)
    {
        return exception.Kind is BackupTargetErrorKind.Unreachable && exception.InnerException is
            AmazonS3Exception { ErrorCode: NoSuchUploadCode or ConditionalRequestConflictCode } or AmazonS3Exception { StatusCode: HttpStatusCode.Conflict };
    }

    /// <summary>
    /// Returns <see langword="true"/> if there is nothing at the offset that a reading began at.
    /// </summary>
    public static bool IsOutOfRange(BackupTargetException exception)
    {
        return exception.InnerException is AmazonS3Exception { StatusCode: HttpStatusCode.RequestedRangeNotSatisfiable };
    }

    /// <summary>
    /// Creates the exception that a caller of the target gets.
    /// </summary>
    public BackupTargetException CreateException(string what, Exception? exception)
    {
        string reason = Reason ?? Kind switch
        {
            BackupTargetErrorKind.NotFound => "it is not there",
            BackupTargetErrorKind.Conflict => "the condition did not hold",
            BackupTargetErrorKind.Unreachable => "the service could not be reached, did not answer in time, or is overloaded or failing",
            BackupTargetErrorKind.OutOfSpace => "the storage or the quota is full",
            BackupTargetErrorKind.AccessDenied => "the credentials are wrong or lack a right",
            BackupTargetErrorKind.Mismatch => "the content was damaged on its way",
            BackupTargetErrorKind.Unsupported => "the service does not support what backups require",
            _ => "the service refused the request",
        };

        return new(Kind, $"{what} failed: {reason}.", exception);
    }
}
