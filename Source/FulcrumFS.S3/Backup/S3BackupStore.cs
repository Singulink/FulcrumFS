using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using Amazon.S3;
using Amazon.S3.Model;

namespace FulcrumFS.Backup;

/// <summary>
/// Sends the requests of a backup target to a bucket, repeats those that can be repeated, and turns what goes wrong into a <see cref="BackupTargetException"/>
/// (the plan's 10.11). It knows keys of the bucket and nothing of chains.
/// </summary>
/// <remarks>
/// <para>
/// <b>It repeats requests by itself, and the client does not.</b> Before each attempt it is asked whether the lease still holds, and each attempt that ends
/// with no answer is noted, because the service can still carry it out (see <see cref="S3ChainUser"/>). An attempt that the client repeats would be neither.
/// One that deletes something is only sent once the service has confirmed the lease.</para>
/// <para>
/// <b>Content is read into memory first,</b> a part at a time, and compared with its length and its checksum before the request that makes it visible is sent.
/// So a request can be repeated without opening the content again, and every one of them is sent with a SHA-256 in its signature and with a CRC-32C.</para>
/// <para>
/// <b>A failure says what became of the call and not only of its last request.</b> If one of its requests was not answered, the failure of the call is
/// <see cref="BackupTargetErrorKind.Unreachable"/>, whatever the service has said to a later one.</para>
/// </remarks>
internal sealed class S3BackupStore(IAmazonS3 client, string serviceName, string bucketName, S3BackupSettings settings)
{
    // The number of keys that one request can delete.
    private const int MaxKeysPerDeletion = 1000;

    // How often a request is made before its failure is that of the call.
    private const int MaxAttempts = 4;

    // What the services allow.
    private const int MaxParts = 10_000;

    // The parts of the longest content grow in steps of this, up to the longest that is held in memory.
    private const int PartLengthStep = 1024 * 1024;
    private const int MaxPartLength = 1024 * 1024 * 1024;

    // The slowest connection that is waited for.
    private const int MinBytesPerSecond = 64 * 1024;

    private const string WriteIdMetadataKey = "fulcrumfs-write-id";
    private const string PartLengthMetadataKey = "fulcrumfs-part-length";

    private static readonly RequestTraits _invisible = new() { IsInvisible = true };
    private static readonly RequestTraits _visible = new();

    /// <summary>
    /// Gets the settings.
    /// </summary>
    public S3BackupSettings Settings => settings;

    /// <summary>
    /// Gets what tells an object from those of every other bucket and service, for what the process remembers of it.
    /// </summary>
    public string GetProcessKey(string objectKey) => $"{serviceName}\n{bucketName}\n{objectKey}";

    // --- Reading ---

