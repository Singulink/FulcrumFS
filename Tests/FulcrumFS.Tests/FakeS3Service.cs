using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Amazon.Runtime;
using Amazon.S3;
using FulcrumFS.Backup;

namespace FulcrumFS;

// An S3-style service in memory, behind the HTTP client of the S3 SDK: what a target sends and what it makes of the answers goes through the SDK, as with a
// real service. It has the requests that S3BackupTarget uses and nothing else, one bucket, conditional writes that are atomic, and listings that show what was
// put before. It checks the hash and the checksum of what it is sent.
//
// What a test can do: Fault has a request fail in any way that a service or a network can (see FakeS3Fault), DeleteError has single keys of a deletion fail,
// and IgnoresIfNoneMatch and IgnoresIfMatch make it a service that lacks conditional writes.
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

    // Asked for every key of a deletion. A code is the error that the key fails with.
    public Func<string, string?>? DeleteError { get; set; }

    public bool IgnoresIfNoneMatch { get; set; }

    public bool IgnoresIfMatch { get; set; }

    public bool IgnoresRanges { get; set; }

    public FakeS3Request[] Requests
    {
        get {
            lock (_sync)
                return [.. _requests];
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
                break;

            case FakeS3FaultKind.LostBefore:
                throw new HttpRequestException("The connection was closed by the test before the request was carried out.");

            case FakeS3FaultKind.LostAfter:
                lock (_sync)
                    CarryOut(call);

                throw new HttpRequestException("The connection was closed by the test after the request was carried out.");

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

            case FakeS3FaultKind.Hangs:
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException();

            default:
                lock (_sync)
                    answer = CarryOut(call);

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

            case FakeS3Operation.Delete:
                return Delete(request);

            case FakeS3Operation.StartUpload:
                string uploadId = Guid.NewGuid().ToString("N");
                _uploads.Add(uploadId, new Upload(request.Key, GetMetadata(request)));
                return CreateXml(new XElement(_namespace + "InitiateMultipartUploadResult", new XElement(_namespace + "UploadId", uploadId)));

            case FakeS3Operation.UploadPart:
                if (!_uploads.TryGetValue(request.Query["uploadId"], out var upload))
                    return CreateError(HttpStatusCode.NotFound, "NoSuchUpload");

                if (FindDamage(request) is { } damage)
                    return damage;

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
        request.Headers["x-amz-content-sha256"].ShouldBe(Convert.ToHexStringLower(SHA256.HashData(request.Body)));
        byte[] checksum = Convert.FromBase64String(request.Headers["x-amz-checksum-crc32c"]);

        return Convert.ToHexStringLower(checksum) == Crc32C.Compute(request.Body).ToString("x8", CultureInfo.InvariantCulture)
            ? null
            : CreateError(HttpStatusCode.BadRequest, "BadDigest");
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

        if (FindBrokenCondition(request) is { } broken)
            return broken;

        var body = XElement.Parse(Encoding.UTF8.GetString(request.Body));
        var parts = body.Elements().Where(e => e.Name.LocalName is "Part").ToArray();
        parts.Select(p => int.Parse(GetValue(p, "PartNumber"), CultureInfo.InvariantCulture)).ShouldBe(upload.Parts.Keys);
        parts.Select(p => GetValue(p, "ETag")).ShouldBe(upload.Parts.Values.Select(CreateTag));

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

        if (entries.Length > maxKeys)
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

    private Answer Delete(FakeS3Request request)
    {
        string[] keys = request.KeysToDelete;
        keys.Length.ShouldBeInRange(1, 1000);
        var result = new XElement(_namespace + "DeleteResult");

        foreach (string key in keys)
        {
            if (DeleteError?.Invoke(key) is { } code)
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
}

internal sealed record FakeS3Request(
    FakeS3Operation Operation, string Key, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    // When it came, as a timestamp of the stopwatch.
    public long Timestamp { get; } = Stopwatch.GetTimestamp();

    public string[] KeysToDelete =>
        [.. XElement.Parse(Encoding.UTF8.GetString(Body)).Descendants().Where(e => e.Name.LocalName is "Key").Select(e => e.Value)];
}

internal enum FakeS3FaultKind
{
    // An answer with an error, and nothing is carried out.
    Answer,

    // The connection breaks before the request was carried out, or after it was.
    LostBefore,
    LostAfter,

    // The connection breaks, and the service carries the request out once the test says so.
    Late,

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

    public static FakeS3Fault Answer(int status, string code) => new(FakeS3FaultKind.Answer, (HttpStatusCode)status, code);
}
