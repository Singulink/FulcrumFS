using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Amazon.Runtime;
using Amazon.S3;
using FulcrumFS.Backup;

namespace FulcrumFS;

// An S3-style service in memory, behind the HTTP client of the S3 SDK: what a target sends and what it makes of the answers goes through the SDK, as with a
// real service. It has the requests that S3BackupTarget uses and nothing else, one bucket, conditional writes that are atomic, and listings that show what was
// put before. It checks the hash and the checksum of whatever it is sent, and refuses an upload whose parts a real service would refuse. A conditional write
// whose object is written by another request while it is under way is answered with 409, as AWS does it; without a Delay that is rare.
//
// What a test can do: Fault has a request fail in any way that a service or a network can (see FakeS3Fault), DeleteError has single keys of a deletion fail,
// Delay has every request take time, and IgnoresIfNoneMatch and IgnoresIfMatch make it a service that lacks conditional writes, as IgnoresConditionsOfUploads
// and IgnoresConditionsOfDeletions do for those requests alone.
internal sealed class FakeS3Service : HttpMessageHandler
{
    public const string BucketName = "bucket";

    private static readonly XNamespace _namespace = "http://s3.amazonaws.com/doc/2006-03-01/";

    private readonly Lock _sync = new();
    private readonly SortedDictionary<string, StoredObject> _objects = new(Comparer<string>.Create(CompareKeys));
    private readonly Dictionary<string, Upload> _uploads = [];
    private readonly List<FakeS3Request> _requests = [];
    private readonly List<Func<Answer>> _lateRequests = [];
    private readonly List<(Task Delay, CancellationToken CancellationToken)> _heldUp = [];
    private int _conflictCount;

    // Asked for every request before it is carried out. Null lets it through.
    public Func<FakeS3Request, FakeS3Fault?>? Fault { get; set; }

    // Asked for every request before Fault. The request is carried out once the task has ended, whether or not the client still waits for the answer. Null
    // lets it through.
    public Func<FakeS3Request, Task?>? CarryOutAfter { get; set; }

    // Whether a request waits for its task of CarryOutAfter, and the client still waits for the answer. It is false from the moment on that either ends.
    public bool IsHoldingUp
    {
        get {
            lock (_sync)
                return _heldUp.Exists(h => !h.Delay.IsCompleted && !h.CancellationToken.IsCancellationRequested);
        }
    }

    // Told of every request that comes to be carried out, which waits for the task.
    public Func<FakeS3Request, Task>? Arrived { get; set; }

    // Asked for every key of a deletion. A code is the error that the key fails with.
    public Func<string, string?>? DeleteError { get; set; }

    // How long the service needs for a request, in which others go on.
    public TimeSpan Delay { get; set; }

    // The least length of the parts of an upload other than the last one.
    public int MinPartLength { get; set; } = 5 * 1024 * 1024;

    // The number of uploads that a page of their listing has at most.
    public int UploadPageLength { get; set; } = 1000;

    public bool IgnoresIfNoneMatch { get; set; }

    public bool IgnoresIfMatch { get; set; }

    // Goes by the conditions of a put, and ignores those of the completion of an upload.
    public bool IgnoresConditionsOfUploads { get; set; }

    // Deletes an object whatever tag it was given for it, as a service does that does not know conditional deletions.
    public bool IgnoresConditionsOfDeletions { get; set; }

    // Says that a page is not the last one, and gives nothing to ask for the next one with.
    public bool GivesNoContinuationToken { get; set; }

    public bool IgnoresRanges { get; set; }

    public FakeS3Request[] Requests
    {
        get {
            lock (_sync)
                return [.. _requests];
        }
    }

    // The number of requests that the service itself has answered with a 409, without a fault.
    public int ConflictCount
    {
        get {
            lock (_sync)
                return _conflictCount;
        }
    }

    public int UploadCount
    {
        get {
            lock (_sync)
                return _uploads.Count;
        }
    }

