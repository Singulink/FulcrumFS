using System.Net;
using Amazon.Runtime;
using Amazon.S3;

namespace FulcrumFS.Backup;

/// <summary>
/// What a request that failed means for a backup target (the plan's 10.1 and 10.11).
/// </summary>
/// <param name="Kind">What went wrong.</param>
/// <param name="CanRepeat">Whether the target makes the request again by itself.</param>
/// <param name="IsAnswered">Whether the service has said that it is done with the request. If not, the request may have been carried out, and may still be
/// carried out at any time.</param>
internal readonly record struct S3Failure(BackupTargetErrorKind Kind, bool CanRepeat, bool IsAnswered)
{
    private const string NoSuchKeyCode = "NoSuchKey";
    private const string NoSuchUploadCode = "NoSuchUpload";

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

            // Whatever the client could not send or got no answer to. That it was cancelled says no more than that nobody waits for the answer.
            case AmazonClientException or HttpRequestException or IOException or TimeoutException or OperationCanceledException:
                failure = new(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsAnswered: false);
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
    public static S3Failure Map(string? code, HttpStatusCode? status)
    {
        switch (code)
        {
            case NoSuchKeyCode or "NoSuchBucket":
                return Final(BackupTargetErrorKind.NotFound);

            // The upload was completed or aborted by a request whose answer was lost, or the service has removed it. It has to be made again as a whole.
            case NoSuchUploadCode:
                return Final(BackupTargetErrorKind.Unreachable);

            case "PreconditionFailed":
                return Final(BackupTargetErrorKind.Conflict);

            // Nothing was written: another request for the key was under way, the service wants fewer requests, or the content did not arrive.
            case "ConditionalRequestConflict" or "OperationAborted" or "SlowDown" or "TooManyRequests" or "ServiceUnavailable" or "Throttling" or
                "ThrottlingException" or "RequestLimitExceeded" or "RequestTimeout" or "IncompleteBody":
                return Refusable();

            case "InternalError":
                return Unknown();

            // The content was compared with its length and checksum before it was sent, so it was damaged on its way.
            case "BadDigest" or "InvalidDigest" or "XAmzContentSHA256Mismatch" or "XAmzContentChecksumMismatch":
                return Final(BackupTargetErrorKind.Mismatch);

            case "QuotaExceeded" or "InsufficientStorage" or "StorageFull" or "XMinioStorageFull":
                return Final(BackupTargetErrorKind.OutOfSpace);

            case "ObjectLocked" or "ObjectLockedByBucketPolicy" or "InvalidObjectState":
                return Final(BackupTargetErrorKind.Refused);

            case "NotImplemented":
                return Final(BackupTargetErrorKind.Unsupported);

            case "AccessDenied" or "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "ExpiredToken" or "InvalidToken" or "RequestTimeTooSkewed":
                return Final(BackupTargetErrorKind.AccessDenied);
        }

        return (int?)status switch
        {
            401 or 403 => Final(BackupTargetErrorKind.AccessDenied),
            404 => Final(BackupTargetErrorKind.NotFound),
            412 => Final(BackupTargetErrorKind.Conflict),
            408 or 409 or 429 or 503 => Refusable(),
            501 => Final(BackupTargetErrorKind.Unsupported),
            507 => Final(BackupTargetErrorKind.OutOfSpace),

            // A request that is wrong in a way that no repetition mends.
            >= 400 and < 500 => Final(BackupTargetErrorKind.Refused),

            _ => Unknown(),
        };

        static S3Failure Final(BackupTargetErrorKind kind) => new(kind, CanRepeat: false, IsAnswered: true);

        static S3Failure Refusable() => new(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsAnswered: true);

        static S3Failure Unknown() => new(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsAnswered: false);
    }

    /// <summary>
    /// Returns <see langword="true"/> if the service has said that there is no such object, and not that there is no such bucket.
    /// </summary>
    public static bool IsMissingObject(Exception exception)
    {
        return exception is AmazonServiceException { StatusCode: HttpStatusCode.NotFound, ErrorCode: not ("NoSuchBucket" or NoSuchUploadCode) };
    }

    /// <summary>
    /// Returns <see langword="true"/> if a request for one of an upload's steps failed in a way that needs the whole upload to be made again.
    /// </summary>
    public static bool IsUploadLost(BackupTargetException exception)
    {
        return exception.InnerException is AmazonS3Exception { ErrorCode: NoSuchUploadCode } or AmazonS3Exception { StatusCode: HttpStatusCode.Conflict };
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
        string reason = Kind switch
        {
            BackupTargetErrorKind.NotFound => "it or its bucket is not there",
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
