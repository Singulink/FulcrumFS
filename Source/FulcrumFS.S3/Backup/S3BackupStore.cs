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
/// </para>
/// <para>
/// <b>Content is read into memory first,</b> a part at a time, and compared with its length and its checksum before the request that makes it visible is sent.
/// So a request can be repeated without opening the content again, and every one of them is sent with a SHA-256 in its signature and with a CRC-32C.</para>
/// </remarks>
internal sealed class S3BackupStore(IAmazonS3 client, string serviceName, string bucketName, S3BackupSettings settings)
{
    /// <summary>
    /// The number of keys that one request can delete.
    /// </summary>
    public const int MaxKeysPerDeletion = 1000;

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

    private enum RequestKind
    {
        // It changes nothing that can be seen: a reading, or a step of an upload before its completion.
        Invisible,

        Write,

        // A service can answer that the object which has to match is missing, with nothing written.
        WriteThatMustMatch,
    }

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
    /// Gets what is known of an object without its content, or <see langword="null"/> if it is missing. A bucket that is missing cannot be told from it.
    /// </summary>
    public async Task<S3ObjectHead?> TryGetHeadAsync(S3ChainUser user, string objectKey, CancellationToken cancellationToken)
    {
        return await SendAsync(user, RequestKind.Invisible, 0, $"Looking up '{objectKey}'", async ct =>
        {
            var request = new GetObjectMetadataRequest { BucketName = bucketName, Key = objectKey, ChecksumMode = ChecksumMode.ENABLED };

            try
            {
                var response = await client.GetObjectMetadataAsync(request, ct).ConfigureAwait(false);

                return new S3ObjectHead(
                    response.ETag, response.ContentLength, ParseChecksum(response.ChecksumCRC32C), response.Metadata[WriteIdMetadataKey]);
            }
            catch (AmazonS3Exception ex) when (S3Failure.IsMissingObject(ex))
            {
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);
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
            response = await SendAsync(user, RequestKind.Invisible, 0, $"Reading '{objectKey}'", ct =>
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
        var response = await SendAsync(user, RequestKind.Invisible, 0, $"Listing '{prefix}'", ct => client.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = bucketName,
            Prefix = prefix,
            Delimiter = delimiter,
            MaxKeys = settings.PageLength,
            ContinuationToken = continuationToken,
        }, ct), cancellationToken).ConfigureAwait(false);

        // The collections of the client are null if they are empty. A service that keeps its objects in directories can take the prefix for a path and list
        // what it leads to: SeaweedFS lists a whole directory if there are two separators after its name. No key that it gives then begins with the prefix.
        return new S3ListPage(
            [.. (response.S3Objects ?? []).Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))],
            [.. (response.CommonPrefixes ?? []).Where(p => p.StartsWith(prefix, StringComparison.Ordinal))],
            response.IsTruncated is true ? response.NextContinuationToken : null);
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
        if (content.Length <= settings.PartLength)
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
    /// Deletes objects. One that is missing counts as deleted.
    /// </summary>
    /// <param name="user">On whose behalf they are deleted.</param>
    /// <param name="objectKeys">The keys in the bucket, at most <see cref="MaxKeysPerDeletion"/>.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The keys that could not be deleted, with the reason.</returns>
    public async Task<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(
        S3ChainUser user, IReadOnlyCollection<string> objectKeys, CancellationToken cancellationToken)
    {
        var failures = new List<BackupDeleteFailure>();
        var remaining = objectKeys;

        for (int attempt = 1; ; attempt++)
        {
            var errors = await SendAsync(user, RequestKind.Write, 0, "A deletion", async ct =>
            {
                try
                {
                    var response = await client.DeleteObjectsAsync(new DeleteObjectsRequest
                    {
                        BucketName = bucketName,
                        Objects = [.. remaining.Select(k => new KeyVersion { Key = k })],
                        Quiet = true,
                    }, ct).ConfigureAwait(false);

                    return response.DeleteErrors ?? [];
                }
                catch (DeleteObjectsException ex)
                {
                    // Some of the keys failed, and the others were deleted.
                    return ex.Response.DeleteErrors ?? [];
                }
            }, cancellationToken).ConfigureAwait(false);

            var repeated = new List<string>();

            foreach (var error in errors)
            {
                var failure = S3Failure.Map(error.Code, null);

                if (!failure.IsAnswered)
                    user.NoteUnansweredWrite();

                if (failure.CanRepeat && attempt < MaxAttempts)
                    repeated.Add(error.Key);
                else if (error.Code is not "NoSuchKey")
                    failures.Add(new(error.Key, failure.CreateException($"Deleting '{error.Key}' ({error.Code}: {error.Message})", null)));
            }

            if (repeated.Count is 0)
                return failures;

            remaining = repeated;
            await DelayAsync(attempt, cancellationToken).ConfigureAwait(false);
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

        string tag = await SendVisibleAsync(write, length, async ct =>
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

        string uploadId = await SendAsync(write, RequestKind.Invisible, 0, $"Starting the upload of '{write.ObjectKey}'", async ct =>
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

            return await SendVisibleAsync(write, 0, async ct =>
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
            await AbortUploadAsync(write.ObjectKey, uploadId).ConfigureAwait(false);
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

            string tag = await SendAsync(write, RequestKind.Invisible, length, $"Uploading a part of '{write.ObjectKey}'", async ct =>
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

    // Removes the parts of an upload that is not going to be completed, whether or not the caller still waits. If that fails too, they are left to
    // the lifecycle rule of the bucket.
    private async Task AbortUploadAsync(string objectKey, string uploadId)
    {
        using var timeoutSource = new CancellationTokenSource(settings.RequestTimeout);

        try
        {
            await SendAsync(S3ChainUser.Anyone, RequestKind.Invisible, 0, $"Aborting the upload of '{objectKey}'", ct =>
            {
                return client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = bucketName, Key = objectKey, UploadId = uploadId }, ct);
            }, timeoutSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BackupTargetException or OperationCanceledException)
        {
        }
    }

    // Sends the request that makes an object visible. If one of its attempts was not answered and the next one finds the condition broken or the upload gone, the
    // object that is there may be the one of this put.
    private async Task<string> SendVisibleAsync(S3Write write, long length, Func<CancellationToken, Task<string>> send, CancellationToken cancellationToken)
    {
        if (write.IsPaced)
            await S3WritePacer.WaitAsync(GetProcessKey(write.ObjectKey), settings.WriteInterval, cancellationToken).ConfigureAwait(false);

        var kind = write.Condition.Kind is BackupConditionKind.MustMatch ? RequestKind.WriteThatMustMatch : RequestKind.Write;

        try
        {
            return await SendAsync(write, kind, length, $"Putting '{write.ObjectKey}'", send, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (write.HasUnansweredRequest && (ex.Kind is BackupTargetErrorKind.Conflict || S3Failure.IsUploadLost(ex)))
        {
            if (await TryGetHeadAsync(write, write.ObjectKey, cancellationToken).ConfigureAwait(false) is { } head && head.WriteId == write.Id)
                return head.Tag;

            throw;
        }
    }

    // --- Requests ---

    private async Task<T> SendAsync<T>(
        S3ChainUser user, RequestKind kind, long length, string what, Func<CancellationToken, Task<T>> send, CancellationToken cancellationToken)
    {
        var timeout = settings.RequestTimeout + TimeSpan.FromSeconds((double)length / MinBytesPerSecond);

        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            user.ThrowIfNotUsable();

            using (var attemptSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                attemptSource.CancelAfter(timeout);

                try
                {
                    return await send(attemptSource.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (S3Failure.TryMap(ex, out var failure))
                {
                    if (!failure.IsAnswered && kind is not RequestKind.Invisible)
                        user.NoteUnansweredWrite();

                    cancellationToken.ThrowIfCancellationRequested();

                    // The object that had to match was deleted. Nothing was written, and whoever asked for the write reads what is there.
                    if (kind is RequestKind.WriteThatMustMatch && S3Failure.IsMissingObject(ex))
                        failure = new(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsAnswered: true);

                    if (!failure.CanRepeat || attempt == MaxAttempts)
                        throw failure.CreateException(what, ex);
                }
            }

            await DelayAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
    }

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
}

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