    public string[] UploadIds
    {
        get {
            lock (_sync)
                return [.. _uploads.Keys];
        }
    }

    public string[] Keys
    {
        get {
            lock (_sync)
                return [.. _objects.Keys];
        }
    }

    // Sets up the client of a target, or one of a test, for this service.
    public void Configure(AmazonS3Config config)
    {
        config.ServiceURL = "http://s3.test";
        config.ForcePathStyle = true;
        config.HttpClientFactory = new ClientFactory(this);
    }

    public void RemoveObject(string key)
    {
        lock (_sync)
            _objects.Remove(key);
    }

    // Carries a request out, for a fault that has it answered with something else, or later than that.
    public HttpStatusCode Put(FakeS3Request request)
    {
        lock (_sync)
            return CarryOut(request).Status;
    }

    public void RemoveUpload(string uploadId)
    {
        lock (_sync)
            _uploads.Remove(uploadId);
    }

    public byte[]? GetContent(string key)
    {
        lock (_sync)
            return _objects.GetValueOrDefault(key)?.Content;
    }

    public string? GetMetadata(string key, string name)
    {
        lock (_sync)
            return _objects[key].Metadata.GetValueOrDefault("x-amz-meta-" + name);
    }

    // With a checksum that need not be that of the content.
    public void SetObject(string key, byte[] content, string? checksum = null)
    {
        lock (_sync)
            _objects[key] = new(content, CreateTag(content), [], checksum);
    }

