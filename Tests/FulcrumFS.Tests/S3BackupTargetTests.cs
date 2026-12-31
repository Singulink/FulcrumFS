using System.Diagnostics;
using System.Globalization;
using Amazon.Runtime;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The requests of the S3-style target: what it makes of errors, uploads in parts, pages, batches, and the pacing of writes. What it shares with every kind of
// target is in S3BackupTargetConformanceTests, and its lease in S3BackupTargetLeaseTests.
[PrefixTestClass]
public sealed class S3BackupTargetTests : S3BackupTargetTestHarness
{
    private const int MaxAttempts = 4;

    // --- Construction ---

    [TestMethod]
    [DataRow(null, "")]
    [DataRow("", "")]
    [DataRow("a", "a/")]
    [DataRow("a/b c/", "a/b c/")]
    public void KeyPrefix_EndsWithASeparator(string? keyPrefix, string expected)
    {
        var target = new S3BackupTarget(FakeS3Service.BucketName, keyPrefix, new BasicAWSCredentials("key", "secret"), Service.Configure);

        target.KeyPrefix.ShouldBe(expected);
        target.BucketName.ShouldBe(FakeS3Service.BucketName);
    }

    [TestMethod]
    [DataRow("/")]
    [DataRow("/a")]
    [DataRow("a//b")]
    [DataRow("a//")]
    [DataRow("a/../b")]
    [DataRow(".")]
    public void KeyPrefix_ThatIsNoPath_IsRefused(string keyPrefix)
    {
        Should.Throw<ArgumentException>(
            () => new S3BackupTarget(FakeS3Service.BucketName, keyPrefix, new BasicAWSCredentials("key", "secret"), Service.Configure))
            .ParamName.ShouldBe("keyPrefix");
    }

    [TestMethod]
    public async Task KeyPrefix_KeepsTargetsInOneBucketApart()
    {
        S3BackupTarget[] targets = [.. ((string?[])["a", "a/b", null]).Select(
            p => new S3BackupTarget(FakeS3Service.BucketName, p, new BasicAWSCredentials("key", "secret"), Service.Configure, Host.Settings)),];

        for (int i = 0; i < targets.Length; i++)
        {
            await using (var writer = await targets[i].OpenWriterAsync(Chain with { ChainId = new Guid(i + 1, 0, 0, new byte[8]) }, BackupChainOpenMode.CreateIfMissing, Token))
                await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(1), BackupCondition.MustNotExist, Token);

            var chains = new List<BackupChainAddress>();

            await foreach (var chain in targets[i].ListChainsAsync(null, Token))
                chains.Add(chain);

            chains.ShouldBe([Chain with { ChainId = new Guid(i + 1, 0, 0, new byte[8]) }]);
        }