    /// <summary>
    /// Gets what is known of an object without its content, or <see langword="null"/> if it is missing.
    /// </summary>
    /// <exception cref="BackupTargetException">The bucket is missing or a listing shows the object that the look-up does not find (both
    /// <see cref="BackupTargetErrorKind.Unreachable"/>), or a request failed.</exception>
    public async Task<S3ObjectHead?> TryGetHeadAsync(S3ChainUser user, string objectKey, CancellationToken cancellationToken)
    {
        string what = $"Looking up '{objectKey}'";

        for (int attempt = 1; ; attempt++)
        {
            if (await SendAsync(user, _invisible, settings.RequestTimeout, what, LookUpAsync, cancellationToken).ConfigureAwait(false) is { } head)
                return head;

            // That answer has no content which would say what is missing: the object, the bucket, or the service behind whatever has answered. So it only counts
            // if the service has a listing in which the object is missing too.
            if (!await SendAsync(user, _invisible, settings.RequestTimeout, what, IsListedAsync, cancellationToken).ConfigureAwait(false))
                return null;

            if (attempt == MaxAttempts)
                throw (S3Failure.NothingThere with { Reason = "it is said to be missing, and a listing shows it" }).CreateException(what, null);

            await DelayAsync(attempt, cancellationToken).ConfigureAwait(false);
        }

        async Task<S3ObjectHead?> LookUpAsync(CancellationToken ct)
        {
            var request = new GetObjectMetadataRequest { BucketName = bucketName, Key = objectKey, ChecksumMode = ChecksumMode.ENABLED };

            try
            {
                var response = await client.GetObjectMetadataAsync(request, ct).ConfigureAwait(false);

                return new S3ObjectHead(
                    response.ETag, response.ContentLength, ParseChecksum(response.ChecksumCRC32C), response.Metadata[WriteIdMetadataKey]);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        // No other key that begins with the key comes before it.
        async Task<bool> IsListedAsync(CancellationToken ct)
        {
            var request = new ListObjectsV2Request { BucketName = bucketName, Prefix = objectKey, MaxKeys = 1 };
            var response = await client.ListObjectsV2Async(request, ct).ConfigureAwait(false);

            return response.S3Objects?.Exists(o => o.Key == objectKey) is true;
        }
    }

    /// <summary>
    /// Opens an object for reading from an offset.
    /// </summary>
    /// <param name="user">On whose behalf it is read.</param>
    /// <param name="objectKey">The key in the bucket.</param>
    /// <param name="key">The key that the result gets.</param>
    /// <param name="offset">Where to begin.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public async Task<BackupObjectStream> OpenReadAsync(
        S3ChainUser user, string objectKey, string key, long offset, CancellationToken cancellationToken)
    {
        GetObjectResponse response;

        try
        {
            response = await SendAsync(user, _invisible with { CanBeMissing = true }, settings.RequestTimeout, $"Reading '{objectKey}'", ct =>
            {
                var request = new GetObjectRequest { BucketName = bucketName, Key = objectKey };

                // The checksum is that of the whole object, which the client compares with what it reads.
                if (offset is 0)
                    request.ChecksumMode = ChecksumMode.ENABLED;
                else
                    request.ByteRange = new ByteRange($"bytes={offset.ToString(CultureInfo.InvariantCulture)}-");

                return client.GetObjectAsync(request, ct);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (offset > 0 && S3Failure.IsOutOfRange(ex))
        {
            // A service has no answer for the end of an object, where there is nothing to read.
            if (await TryGetHeadAsync(user, objectKey, cancellationToken).ConfigureAwait(false) is not { } head)
                throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"There is no object '{objectKey}'.", ex);

            if (head.Length == offset)
                return new BackupObjectStream(new(key, head.Length, head.Tag, head.Crc32C), Stream.Null);

            throw head.Length < offset
                ? new BackupTargetException(BackupTargetErrorKind.Mismatch, $"The object '{objectKey}' is shorter than the offset {offset}.", ex)
                : new BackupTargetException(BackupTargetErrorKind.Unreachable, $"The object '{objectKey}' was replaced while it was opened.", ex);
        }

        try
        {
            long length = offset is 0 ? response.ContentLength : GetWholeLength(response, objectKey, offset);
            var info = new BackupObjectInfo(key, length, response.ETag, offset is 0 ? ParseChecksum(response.ChecksumCRC32C) : null);

            return new BackupObjectStream(info, new S3ReadStream(objectKey, response, length - offset, settings.RequestTimeout));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets a page of a listing.
    /// </summary>
    /// <param name="user">On whose behalf it is listed.</param>
    /// <param name="prefix">What the keys begin with.</param>
    /// <param name="delimiter">What the common prefixes of keys end with, or <see langword="null"/> to list every key.</param>
    /// <param name="continuationToken">The <see cref="S3ListPage.ContinuationToken"/> of the page before, or <see langword="null"/> for the first.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public async Task<S3ListPage> ListPageAsync(
        S3ChainUser user, string prefix, string? delimiter, string? continuationToken, CancellationToken cancellationToken)
    {
        var request = new ListObjectsV2Request
        {
            BucketName = bucketName,
            Prefix = prefix,
            Delimiter = delimiter,
            MaxKeys = settings.PageLength,
            ContinuationToken = continuationToken,
        };

        var response = await SendAsync(
            user, _invisible, settings.RequestTimeout, $"Listing '{prefix}'", ct => client.ListObjectsV2Async(request, ct), cancellationToken).ConfigureAwait(false);

        string? nextToken = response.IsTruncated is true ? response.NextContinuationToken : null;

        if (response.IsTruncated is true && string.IsNullOrEmpty(nextToken))
        {
            throw new BackupTargetException(
                BackupTargetErrorKind.Unsupported, $"The service gave a part of the listing of '{prefix}' and did not say how to get the rest.");
        }

        // The collections of the client are null if they are empty. A service that keeps its objects in directories can take the prefix for a path and list
        // what it leads to: SeaweedFS lists a whole directory if there are two separators after its name. No key that it gives then begins with the prefix.
        return new S3ListPage(
            [.. (response.S3Objects ?? []).Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))],
            [.. (response.CommonPrefixes ?? []).Where(p => p.StartsWith(prefix, StringComparison.Ordinal))],
            nextToken);
    }

    // --- Writing ---

    /// <summary>
    /// Puts an object, with one request or in parts. Nothing of it can be seen before all of it is there and was found to be right.
    /// </summary>
    /// <returns>The tag of the object.</returns>
    /// <exception cref="BackupTargetException">The condition did not hold, the content has another length or checksum than was given, or a request
    /// failed.</exception>
    public async Task<string> PutAsync(S3Write write, BackupContent content, CancellationToken cancellationToken)
    {
        try
        {
            return await PutCoreAsync(write, content, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (write.HasUnansweredRequest && S3Failure.SaysNothingChanged(ex.Kind))
        {
            throw S3Failure.CreateOpenException(ex);
        }
    }

    private async Task<string> PutCoreAsync(S3Write write, BackupContent content, CancellationToken cancellationToken)
    {
        if (content.Length <= settings.PartLength && !write.IsInParts)
            return await PutWholeAsync(write, content, cancellationToken).ConfigureAwait(false);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await PutInPartsAsync(write, content, cancellationToken).ConfigureAwait(false);
            }
            catch (BackupTargetException ex) when (attempt < MaxAttempts && S3Failure.IsUploadLost(ex))
            {
                await DelayAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Deletes objects. One that is missing counts as deleted. The lease is confirmed right before each request.
    /// </summary>
    /// <param name="user">On whose behalf they are deleted.</param>
    /// <param name="objectKeys">The keys in the bucket.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The keys that could not be deleted, with the reason.</returns>
    /// <exception cref="BackupTargetException">A request failed. Its kind is that of the failure also if other objects had been deleted by then, and the message
    /// says how many.</exception>
    public async Task<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(
        S3ChainUser user, IReadOnlyCollection<string> objectKeys, CancellationToken cancellationToken)
    {
        var failures = new List<BackupDeleteFailure>();
        int endedCount = 0;

        foreach (string[] batch in objectKeys.Chunk(MaxKeysPerDeletion))
        {
            await DeleteBatchAsync(user, batch, objectKeys.Count, endedCount, failures, cancellationToken).ConfigureAwait(false);
            endedCount += batch.Length;
        }

        return failures;
    }

    private async Task DeleteBatchAsync(
        S3ChainUser user, string[] objectKeys, int totalCount, int endedCount, List<BackupDeleteFailure> failures, CancellationToken cancellationToken)
    {
        var call = new S3Call(user);
        string[] remaining = objectKeys;

        // Those that the service may have deleted although it says that they failed.
        var openKeys = new HashSet<string>(StringComparer.Ordinal);

        for (int attempt = 1; ; attempt++)
        {
            IReadOnlyList<DeleteError> errors;

            try
            {
                errors = await SendAsync(call, _visible with { NeedsConfirmation = true }, settings.RequestTimeout, "A deletion", ct =>
                {
                    return SendDeletionAsync([.. remaining.Select(k => new KeyVersion { Key = k })], ct);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (BackupTargetException ex)
            {
                int deletedCount = endedCount + objectKeys.Length - remaining.Length - failures.Count;
                var exception = (call.HasUnansweredRequest || openKeys.Count > 0) && S3Failure.SaysNothingChanged(ex.Kind) ? S3Failure.CreateOpenException(ex) : ex;

                if (deletedCount is 0 && exception == ex)
                    throw;

                throw deletedCount is 0
                    ? exception
                    : new BackupTargetException(exception.Kind, $"{exception.Message} {deletedCount} of the {totalCount} objects had been deleted before.", ex);
            }

            var repeated = new List<string>();

            foreach (var error in errors)
            {
                var failure = S3Failure.Map(error.Code, null);

                if (!failure.IsOver)
                {
                    user.NoteUnansweredWrite();
                    openKeys.Add(error.Key);
                }

                if (failure.CanRepeat && attempt < MaxAttempts)
                {
                    repeated.Add(error.Key);
                }
                else if (failure.Kind is not BackupTargetErrorKind.NotFound)
                {
                    var exception = failure.CreateException($"Deleting '{error.Key}' ({error.Code}: {error.Message})", null);
                    bool isOpen = (call.HasUnansweredRequest || openKeys.Contains(error.Key)) && S3Failure.SaysNothingChanged(failure.Kind);
                    failures.Add(new(error.Key, isOpen ? S3Failure.CreateOpenException(exception) : exception));
                }
            }

            if (repeated.Count is 0)
                return;

            remaining = [.. repeated];
            await DelayAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes an object if it has a tag, on a service with conditional deletions (see <see cref="HasConditionalDeletionAsync"/>). The lease is not confirmed.
    /// </summary>
    /// <returns><see langword="false"/> if the object has another tag, and was left as it is.</returns>
    public async Task<bool> TryDeleteAsync(S3ChainUser user, string objectKey, string tag, CancellationToken cancellationToken)
    {
        try
        {
            await DeleteOneAsync(user, _visible, new KeyVersion { Key = objectKey, ETag = tag }, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
        {
            return false;
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
        }

        return true;
    }

    /// <summary>
    /// Deletes an object, whatever it is by then. A request that was not answered is not repeated. The lease is not confirmed.
    /// </summary>
    public async Task DeleteOnceAsync(S3ChainUser user, string objectKey, CancellationToken cancellationToken)
    {
        await DeleteOneAsync(user, _visible with { IsSentOnce = true }, new KeyVersion { Key = objectKey }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds out whether the service goes by the condition of a deletion, by one that has to fail.
    /// </summary>
    /// <remarks>
    /// A service that says that the object is missing can say so of any deletion. So it is asked without the condition as well, which must succeed.
    /// </remarks>
    /// <param name="missingObjectKey">The key of an object that is never there. A service that ignores the condition has nothing to delete.</param>
    /// <param name="tag">A tag that no object has.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public async Task<bool> HasConditionalDeletionAsync(string missingObjectKey, string tag, CancellationToken cancellationToken)
    {
        try
        {
            await DeleteOneAsync(S3ChainUser.Anyone, _invisible, new KeyVersion { Key = missingObjectKey, ETag = tag }, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
        {
            return true;
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Unsupported or BackupTargetErrorKind.Refused)
        {
            // It does not know what the condition is.
            return false;
        }

        try
        {
            await DeleteOneAsync(S3ChainUser.Anyone, _invisible, new KeyVersion { Key = missingObjectKey }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
            return false;
        }
    }

    // What the answer says of the one key is the failure of the request. That the object is missing or has another tag is said of the object as it is then.
    private async Task DeleteOneAsync(S3ChainUser user, RequestTraits traits, KeyVersion key, CancellationToken cancellationToken)
    {
        var call = new S3Call(user);

        try
        {
            await SendAsync(call, traits with { CanBeMissing = true }, settings.RequestTimeout, $"Deleting '{key.Key}'", async ct =>
            {
                foreach (var error in await SendDeletionAsync([key], ct).ConfigureAwait(false))
                    throw new AmazonS3Exception(error.Message) { ErrorCode = error.Code };

                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex)
            when (call.HasUnansweredRequest && ex.Kind is not BackupTargetErrorKind.NotFound && S3Failure.SaysNothingChanged(ex.Kind))
        {
            throw S3Failure.CreateOpenException(ex);
        }
    }

    // Returns the keys that failed. The others were deleted.
    private async Task<IReadOnlyList<DeleteError>> SendDeletionAsync(List<KeyVersion> keys, CancellationToken cancellationToken)
    {
        try
        {
            var request = new DeleteObjectsRequest { BucketName = bucketName, Objects = keys, Quiet = true };
            return (await client.DeleteObjectsAsync(request, cancellationToken).ConfigureAwait(false)).DeleteErrors ?? [];
        }
        catch (DeleteObjectsException ex)
        {
            return ex.Response.DeleteErrors ?? [];
        }
    }

    private async Task<string> PutWholeAsync(S3Write write, BackupContent content, CancellationToken cancellationToken)
    {
        int length = (int)content.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        uint checksum;

        var stream = await content.Open(cancellationToken).ConfigureAwait(false);

        await using (stream.ConfigureAwait(false))
        {
            var reader = new S3ContentReader(write.ObjectKey, content, stream);
            await reader.ReadAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            await reader.CompleteAsync(cancellationToken).ConfigureAwait(false);
            checksum = Crc32C.Compute(buffer.AsSpan(0, length));
        }

        string tag = await SendVisibleAsync(write, write.RequestTimeout ?? GetTimeout(length), async ct =>
        {
            var request = new PutObjectRequest
            {
                BucketName = bucketName,
                Key = write.ObjectKey,
                InputStream = new MemoryStream(buffer, 0, length, writable: false),
                ContentType = "application/octet-stream",
                UseChunkEncoding = false,
                ChecksumCRC32C = FormatChecksum(checksum),
                IfNoneMatch = GetIfNoneMatch(write.Condition),
                IfMatch = write.Condition.Tag,
            };

            request.Metadata.Add(WriteIdMetadataKey, write.Id);
            return (await client.PutObjectAsync(request, ct).ConfigureAwait(false)).ETag;
        }, cancellationToken).ConfigureAwait(false);

        // A request that was given up can still be reading the buffer, which is then left to the garbage collector. So is that of a put that failed.
        if (!write.HasUnansweredRequest)
            ArrayPool<byte>.Shared.Return(buffer);

        return tag;
    }

    private async Task<string> PutInPartsAsync(S3Write write, BackupContent content, CancellationToken cancellationToken)
    {
        int partLength = GetPartLength(write.ObjectKey, content.Length);

        string uploadId = await SendAsync(write, _invisible, write.RequestTimeout ?? settings.RequestTimeout, $"Starting the upload of '{write.ObjectKey}'", async ct =>
        {
            var request = new InitiateMultipartUploadRequest
            {
                BucketName = bucketName,
                Key = write.ObjectKey,
                ContentType = "application/octet-stream",
                ChecksumAlgorithm = ChecksumAlgorithm.CRC32C,
            };

            request.Metadata.Add(WriteIdMetadataKey, write.Id);
            request.Metadata.Add(PartLengthMetadataKey, partLength.ToString(CultureInfo.InvariantCulture));

            return (await client.InitiateMultipartUploadAsync(request, ct).ConfigureAwait(false)).UploadId;
        }, cancellationToken).ConfigureAwait(false);

        try
        {
            var parts = await UploadPartsAsync(write, content, uploadId, partLength, cancellationToken).ConfigureAwait(false);

            return await SendVisibleAsync(write, write.RequestTimeout ?? settings.CompletionTimeout, async ct =>
            {
                var response = await client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
                {
                    BucketName = bucketName,
                    Key = write.ObjectKey,
                    UploadId = uploadId,
                    PartETags = parts,
                    IfNoneMatch = GetIfNoneMatch(write.Condition),
                    IfMatch = write.Condition.Tag,
                }, ct).ConfigureAwait(false);

                return response.ETag;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (!await TryAbortUploadAsync(write.ObjectKey, uploadId).ConfigureAwait(false) && write.HasUnansweredRequest)
                write.NoteOpenUpload();

            throw;
        }
    }

    private async Task<List<PartETag>> UploadPartsAsync(
        S3Write write, BackupContent content, string uploadId, int partLength, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(partLength);
        int unanswered = 0;
        var parts = new List<PartETag>();

        var stream = await content.Open(cancellationToken).ConfigureAwait(false);
        await using var streamDisposal = stream.ConfigureAwait(false);
        var reader = new S3ContentReader(write.ObjectKey, content, stream);

        for (long offset = 0; offset < content.Length; offset += partLength)
        {
            int length = (int)Math.Min(partLength, content.Length - offset);
            int number = parts.Count + 1;
            await reader.ReadAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);

            if (offset + length == content.Length)
                await reader.CompleteAsync(cancellationToken).ConfigureAwait(false);

            string checksum = FormatChecksum(Crc32C.Compute(buffer.AsSpan(0, length)));

            string tag = await SendAsync(write, _invisible, write.RequestTimeout ?? GetTimeout(length), $"Uploading a part of '{write.ObjectKey}'", async ct =>
            {
                unanswered++;

                var response = await client.UploadPartAsync(new UploadPartRequest
                {
                    BucketName = bucketName,
                    Key = write.ObjectKey,
                    UploadId = uploadId,
                    PartNumber = number,
                    PartSize = length,
                    InputStream = new MemoryStream(buffer, 0, length, writable: false),
                    UseChunkEncoding = false,
                    ChecksumCRC32C = checksum,
                }, ct).ConfigureAwait(false);

                unanswered--;
                return response.ETag;
            }, cancellationToken).ConfigureAwait(false);

            parts.Add(new PartETag(number, tag) { ChecksumCRC32C = checksum });
        }

        // As for the buffer of a whole object.
        if (unanswered is 0)
            ArrayPool<byte>.Shared.Return(buffer);

        return parts;
    }

    /// <summary>
    /// Gets the uploads that were neither completed nor aborted.
    /// </summary>
    /// <param name="prefix">What the keys of their objects begin with.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public async Task<IReadOnlyList<S3OpenUpload>> ListUploadsAsync(string prefix, CancellationToken cancellationToken)
    {
        var uploads = new List<S3OpenUpload>();
        string? keyMarker = null;
        string? idMarker = null;

        while (true)
        {
            var request = new ListMultipartUploadsRequest { BucketName = bucketName, Prefix = prefix, KeyMarker = keyMarker, UploadIdMarker = idMarker };

            var response = await SendAsync(
                S3ChainUser.Anyone, _invisible, settings.RequestTimeout, $"Listing the uploads of '{prefix}'",
                ct => client.ListMultipartUploadsAsync(request, ct), cancellationToken).ConfigureAwait(false);

            uploads.AddRange((response.MultipartUploads ?? []).Where(u => u.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(u => new S3OpenUpload(u.Key, u.UploadId)));

            if (response.IsTruncated is not true)
                return uploads;

            if (string.IsNullOrEmpty(response.NextKeyMarker) || (response.NextKeyMarker, response.NextUploadIdMarker) == (keyMarker, idMarker))
            {
                throw new BackupTargetException(
                    BackupTargetErrorKind.Unsupported, $"The service gave a part of the uploads of '{prefix}' and did not say how to get the rest.");
            }

            (keyMarker, idMarker) = (response.NextKeyMarker, response.NextUploadIdMarker);
        }
    }

    /// <summary>
    /// Ends an upload that is not going to be completed, and removes its parts. One that is not there any more has ended.
    /// </summary>
    public async Task AbortUploadAsync(S3OpenUpload upload, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(S3ChainUser.Anyone, _invisible, settings.RequestTimeout, $"Aborting the upload of '{upload.ObjectKey}'", ct =>
            {
                var request = new AbortMultipartUploadRequest { BucketName = bucketName, Key = upload.ObjectKey, UploadId = upload.Id };
                return client.AbortMultipartUploadAsync(request, ct);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (S3Failure.IsMissingUpload(ex))
        {
        }
    }

    // Whether or not the caller still waits. If it fails, the parts are left to the next writer that takes the chain over, or to the lifecycle rule of the bucket.
    private async Task<bool> TryAbortUploadAsync(string objectKey, string uploadId)
    {
        using var timeoutSource = new CancellationTokenSource(settings.RequestTimeout);

        try
        {
            await AbortUploadAsync(new S3OpenUpload(objectKey, uploadId), timeoutSource.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is BackupTargetException or OperationCanceledException)
        {
            return false;
        }
    }

    // Sends the request that makes an object visible. If one of its attempts was not answered and the next one finds the condition broken or the upload gone, the
    // object that is there may be the one of this put.
    private async Task<string> SendVisibleAsync(
        S3Write write, TimeSpan timeout, Func<CancellationToken, Task<string>> send, CancellationToken cancellationToken)
    {
        if (write.IsPaced)
            await S3WritePacer.WaitAsync(GetProcessKey(write.ObjectKey), settings.WriteInterval, cancellationToken).ConfigureAwait(false);

        var traits = _visible with { MustMatch = write.Condition.Kind is BackupConditionKind.MustMatch };

        try
        {
            return await SendAsync(write, traits, timeout, $"Putting '{write.ObjectKey}'", send, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (write.HasUnansweredRequest && (ex.Kind is BackupTargetErrorKind.Conflict || S3Failure.IsUploadLost(ex)))
        {
            var head = await TryGetHeadAsync(write, write.ObjectKey, cancellationToken).ConfigureAwait(false);

            if (head?.WriteId == write.Id)
                return head.Tag;

            // Whatever has broken the condition is gone, and may have been the object of this put.
            if (head is null && ex.Kind is BackupTargetErrorKind.Conflict)
                throw S3Failure.CreateOpenException(ex);

            throw;
        }
    }

    // --- Requests ---

    private async Task<T> SendAsync<T>(
        S3ChainUser user, RequestTraits traits, TimeSpan timeout, string what, Func<CancellationToken, Task<T>> send, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            user.ThrowIfNotUsable();

            if (traits.NeedsConfirmation)
                await user.ConfirmAsync(cancellationToken).ConfigureAwait(false);

            using (var attemptSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                attemptSource.CancelAfter(timeout);

                try
                {
                    return await send(attemptSource.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (S3Failure.TryMap(ex, out var failure))
                {
                    // The object that had to match was deleted, so it will never match. Nothing was written, and whoever asked for the write reads what is there.
                    if (traits.MustMatch && S3Failure.IsMissingObject(ex))
                        failure = new(BackupTargetErrorKind.Unreachable, CanRepeat: false, IsOver: true);
                    else if (failure.Kind is BackupTargetErrorKind.NotFound && !traits.CanBeMissing)
                        failure = S3Failure.NothingThere;

                    if (!failure.IsOver && !traits.IsInvisible)
                        user.NoteUnansweredWrite();

                    cancellationToken.ThrowIfCancellationRequested();

                    if (!failure.CanRepeat || (traits.IsSentOnce && !failure.IsOver) || attempt == MaxAttempts)
                        throw failure.CreateException(what, ex);
                }
            }

            await DelayAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
    }

    // Content gets more time than a request that has none.
    private TimeSpan GetTimeout(int length) => settings.RequestTimeout + TimeSpan.FromSeconds((double)length / MinBytesPerSecond);

    // Longer each time, and not the same for everybody who was turned away at once.
    private Task DelayAsync(int attempt, CancellationToken cancellationToken)
    {
        return Task.Delay(settings.RetryDelay * (1 << (attempt - 1)) * (1 + (Random.Shared.NextDouble() / 2)), cancellationToken);
    }

    private int GetPartLength(string objectKey, long length)
    {
        if (length <= (long)settings.PartLength * MaxParts)
            return settings.PartLength;

        long steps = (length / ((long)PartLengthStep * MaxParts)) + 1;

        if (steps * PartLengthStep > MaxPartLength)
            throw new BackupTargetException(BackupTargetErrorKind.Refused, $"The content of '{objectKey}' is too long to be uploaded.");

        return (int)(steps * PartLengthStep);
    }

    private static string? GetIfNoneMatch(BackupCondition condition) => condition.Kind is BackupConditionKind.MustNotExist ? "*" : null;

    // The length of the whole object is at the end of the range that the answer covers, "bytes 5-9/10".
    private static long GetWholeLength(GetObjectResponse response, string objectKey, long offset)
    {
        string? range = response.ContentRange;

        if (response.HttpStatusCode is HttpStatusCode.PartialContent && range is not null && range.StartsWith($"bytes {offset}-", StringComparison.Ordinal) &&
            long.TryParse(range.AsSpan(range.IndexOf('/') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long length))
        {
            return length;
        }

        throw new BackupTargetException(BackupTargetErrorKind.Unsupported, $"The service does not read '{objectKey}' from an offset.");
    }

    // A service writes a checksum as the base64 text of its four bytes, the highest first.
    private static string FormatChecksum(uint checksum)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, checksum);

        return Convert.ToBase64String(bytes);
    }

    // Null for the checksum of the checksums of an object's parts, which has their number after it.
    private static uint? ParseChecksum(string? text)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];

        return text is not null && Convert.TryFromBase64String(text, bytes, out int length) && length is sizeof(uint)
            ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
            : null;
    }

    private sealed record RequestTraits
    {
        // It changes nothing that can be seen: a reading, or a step of an upload before its completion.
        public bool IsInvisible { get; init; }

        // A service can answer that the object which has to match is missing, with nothing written.
        public bool MustMatch { get; init; }

        // The lease is confirmed before each attempt.
        public bool NeedsConfirmation { get; init; }

        // It is not repeated if it was not answered.
        public bool IsSentOnce { get; init; }

        // It asks for one object, which can be missing.
        public bool CanBeMissing { get; init; }
    }

    // These two wait for the service to ask for their content (Expect: 100-continue), unless it is empty. A service can refuse a request by its headers, answer
    // without reading the content and close the connection, as those on the HTTP library of Go do. A client that is sending by then finds its connection broken
    // and never sees the answer.
    //
    // The client has a request for an empty object wait as well. If its connection ends before the service has asked, the handler of the runtime sends such a
    // request again by itself, up to three times. Where content is still to come nothing was carried out, but an empty object has arrived as a whole by then, and
    // nobody would know of the other requests. Without the header the handler repeats none that has content, not even an empty one.
    //
    // The client tells the operations apart by the names of these types, so they must have those of their bases.
    private sealed class PutObjectRequest : Amazon.S3.Model.PutObjectRequest
    {
        protected override bool Expect100Continue => InputStream is { Length: > 0 };
    }

    private sealed class UploadPartRequest : Amazon.S3.Model.UploadPartRequest
    {
        protected override bool Expect100Continue => InputStream is { Length: > 0 };
    }
}

/// <summary>
/// A multipart upload that was neither completed nor aborted.
/// </summary>
/// <param name="ObjectKey">The key in the bucket of the object that it is for.</param>
/// <param name="Id">The ID that the service has given it.</param>
internal sealed record S3OpenUpload(string ObjectKey, string Id);

/// <summary>
/// What is known of an object without its content.
/// </summary>
/// <param name="Tag">The ETag.</param>
/// <param name="Length">The length in bytes.</param>
/// <param name="Crc32C">The CRC-32C of the whole content, if the service has it.</param>
/// <param name="WriteId">The <see cref="S3Write.Id"/> of the put that put it, if a backup target did.</param>
internal sealed record S3ObjectHead(string Tag, long Length, uint? Crc32C, string? WriteId);

/// <summary>
/// A page of a listing.
/// </summary>
/// <param name="Objects">The objects.</param>
/// <param name="CommonPrefixes">What the keys with a delimiter begin with, up to the delimiter.</param>
/// <param name="ContinuationToken">What asks for the next page, or <see langword="null"/> if this is the last one.</param>
internal sealed record S3ListPage(IReadOnlyList<S3Object> Objects, IReadOnlyList<string> CommonPrefixes, string? ContinuationToken);