    // Carries the requests out that a fault has delayed, in their order, as a service does that has gone on with them after their connections were closed.
    public HttpStatusCode[] CarryOutLateRequests()
    {
        lock (_sync)
        {
            HttpStatusCode[] results = [.. _lateRequests.Select(r => r().Status)];
            _lateRequests.Clear();

            return results;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var call = Parse(request, body);

        lock (_sync)
            _requests.Add(call);

        if (CarryOutAfter?.Invoke(call) is { } delay)
        {
            lock (_sync)
                _heldUp.Add((delay, cancellationToken));

            return CreateResponse(request, call, await CarryOutLaterAsync().WaitAsync(cancellationToken));
        }

        var fault = Fault?.Invoke(call);
        Answer answer;

        switch (fault?.Kind)
        {
            case FakeS3FaultKind.Answer:
                answer = CreateError(fault.Status, fault.Code);

                if (fault.Date is { } date)
                    answer.Headers["Date"] = date.ToString("r", CultureInfo.InvariantCulture);

                break;

            case FakeS3FaultKind.LostBefore:
                throw new HttpRequestException("The connection was closed by the test before the request was carried out.");

            case FakeS3FaultKind.LostAfter:
                lock (_sync)
                    CarryOut(call);

                throw new HttpRequestException("The connection was closed by the test after the request was carried out.");

            case FakeS3FaultKind.ResetAfter:
                lock (_sync)
                    CarryOut(call);

                throw new HttpRequestException(
                    "The connection was reset by the test after the request was carried out.",
                    new IOException("The connection was reset.", new SocketException((int)SocketError.ConnectionReset)));

            case FakeS3FaultKind.Late:
                lock (_sync)
                    _lateRequests.Add(() => CarryOut(call));

                throw new HttpRequestException("The connection was closed by the test, and the service goes on with the request.");

            case FakeS3FaultKind.HangsAfter:
                lock (_sync)
                    CarryOut(call);

                fault.CarriedOut.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException();

            case FakeS3FaultKind.Slow:
                // The service goes on whether or not the client still waits.
                var slowAnswer = Task.Run(async () =>
                {
                    await Task.Delay(fault.Delay);

                    lock (_sync)
                        return CarryOut(call);
                }, CancellationToken.None);

                answer = await slowAnswer.WaitAsync(cancellationToken);
                break;

            case FakeS3FaultKind.Hangs:
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException();

            default:
                StoredObject? objectAtStart;

                lock (_sync)
                    objectAtStart = _objects.GetValueOrDefault(call.Key);

                if (Arrived is { } arrived)
                    await arrived(call).WaitAsync(cancellationToken);

                if (Delay > TimeSpan.Zero)
                    await Task.Delay(Delay, cancellationToken);

                lock (_sync)
                {
                    bool isOvertaken = call.HasCondition && !ReferenceEquals(_objects.GetValueOrDefault(call.Key), objectAtStart);
                    answer = isOvertaken ? CreateError(HttpStatusCode.Conflict, "ConditionalRequestConflict") : CarryOut(call);

                    if (isOvertaken)
                        _conflictCount++;
                }

                break;
        }

        if (fault?.Kind is FakeS3FaultKind.Truncated)
            answer = answer with { Content = new TruncatedContent(answer.Body) };

        return CreateResponse(request, call, answer);

        async Task<Answer> CarryOutLaterAsync()
        {
            await delay;

            lock (_sync)
                return CarryOut(call);
        }
    }

    private static int CompareKeys(string? x, string? y) => Encoding.UTF8.GetBytes(x!).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y!));

    private static string CreateTag(byte[] content) => $"\"{Convert.ToHexStringLower(MD5.HashData(content))}\"";

    // --- HTTP ---

    private static FakeS3Request Parse(HttpRequestMessage message, byte[] body)
    {
        var uri = message.RequestUri!;
        string[] path = uri.AbsolutePath[1..].Split('/', 2);
        path[0].ShouldBe(BucketName);
        string key = path.Length > 1 ? Uri.UnescapeDataString(path[1]) : string.Empty;

        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : string.Empty);

        var headers = message.Headers.Concat(message.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);

        var operation = (message.Method.Method, key) switch
        {
            ("GET", "") when query.ContainsKey("uploads") => FakeS3Operation.ListUploads,
            ("GET", "") => FakeS3Operation.List,
            ("POST", "") when query.ContainsKey("delete") => FakeS3Operation.Delete,
            ("GET", _) => FakeS3Operation.Get,
            ("HEAD", _) => FakeS3Operation.Head,
            ("PUT", _) when query.ContainsKey("partNumber") => FakeS3Operation.UploadPart,
            ("PUT", _) => FakeS3Operation.Put,
            ("POST", _) when query.ContainsKey("uploads") => FakeS3Operation.StartUpload,
            ("POST", _) when query.ContainsKey("uploadId") => FakeS3Operation.CompleteUpload,
            ("DELETE", _) when query.ContainsKey("uploadId") => FakeS3Operation.AbortUpload,
            _ => throw new NotSupportedException($"{message.Method} {uri}"),
        };

        return new(operation, key, query, headers, body);
    }

    private static HttpResponseMessage CreateResponse(HttpRequestMessage message, FakeS3Request request, Answer answer)
    {
        var response = new HttpResponseMessage(answer.Status)
        {
            RequestMessage = message,
            Content = answer.Content ?? new ByteArrayContent(request.Operation is FakeS3Operation.Head ? [] : answer.Body),
        };

        response.Content.Headers.ContentLength = answer.Body.Length;

        foreach (var (name, value) in answer.Headers)
        {
            if (!response.Headers.TryAddWithoutValidation(name, value))
                response.Content.Headers.TryAddWithoutValidation(name, value).ShouldBeTrue(name);
        }

        return response;
    }

    private static Answer CreateError(HttpStatusCode status, string code)
    {
        return CreateXml(new XElement("Error", new XElement("Code", code), new XElement("Message", "The request failed."))) with { Status = status };
    }

    private static Answer CreateXml(XElement content) => new(HttpStatusCode.OK, Encoding.UTF8.GetBytes(content.ToString(SaveOptions.DisableFormatting)), []);

    // --- Requests, under the lock ---

    private Answer CarryOut(FakeS3Request request)
    {
        switch (request.Operation)
        {
            case FakeS3Operation.Put:
                return FindDamage(request) ?? FindBrokenCondition(request) ?? Put(
                    request.Key, new(request.Body, CreateTag(request.Body), GetMetadata(request), request.Headers.GetValueOrDefault("x-amz-checksum-crc32c")));

            case FakeS3Operation.Head or FakeS3Operation.Get:
                return Read(request);

            case FakeS3Operation.List:
                return List(request.Query);

            case FakeS3Operation.ListUploads:
                return ListUploads(request.Query);

            case FakeS3Operation.Delete:
                return Delete(request);

            case FakeS3Operation.StartUpload:
                string uploadId = Guid.NewGuid().ToString("N");
                request.Headers["x-amz-checksum-algorithm"].ShouldBe("CRC32C");
                _uploads.Add(uploadId, new Upload(request.Key, GetMetadata(request)));
                return CreateXml(new XElement(_namespace + "InitiateMultipartUploadResult", new XElement(_namespace + "UploadId", uploadId)));

            case FakeS3Operation.UploadPart:
                if (!_uploads.TryGetValue(request.Query["uploadId"], out var upload))
                    return CreateError(HttpStatusCode.NotFound, "NoSuchUpload");

                if (FindDamage(request) is { } damage)
                    return damage;

                if (request.Body.Length is 0)
                    return CreateError(HttpStatusCode.BadRequest, "EntityTooSmall");

                upload.Parts[int.Parse(request.Query["partNumber"], CultureInfo.InvariantCulture)] = request.Body;
                return new(HttpStatusCode.OK, [], new() { ["ETag"] = CreateTag(request.Body) });

            case FakeS3Operation.CompleteUpload:
                return CompleteUpload(request);

            default:
                return _uploads.Remove(request.Query["uploadId"])
                    ? new(HttpStatusCode.NoContent, [], [])
                    : CreateError(HttpStatusCode.NotFound, "NoSuchUpload");
        }
    }

    private static Dictionary<string, string> GetMetadata(FakeS3Request request)
    {
        return request.Headers.Where(h => h.Key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase)).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static Answer? FindDamage(FakeS3Request request)
    {
        // The target signs its content as a whole and gives its checksum.
        CheckHash(request);
        return request.Headers["x-amz-checksum-crc32c"] == GetChecksum(request.Body) ? null : CreateError(HttpStatusCode.BadRequest, "BadDigest");
    }

    private static void CheckHash(FakeS3Request request)
    {
        request.Headers["x-amz-content-sha256"].ShouldBe(Convert.ToHexStringLower(SHA256.HashData(request.Body)));
    }

    private static string GetChecksum(byte[] content) => FormatChecksum(Crc32C.Compute(content));

    private static string FormatChecksum(uint checksum)
    {
        byte[] bytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, checksum);

        return Convert.ToBase64String(bytes);
    }

    // The checksum that the client gives with a deletion, which is not the one that the target uses.
    private static uint ComputeCrc32(byte[] content)
    {
        uint checksum = uint.MaxValue;

        foreach (byte value in content)
        {
            checksum ^= value;

            for (int i = 0; i < 8; i++)
                checksum = (checksum >> 1) ^ ((checksum & 1) is 0 ? 0 : 0xEDB88320);
        }

        return ~checksum;
    }

    private Answer? FindBrokenCondition(FakeS3Request request)
    {
        var existing = _objects.GetValueOrDefault(request.Key);

        if (!IgnoresIfNoneMatch && request.Headers.TryGetValue("If-None-Match", out string? none))
        {
            none.ShouldBe("*");

            if (existing is not null)
                return CreateError(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
        }

        if (!IgnoresIfMatch && request.Headers.TryGetValue("If-Match", out string? tag))
        {
            if (existing is null)
                return CreateError(HttpStatusCode.NotFound, "NoSuchKey");

            if (existing.Tag != tag)
                return CreateError(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
        }

        return null;
    }

    private Answer Put(string key, StoredObject stored)
    {
        _objects[key] = stored;
        return new(HttpStatusCode.OK, [], new() { ["ETag"] = stored.Tag });
    }

    private Answer CompleteUpload(FakeS3Request request)
    {
        if (!_uploads.TryGetValue(request.Query["uploadId"], out var upload))
            return CreateError(HttpStatusCode.NotFound, "NoSuchUpload");

        if (!IgnoresConditionsOfUploads && FindBrokenCondition(request) is { } broken)
            return broken;

        CheckHash(request);
        var body = XElement.Parse(Encoding.UTF8.GetString(request.Body));
        var parts = body.Elements().Where(e => e.Name.LocalName is "Part").ToArray();
        parts.Select(p => int.Parse(GetValue(p, "PartNumber"), CultureInfo.InvariantCulture)).ShouldBe(upload.Parts.Keys);
        parts.Select(p => GetValue(p, "ETag")).ShouldBe(upload.Parts.Values.Select(CreateTag));

        // The upload was started with checksums, so each part has to come with its own.
        if (parts.Any(p => p.Elements().All(e => e.Name.LocalName is not "ChecksumCRC32C")))
            return CreateError(HttpStatusCode.BadRequest, "InvalidRequest");

        if (!parts.Select(p => GetValue(p, "ChecksumCRC32C")).SequenceEqual(upload.Parts.Values.Select(GetChecksum)))
            return CreateError(HttpStatusCode.BadRequest, "InvalidPart");

        int[] lengths = [.. upload.Parts.Values.Select(p => p.Length)];

        if (lengths[..^1].Any(l => l < MinPartLength))
            return CreateError(HttpStatusCode.BadRequest, "EntityTooSmall");

        // R2 wants all parts but the last to have one length, and the last not to be longer.
        if (lengths[..^1].Distinct().Count() > 1 || lengths[^1] > lengths[0])
            return CreateError(HttpStatusCode.BadRequest, "InvalidPart");

        byte[] tags = [.. upload.Parts.Values.SelectMany(MD5.HashData)];
        string tag = $"\"{Convert.ToHexStringLower(MD5.HashData(tags))}-{upload.Parts.Count}\"";
        _uploads.Remove(request.Query["uploadId"]);
        Put(request.Key, new([.. upload.Parts.Values.SelectMany(p => p)], tag, upload.Metadata, $"AAAAAA==-{upload.Parts.Count}"));

        return CreateXml(new XElement(_namespace + "CompleteMultipartUploadResult", new XElement(_namespace + "ETag", tag)));

        static string GetValue(XElement part, string name) => part.Elements().Single(e => e.Name.LocalName == name).Value;
    }

    private Answer Read(FakeS3Request request)
    {
        if (!_objects.TryGetValue(request.Key, out var stored))
            return CreateError(HttpStatusCode.NotFound, "NoSuchKey");

        var headers = new Dictionary<string, string>(stored.Metadata) { ["ETag"] = stored.Tag };

        if (request.Headers.ContainsKey("x-amz-checksum-mode") && stored.Checksum is { } checksum)
            headers["x-amz-checksum-crc32c"] = checksum;

        if (IgnoresRanges || !request.Headers.TryGetValue("Range", out string? range))
            return new(HttpStatusCode.OK, stored.Content, headers);

        int offset = int.Parse(range["bytes=".Length..^1], CultureInfo.InvariantCulture);

        if (offset >= stored.Content.Length)
            return CreateError(HttpStatusCode.RequestedRangeNotSatisfiable, "InvalidRange");

        headers["Content-Range"] = $"bytes {offset}-{stored.Content.Length - 1}/{stored.Content.Length}";
        return new(HttpStatusCode.PartialContent, stored.Content[offset..], headers);
    }

    private Answer List(IReadOnlyDictionary<string, string> query)
    {
        string prefix = query.GetValueOrDefault("prefix", string.Empty);
        string? delimiter = query.GetValueOrDefault("delimiter");
        string? after = query.GetValueOrDefault("continuation-token");
        int maxKeys = int.Parse(query["max-keys"], CultureInfo.InvariantCulture);

        // Keys and common prefixes count alike.
        string[] entries = [.. _objects.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => delimiter is not null && k.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal) is var i and >= 0 ? k[..(i + 1)] : k)
            .Distinct()
            .Where(k => after is null || CompareKeys(k, after) > 0)
            .Take(maxKeys + 1),];

        var result = new XElement(_namespace + "ListBucketResult", new XElement(_namespace + "IsTruncated", entries.Length > maxKeys ? "true" : "false"));

        if (entries.Length > maxKeys && !GivesNoContinuationToken)
            result.Add(new XElement(_namespace + "NextContinuationToken", entries[maxKeys - 1]));

        foreach (string entry in entries.Take(maxKeys))
        {
            if (_objects.TryGetValue(entry, out var stored))
            {
                result.Add(new XElement(
                    _namespace + "Contents",
                    new XElement(_namespace + "Key", entry),
                    new XElement(_namespace + "Size", stored.Content.Length),
                    new XElement(_namespace + "ETag", stored.Tag)));
            }
            else
            {
                result.Add(new XElement(_namespace + "CommonPrefixes", new XElement(_namespace + "Prefix", entry)));
            }
        }

        return CreateXml(result);
    }

    private Answer ListUploads(IReadOnlyDictionary<string, string> query)
    {
        string prefix = query.GetValueOrDefault("prefix", string.Empty);
        (string Key, string Id) marker = (query.GetValueOrDefault("key-marker", string.Empty), query.GetValueOrDefault("upload-id-marker", string.Empty));

        (string Key, string Id)[] uploads = [.. _uploads
            .Select(u => (u.Value.Key, Id: u.Key))
            .Where(u => u.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(u => u.Key, StringComparer.Ordinal).ThenBy(u => u.Id, StringComparer.Ordinal)
            .Where(u => string.CompareOrdinal(u.Key, marker.Key) is var c && (c > 0 || (c is 0 && string.CompareOrdinal(u.Id, marker.Id) > 0)))
            .Take(UploadPageLength + 1),];

        bool isTruncated = uploads.Length > UploadPageLength;
        var result = new XElement(_namespace + "ListMultipartUploadsResult", new XElement(_namespace + "IsTruncated", isTruncated ? "true" : "false"));

        foreach (var (key, id) in uploads.Take(UploadPageLength))
            result.Add(new XElement(_namespace + "Upload", new XElement(_namespace + "Key", key), new XElement(_namespace + "UploadId", id)));

        if (isTruncated)
        {
            result.Add(
                new XElement(_namespace + "NextKeyMarker", uploads[UploadPageLength - 1].Key),
                new XElement(_namespace + "NextUploadIdMarker", uploads[UploadPageLength - 1].Id));
        }

        return CreateXml(result);
    }

    private Answer Delete(FakeS3Request request)
    {
        CheckHash(request);

        if (request.Headers["x-amz-checksum-crc32"] != FormatChecksum(ComputeCrc32(request.Body)))
            return CreateError(HttpStatusCode.BadRequest, "BadDigest");

        var deletions = request.Deletions;
        deletions.Length.ShouldBeInRange(1, 1000);
        var result = new XElement(_namespace + "DeleteResult");

        foreach (var (key, tag) in deletions)
        {
            if ((DeleteError?.Invoke(key) ?? FindBrokenDeletion(key, tag)) is { } code)
            {
                result.Add(new XElement(
                    _namespace + "Error",
                    new XElement(_namespace + "Key", key),
                    new XElement(_namespace + "Code", code),
                    new XElement(_namespace + "Message", "The key failed.")));
            }
            else
            {
                _objects.Remove(key);
            }
        }

        return CreateXml(result);
    }

    private string? FindBrokenDeletion(string key, string? tag)
    {
        if (tag is null || IgnoresConditionsOfDeletions)
            return null;

        if (!_objects.TryGetValue(key, out var stored))
            return "NoSuchKey";

        return stored.Tag == tag ? null : "PreconditionFailed";
    }

    private sealed record StoredObject(byte[] Content, string Tag, Dictionary<string, string> Metadata, string? Checksum);

    private sealed record Upload(string Key, Dictionary<string, string> Metadata)
    {
        public SortedDictionary<int, byte[]> Parts { get; } = [];
    }

    private sealed record Answer(HttpStatusCode Status, byte[] Body, Dictionary<string, string> Headers)
    {
        public HttpContent? Content { get; init; }
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
    }

    // Gives half of the content, and then the connection breaks off.
    private sealed class TruncatedContent(byte[] content) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new BrokenStream(content[..(content.Length / 2)]));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = content.Length;
            return true;
        }

        private sealed class BrokenStream(byte[] content) : MemoryStream(content)
        {
            public override int Read(byte[] buffer, int offset, int count) => ThrowAtEnd(base.Read(buffer, offset, count));

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                return ThrowAtEnd(await base.ReadAsync(buffer, cancellationToken));
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return ThrowAtEnd(await base.ReadAsync(buffer.AsMemory(offset, count), cancellationToken));
            }

            private static int ThrowAtEnd(int read) => read > 0 ? read : throw new IOException("The connection was closed by the test.");
        }
    }
}