        Service.Keys.ShouldContain($"a/{Chain.RepositoryId:D}/{new Guid(1, 0, 0, new byte[8]):D}/chain.info");
    }

    // --- Errors ---

    [TestMethod]
    [DataRow(412, "PreconditionFailed", BackupTargetErrorKind.Conflict, 1)]
    [DataRow(412, "", BackupTargetErrorKind.Conflict, 1)]
    [DataRow(409, "ConditionalRequestConflict", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(409, "OperationAborted", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(429, "TooManyRequests", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(429, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(503, "SlowDown", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(503, "ServiceUnavailable", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(500, "InternalError", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(502, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(504, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(408, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(400, "RequestTimeout", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(400, "IncompleteBody", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(403, "AccessDenied", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(403, "SignatureDoesNotMatch", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(400, "ExpiredToken", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(401, "", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(404, "NoSuchBucket", BackupTargetErrorKind.NotFound, 1)]
    [DataRow(507, "", BackupTargetErrorKind.OutOfSpace, 1)]
    [DataRow(403, "QuotaExceeded", BackupTargetErrorKind.OutOfSpace, 1)]
    [DataRow(403, "ObjectLockedByBucketPolicy", BackupTargetErrorKind.Refused, 1)]
    [DataRow(400, "InvalidRequest", BackupTargetErrorKind.Refused, 1)]
    [DataRow(405, "MethodNotAllowed", BackupTargetErrorKind.Refused, 1)]
    [DataRow(400, "BadDigest", BackupTargetErrorKind.Mismatch, 1)]
    [DataRow(501, "NotImplemented", BackupTargetErrorKind.Unsupported, 1)]
    public async Task AnAnswerWithAnError_HasItsKind_AndIsAskedForAgainOnlyIfThatCanHelp(int status, string code, BackupTargetErrorKind kind, int attempts)
    {
        var fault = FakeS3Fault.Answer(status, code);
        string planKey = BackupChainLayout.GetPlanKey(1);
        string key = NewKey();

        await using var writer = await CreateChainAsync();
        Service.Fault = r => r.Key == LeaseObjectKey ? null : fault;

        (await ShouldFailAsync(kind, async () => await writer.CommitAsync(planKey, Content(1), BackupCondition.None, Token)))
            .InnerException.ShouldBeAssignableTo<AmazonServiceException>();
        GetRequests(FakeS3Operation.Put, planKey).Length.ShouldBe(attempts);

        // A put, and the readings.
        await ShouldFailAsync(kind, async () => await writer.PutAsync(key, Content(1), Token));
        await ShouldFailAsync(kind, async () => await writer.OpenReadAsync(key, 0, Token));
        await ShouldFailAsync(kind, async () => await ListAsync(writer, string.Empty));
        GetRequests(FakeS3Operation.Put, key).Length.ShouldBe(attempts);
        GetRequests(FakeS3Operation.Get, key).Length.ShouldBe(attempts);
    }

    [TestMethod]
    [DataRow(403, BackupTargetErrorKind.AccessDenied)]
    [DataRow(503, BackupTargetErrorKind.Unreachable)]
    public async Task ALookUp_HasNoCodeInItsAnswer_AndGoesByTheStatus(int status, BackupTargetErrorKind kind)
    {
        await using var reader = await Host.GetTarget().OpenReaderAsync(Chain, Token);
        (await reader.TryGetInfoAsync(NewKey(), Token)).ShouldBeNull();

        Service.Fault = _ => FakeS3Fault.Answer(status, string.Empty);
        await ShouldFailAsync(kind, async () => await reader.TryGetInfoAsync(NewKey(), Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoAnswer_IsUnreachable(bool hangs)
    {
        Host.Settings = Host.Settings with { RequestTimeout = TimeSpan.FromMilliseconds(50) };
        string key = NewKey();
        await using var reader = await Host.GetTarget().OpenReaderAsync(Chain, Token);
        Service.Fault = _ => new(hangs ? FakeS3FaultKind.Hangs : FakeS3FaultKind.LostBefore);

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await reader.TryGetInfoAsync(key, Token));
        GetRequests(FakeS3Operation.Head, key).Length.ShouldBe(MaxAttempts);

        // Whoever cancels gets what they asked for.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Host.Settings = Host.Settings with { RequestTimeout = TimeSpan.FromMinutes(1) };
        await using var patientReader = await Host.GetTarget().OpenReaderAsync(Chain, Token);

        if (hangs)
        {
            var reading = patientReader.TryGetInfoAsync(key, cancellation.Token).AsTask();
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => reading);
        }
    }

    // Whatever step fails once, the caller does not see it.
    [TestMethod]
    public async Task ARequestThatFailsOnce_IsRepeated()
    {
        foreach (var operation in Enum.GetValues<FakeS3Operation>())
        {
            foreach (var fault in (FakeS3Fault[])[FakeS3Fault.Answer(503, "SlowDown"), new(FakeS3FaultKind.LostBefore), new(FakeS3FaultKind.LostAfter)])
            {
                var chain = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());
                byte[] content = RandomContent((2 * Host.PartLength) + 1);
                string[] keys = [NewKey(), NewKey()];
                var target = Host.GetTarget();
                await using var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
                FailFirst(operation, fault);

                var work = Task.Run(async () =>
                {
                    await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(1), BackupCondition.MustNotExist, Token);
                    await writer.PutAsync(keys[0], Content(1), Token);
                    await writer.PutAsync(keys[1], Content(content), Token);
                    await writer.FlushAsync(Token);

                    (await ListAsync(writer, "files/")).ShouldBe(keys.Order(StringComparer.Ordinal));
                    (await writer.TryGetInfoAsync(keys[0], Token)).ShouldNotBeNull().Length.ShouldBe(1);
                    (await ReadAsync(writer, keys[1])).ShouldBe(content);

                    (await writer.DeleteAsync(keys, Token)).ShouldBeEmpty();
                    await writer.FlushAsync(Token);
                    await writer.DeleteChainAsync(Token);
                });

                // A request without an answer holds up what has to come after it.
                await RunClockAsync(work);
                Service.Keys.ShouldBeEmpty($"{operation}, {fault}");
                Service.UploadCount.ShouldBe(operation is FakeS3Operation.StartUpload && fault.Kind is FakeS3FaultKind.LostAfter ? 1 : 0);
                Service.Fault = null;

                // The upload whose ID was lost with its answer. A lifecycle rule removes it.
                foreach (string uploadId in Service.UploadIds)
                    Service.RemoveUpload(uploadId);
            }
        }
    }

    // --- Puts ---

    [TestMethod]
    public async Task Put_IsOneRequestUpToTheLengthOfAPart_AndAnUploadAboveIt()
    {
        int part = Host.PartLength;
        await using var writer = await CreateChainAsync();

        (int Length, int[] PartLengths)[] cases =
        [
            (0, []), (1, []), (part, []), (part + 1, [part, 1]), (2 * part, [part, part]), ((2 * part) + 1, [part, part, 1]),
        ];

        foreach (var (length, partLengths) in cases)
        {
            string key = NewKey();
            byte[] content = RandomContent(length);
            int opened = 0;

            await writer.PutAsync(key, new BackupContent(length, Crc32C.Compute(content), _ =>
            {
                opened++;
                return new(new MemoryStream(content));
            }), Token);

            GetContent(key).ShouldBe(content);
            opened.ShouldBe(1);
            GetRequests(FakeS3Operation.Put, key).Length.ShouldBe(partLengths.Length is 0 ? 1 : 0);
            GetRequests(FakeS3Operation.UploadPart, key).Select(r => r.Body.Length).ShouldBe(partLengths);
            GetRequests(FakeS3Operation.CompleteUpload, key).Length.ShouldBe(partLengths.Length is 0 ? 0 : 1);

            // The length of the parts is recorded, without which their checksum means nothing.
            string objectKey = Host.GetObjectKey(Chain, key);
            Service.GetMetadata(objectKey, "fulcrumfs-part-length").ShouldBe(partLengths.Length is 0 ? null : part.ToString(CultureInfo.InvariantCulture));

            // Only an object that was put whole has the checksum of its content.
            (await writer.TryGetInfoAsync(key, Token)).ShouldNotBeNull().Crc32C.ShouldBe(partLengths.Length is 0 ? Crc32C.Compute(content) : null);
        }

        Service.UploadCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Put_OfMoreThanTenThousandParts_HasLongerOnes()
    {
        Host.Settings = Host.Settings with { PartLength = 100 };
        string key = NewKey();
        byte[] content = RandomContent(1_500_000);

        await using var writer = await CreateChainAsync();
        await writer.PutAsync(key, Content(content), Token);

        GetContent(key).ShouldBe(content);
        GetRequests(FakeS3Operation.UploadPart, key).Select(r => r.Body.Length).ShouldBe([1 << 20, content.Length - (1 << 20)]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Put_WhoseUploadFails_LeavesNoParts(bool atItsCompletion)
    {
        var operation = atItsCompletion ? FakeS3Operation.CompleteUpload : FakeS3Operation.UploadPart;
        string key = NewKey();
        await using var writer = await CreateChainAsync();

        // The abort fails once as well.
        int aborts = 0;
        int others = 0;
        Service.Fault = r =>
            r.Operation == operation && Interlocked.Increment(ref others) > (atItsCompletion ? 0 : 1)
                ? FakeS3Fault.Answer(403, "AccessDenied")
                : r.Operation is FakeS3Operation.AbortUpload && Interlocked.Increment(ref aborts) is 1 ? FakeS3Fault.Answer(503, "SlowDown") : null;

        await ShouldFailAsync(
            BackupTargetErrorKind.AccessDenied, async () => await writer.PutAsync(key, Content(RandomContent(3 * Host.PartLength)), Token));

        Service.UploadCount.ShouldBe(0);
        GetContent(key).ShouldBeNull();
        aborts.ShouldBe(2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Put_WhoseContentFails_OrThatIsCancelled_LeavesNoParts(bool cancel)
    {
        string key = NewKey();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var writer = await CreateChainAsync();
        Service.Fault = r => cancel && r.Operation is FakeS3Operation.UploadPart && r.Query["partNumber"] is "2" ? new(FakeS3FaultKind.Hangs) : null;

        // Too short, which shows after the second part.
        int length = (3 * Host.PartLength) - (cancel ? 0 : 1);
        var put = writer.PutAsync(
            key, new BackupContent(3 * Host.PartLength, null, _ => new(new MemoryStream(RandomContent(length)))), cancellation.Token).AsTask();

        if (cancel)
        {
            while (GetRequests(FakeS3Operation.UploadPart, key).Length < 2)
                await Task.Delay(1, Token);

            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => put);
        }
        else
        {
            await ShouldFailAsync(BackupTargetErrorKind.Mismatch, () => put);
        }

        GetRequests(FakeS3Operation.UploadPart, key).Length.ShouldBe(2);
        Service.UploadCount.ShouldBe(0);
        GetContent(key).ShouldBeNull();

        // Nothing that can be seen was under way, so nothing waits for it.
        await writer.FlushAsync(Token);
    }

    // The service has removed the upload, or wants it to be made again because another request for the key was under way.
    [TestMethod]
    [DataRow(404, "NoSuchUpload")]
    [DataRow(409, "ConditionalRequestConflict")]
    public async Task Put_WhoseUploadIsGoneAtItsCompletion_IsMadeAgainAsAWhole(int status, string code)
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        byte[] content = RandomContent(Host.PartLength + 1);
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.CompleteUpload, FakeS3Fault.Answer(status, code), times: status is 409 ? MaxAttempts : 1);

        string tag = await writer.CommitAsync(planKey, Content(content), BackupCondition.MustNotExist, Token);

        GetContent(planKey).ShouldBe(content);
        (await writer.TryGetInfoAsync(planKey, Token)).ShouldNotBeNull().Tag.ShouldBe(tag);
        GetRequests(FakeS3Operation.StartUpload, planKey).Length.ShouldBe(2);
        Service.UploadCount.ShouldBe(0);
    }

    // --- Reading ---

    [TestMethod]
    public async Task Read_WhoseConnectionBreaks_IsUnreachable_AndGoesOnFromWhereItWas()
    {
        string key = NewKey();
        byte[] content = RandomContent(10_000);
        await using var writer = await CreateChainAsync();
        await writer.PutAsync(key, Content(content), Token);
        FailFirst(FakeS3Operation.Get, new(FakeS3FaultKind.Truncated));

        var read = new MemoryStream();

        await using (var stream = await writer.OpenReadAsync(key, 0, Token))
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => stream.Content.CopyToAsync(read, Token));

        read.Length.ShouldBe(content.Length / 2);
        read.Write(await ReadAsync(writer, key, read.Length));
        read.ToArray().ShouldBe(content);
    }

    [TestMethod]
    public async Task Read_OfContentThatIsNotThatOfItsChecksum_IsAMismatch()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        Service.SetObject(Host.GetObjectKey(Chain, key), [1, 2, 3], checksum: "AAAAAQ==");

        await ShouldFailAsync(BackupTargetErrorKind.Mismatch, async () => await ReadAsync(writer, key));
    }

    [TestMethod]
    public async Task Read_FromAnOffset_IsUnsupportedByAServiceThatGivesTheWholeObject()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        await writer.PutAsync(key, Content(1, 2, 3), Token);
        Service.IgnoresRanges = true;

        (await ReadAsync(writer, key)).ShouldBe([1, 2, 3]);
        await ShouldFailAsync(BackupTargetErrorKind.Unsupported, async () => await writer.OpenReadAsync(key, 1, Token));
    }

    // --- Listings ---

    [TestMethod]
    public async Task List_AsksForAPageAgainThatFailed_AndShowsOnlyKeysOfAChain()
    {
        await using var writer = await CreateChainAsync();
        string[] keys = [.. Enumerable.Range(0, (2 * Host.PageLength) + 1).Select(_ => NewKey()).Order(StringComparer.Ordinal)];

        foreach (string key in keys)
            await writer.PutAsync(key, Content(1), Token);

        // What somebody else has put in the chain's place.
        Service.SetObject(Host.GetObjectKey(Chain, "files/notes.txt"), [1]);
        Service.SetObject(Host.GetObjectKey(Chain, "files/"), []);

        int pages = 0;
        Service.Fault = r => r.Operation is FakeS3Operation.List && Interlocked.Increment(ref pages) is 2 or 4 ? FakeS3Fault.Answer(503, "SlowDown") : null;

        (await ListAsync(writer, "files/")).ShouldBe(keys);
        pages.ShouldBe(5);

        Service.Fault = null;
        (await ListAsync(writer, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey, .. keys]);
        Service.Keys.ShouldContain(LeaseObjectKey);
    }

    // --- Deletions ---

    [TestMethod]
    public async Task Delete_GoesInBatches_AndReturnsTheKeysThatFailed()
    {
        await using var writer = await CreateChainAsync();
        string[] keys = [.. Enumerable.Range(0, 2500).Select(_ => NewKey())];
        string[] denied = [keys[5], keys[1500]];
        string failing = keys[2400];
        string failingOnce = keys[10];
        var codes = denied.ToDictionary(k => Host.GetObjectKey(Chain, k), _ => "AccessDenied");
        codes.Add(Host.GetObjectKey(Chain, failing), "SlowDown");
        codes.Add(Host.GetObjectKey(Chain, failingOnce), "SlowDown");

        foreach (string key in (string[])[.. denied, failing, failingOnce, keys[0]])
            Service.SetObject(Host.GetObjectKey(Chain, key), [1]);

        Service.DeleteError = key =>
        {
            string? code = codes.GetValueOrDefault(key);

            if (key == Host.GetObjectKey(Chain, failingOnce))
                codes.Remove(key);

            return code;
        };

        var failures = await writer.DeleteAsync(keys, Token);

        failures.Select(f => (f.Key, f.Exception.Kind)).ShouldBe(
            [(denied[0], BackupTargetErrorKind.AccessDenied), (denied[1], BackupTargetErrorKind.AccessDenied), (failing, BackupTargetErrorKind.Unreachable)]);
        Service.Requests.Where(r => r.Operation is FakeS3Operation.Delete).Select(r => r.KeysToDelete.Length).ShouldBe([1000, 1, 1000, 500, 1, 1, 1]);
        (await ListAsync(writer, "files/")).ShouldBe(((string[])[.. denied, failing]).Order(StringComparer.Ordinal));

        // The chain is not removed while something of it cannot be.
        await writer.FlushAsync(Token);
        await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, async () => await writer.DeleteChainAsync(Token));
        GetContent(BackupChainLayout.ChainInfoFileKey).ShouldNotBeNull();

        Service.DeleteError = null;
        await writer.DeleteChainAsync(Token);
        Service.Keys.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task DeleteChain_RemovesWhatHasNoKeyOfAChainToo_AndChainInfoAndTheLeaseLast()
    {
        await using (var writer = await CreateChainAsync())
        {
            for (int i = 0; i < 25; i++)
                await writer.PutAsync(NewKey(), Content(1), Token);

            await writer.FlushAsync(Token);
            Service.SetObject(Host.GetObjectKey(Chain, "files/notes.txt"), [1]);
            await writer.DeleteChainAsync(Token);
        }

        Service.Keys.ShouldBeEmpty();
        string[][] batches = [.. Service.Requests.Where(r => r.Operation is FakeS3Operation.Delete).Select(r => r.KeysToDelete)];
        batches[^2].ShouldBe([Host.GetObjectKey(Chain, BackupChainLayout.ChainInfoFileKey)]);
        batches[^1].ShouldBe([LeaseObjectKey]);
    }

    // --- Pacing ---

    [TestMethod]
    public async Task Commits_OfOneKey_ArePaced_AcrossWriters_AndNothingElseIs()
    {
        var interval = TimeSpan.FromMilliseconds(300);
        await (await CreateChainAsync()).DisposeAsync();
        Host.Settings = Host.Settings with { WriteInterval = interval };

        for (int i = 0; i < 2; i++)
        {
            await using var writer = await OpenAsync();
            await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(1), BackupCondition.None, Token);
            await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(2), BackupCondition.None, Token);
        }

        // The first is that of before. The lease is written as often.
        foreach (string key in (string[])[BackupChainLayout.ChainInfoFileKey, S3ChainObjects.LeaseKey])
        {
            long[] times = GetRequests(FakeS3Operation.Put, key)[^4..].Select(r => r.Timestamp).ToArray();

            for (int i = 1; i < times.Length; i++)
                Stopwatch.GetElapsedTime(times[i - 1], times[i]).ShouldBeGreaterThan(interval - TimeSpan.FromMilliseconds(100), key);
        }

        // One key does not wait for another.
        await using var lastWriter = await OpenAsync();
        long start = Stopwatch.GetTimestamp();

        for (int run = 1; run <= 20; run++)
            await lastWriter.CommitAsync(BackupChainLayout.GetManifestKey(run), Content(1), BackupCondition.MustNotExist, Token);

        Stopwatch.GetElapsedTime(start).ShouldBeLessThan(interval * 15);
    }
}