internal enum FakeS3Operation
{
    Put,
    Head,
    Get,
    List,
    Delete,
    StartUpload,
    UploadPart,
    CompleteUpload,
    AbortUpload,
    ListUploads,
}

internal sealed record FakeS3Request(
    FakeS3Operation Operation, string Key, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    // When it came, as a timestamp of the stopwatch.
    public long Timestamp { get; } = Stopwatch.GetTimestamp();

    public bool HasCondition => Headers.ContainsKey("If-None-Match") || Headers.ContainsKey("If-Match");

    public string[] KeysToDelete => [.. Deletions.Select(d => d.Key)];

    // The keys of a deletion with the tags that the objects must have.
    public (string Key, string? Tag)[] Deletions
    {
        get {
            var objects = XElement.Parse(Encoding.UTF8.GetString(Body)).Elements().Where(e => e.Name.LocalName is "Object");
            return [.. objects.Select(o => (GetValue(o, "Key")!, GetValue(o, "ETag")))];

            static string? GetValue(XElement element, string name) => element.Elements().SingleOrDefault(e => e.Name.LocalName == name)?.Value;
        }
    }
}

internal enum FakeS3FaultKind
{
    // An answer with an error, and nothing is carried out.
    Answer,

    // The connection breaks before the request was carried out, or after it was.
    LostBefore,
    LostAfter,

    // The same as the second, in the way that the client of the SDK takes for a connection of its pool that the service had closed.
    ResetAfter,

    // The connection breaks, and the service carries the request out once the test says so.
    Late,

    // The service needs the delay of the fault for the request, and carries it out also if the client has given it up by then.
    Slow,

    // Nothing comes back until the client gives up, without the request being carried out, or after it was.
    Hangs,
    HangsAfter,

    // The request is carried out, and the connection breaks in the middle of its answer.
    Truncated,
}

internal sealed record FakeS3Fault(FakeS3FaultKind Kind, HttpStatusCode Status = default, string Code = "")
{
    // Completes when a request of the kind HangsAfter was carried out.
    public TaskCompletionSource CarriedOut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TimeSpan Delay { get; init; }

    // The time that the service gives with an answer.
    public DateTimeOffset? Date { get; init; }

    public static FakeS3Fault Answer(int status, string code) => new(FakeS3FaultKind.Answer, (HttpStatusCode)status, code);
}
