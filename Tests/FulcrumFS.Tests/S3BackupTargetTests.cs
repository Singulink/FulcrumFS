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

    // AWS documents that the completion of an upload can take several minutes. The tests set times of their own.
    [TestMethod]
    public void ACompletion_HasTenMinutes() => S3BackupSettings.Default.CompletionTimeout.ShouldBe(TimeSpan.FromMinutes(10));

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
    [DataRow(409, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(409, "ObjectLockedByBucketPolicy", BackupTargetErrorKind.Refused, 1)]
    [DataRow(409, "InvalidBucketState", BackupTargetErrorKind.Refused, 1)]
    [DataRow(409, "SomethingElse", BackupTargetErrorKind.Refused, 1)]
    [DataRow(429, "TooManyRequests", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(429, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(503, "SlowDown", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(503, "ServiceUnavailable", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(503, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(500, "InternalError", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(502, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(504, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(408, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(400, "RequestTimeout", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(400, "IncompleteBody", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(400, "ClientDisconnect", BackupTargetErrorKind.Unreachable, MaxAttempts)]
    [DataRow(301, "PermanentRedirect", BackupTargetErrorKind.Refused, 1)]
    [DataRow(400, "AuthorizationHeaderMalformed", BackupTargetErrorKind.Refused, 1)]
    [DataRow(400, "TokenRefreshRequired", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(403, "RequestTimeTooSkewed", BackupTargetErrorKind.AccessDenied, MaxAttempts)]
    [DataRow(403, "AccessDenied", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(403, "SignatureDoesNotMatch", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(400, "ExpiredToken", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(401, "", BackupTargetErrorKind.AccessDenied, 1)]
    [DataRow(404, "NoSuchBucket", BackupTargetErrorKind.Unreachable, 1)]
    [DataRow(507, "", BackupTargetErrorKind.OutOfSpace, 1)]
    [DataRow(403, "QuotaExceeded", BackupTargetErrorKind.OutOfSpace, 1)]
    [DataRow(403, "ObjectLockedByBucketPolicy", BackupTargetErrorKind.Refused, 1)]
    [DataRow(400, "InvalidRequest", BackupTargetErrorKind.Refused, 1)]
    [DataRow(405, "MethodNotAllowed", BackupTargetErrorKind.Refused, 1)]
    [DataRow(400, "BadDigest", BackupTargetErrorKind.Mismatch, 1)]
    [DataRow(501, "NotImplemented", BackupTargetErrorKind.Unsupported, 1)]
    [DataRow(400, "KeyTooLongError", BackupTargetErrorKind.Unsupported, 1)]
    [DataRow(400, "InvalidObjectName", BackupTargetErrorKind.Unsupported, 1)]
    [DataRow(404, "", BackupTargetErrorKind.Unreachable, MaxAttempts)]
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
    [DataRow(301, BackupTargetErrorKind.Refused)]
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
    [DataRow(301, "PermanentRedirect", "in another region")]
    [DataRow(403, "RequestTimeTooSkewed", "the clock of this machine")]
    [DataRow(404, "NoSuchBucket", "the bucket is not there")]
    public async Task AFailureOfTheSetup_IsSaidInWords(int status, string code, string reason)
    {
        await using var reader = await Host.GetTarget().OpenReaderAsync(Chain, Token);
        Service.Fault = _ => FakeS3Fault.Answer(status, code);
        (await Should.ThrowAsync<BackupTargetException>(async () => await ListAsync(reader, string.Empty))).Message.ShouldContain(reason);
    }

    // The client of the SDK takes the time from the answer, and signs what it sends next with it.
    [TestMethod]
    public async Task ARequestThatIsRefusedBecauseTheClockIsWrong_IsMadeAgainWithTheTimeOfTheService()
    {
        // The client remembers the difference for the name of the service.
        var target = new S3BackupTarget(FakeS3Service.BucketName, "x", new BasicAWSCredentials("key", "secret"), config =>
        {
            Service.Configure(config);
            config.ServiceURL = "http://s3-with-another-time.test";
        }, Host.Settings);

        var serviceTime = DateTimeOffset.UtcNow.AddHours(2);
        FailFirst(FakeS3Operation.List, FakeS3Fault.Answer(403, "RequestTimeTooSkewed") with { Date = serviceTime });
        await using var reader = await target.OpenReaderAsync(Chain, Token);
        (await ListAsync(reader, string.Empty)).ShouldBeEmpty();

        var times = Service.Requests.Select(r => DateTimeOffset.ParseExact(
            r.Headers["x-amz-date"], "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)).ToArray();

        times.Length.ShouldBe(2);
        times[0].ShouldBeLessThan(serviceTime.AddHours(-1));
        times[1].ShouldBeGreaterThan(serviceTime.AddHours(-1));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoAnswer_IsUnreachable(bool hangs)
    {
        // Short only where it has to run out.
        var requestTimeout = hangs ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMinutes(1);
        Host.Settings = Host.Settings with { RequestTimeout = requestTimeout };
        string key = NewKey();
        await using var reader = await Host.GetTarget().OpenReaderAsync(Chain, Token);
        Service.Fault = _ => new(hangs ? FakeS3FaultKind.Hangs : FakeS3FaultKind.LostBefore);

        long start = Stopwatch.GetTimestamp();
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await reader.TryGetInfoAsync(key, Token));

        if (hangs)
        {
            // This row shows that requests without an answer are given up, not sooner than their time allows, and that no more than the limit are made. It does not
            // show that as many are made, which the other row does: on a slow machine the time of a request can be over before it has reached the service, and
            // the delays around fewer requests can take as long.
            Stopwatch.GetElapsedTime(start).ShouldBeGreaterThan(requestTimeout * (MaxAttempts - 0.5));
            GetRequests(FakeS3Operation.Head, key).Length.ShouldBeLessThanOrEqualTo(MaxAttempts);
        }
        else
        {
            GetRequests(FakeS3Operation.Head, key).Length.ShouldBe(MaxAttempts);
        }

        // Whoever cancels gets what they asked for.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Host.Settings = Host.Settings with { RequestTimeout = TimeSpan.FromMinutes(1) };
        await using var patientReader = await Host.GetTarget().OpenReaderAsync(Chain, Token);

        if (hangs)
        {
            var reading = patientReader.TryGetInfoAsync(key, cancellation.Token).AsTask();
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => reading.WaitAsync(RepoOwnerTestHarness.Timeout));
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
                await RunClockAsync(writer, work);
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
        // With parts as long as a real service wants them this would take 50 GiB.
        Host.Settings = Host.Settings with { PartLength = 100 };
        Service.MinPartLength = 0;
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
            await RepoOwnerTestHarness.WaitUntilAsync(() => GetRequests(FakeS3Operation.UploadPart, key).Length >= 2);
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => put.WaitAsync(RepoOwnerTestHarness.Timeout));
        }
        else
        {
            await ShouldFailAsync(BackupTargetErrorKind.Mismatch, () => put.WaitAsync(RepoOwnerTestHarness.Timeout));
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

        // Nothing of it was deleted, and nothing is said to have been.
        (await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, async () => await writer.DeleteChainAsync(Token)))
            .Message.ShouldNotContain("had been deleted before");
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
        batches[^4].ShouldBe([Host.GetObjectKey(Chain, BackupChainLayout.ChainInfoFileKey)]);

        // One that must fail and one that must not show whether the service goes by the condition of the last one.
        batches[^3].ShouldHaveSingleItem().ShouldNotBe(LeaseObjectKey);
        batches[^2].ShouldBe(batches[^3]);
        batches[^1].ShouldBe([LeaseObjectKey]);
    }

    // What the service says of one key holds for that key, unless the service may have deleted it before.
    [TestMethod]
    public async Task Delete_OfAKeyWhoseOutcomeWasOpen_LeavesItOpen_AndNotThatOfTheOthers()
    {
        await using var writer = await CreateChainAsync();
        string[] keys = [NewKey(), NewKey()];
        var asked = new HashSet<string>();
        Service.DeleteError = key => key == Host.GetObjectKey(Chain, keys[0]) && asked.Add(key) ? "InternalError" : "AccessDenied";

        (await writer.DeleteAsync(keys, Token)).ToDictionary(f => f.Key, f => f.Exception.Kind).ShouldBe(
            new Dictionary<string, BackupTargetErrorKind> { [keys[0]] = BackupTargetErrorKind.Unreachable, [keys[1]] = BackupTargetErrorKind.AccessDenied },
            ignoreOrder: true);
    }

    // A service can refuse a request with this header before the content is sent, and the client sees the answer (see S3BackupTargetReview3Tests). The runtime
    // would send one for an empty object again by itself (see S3BackupTargetReview2Tests).
    [TestMethod]
    public async Task Writes_WaitToBeAskedForTheirContent_UnlessItIsEmpty()
    {
        string emptyKey = NewKey();
        await using var writer = await CreateChainAsync();
        await writer.PutAsync(emptyKey, Content(), Token);
        await writer.PutAsync(NewKey(), Content(RandomContent(Host.PartLength + 1)), Token);

        GetRequests(FakeS3Operation.Put, emptyKey).ShouldHaveSingleItem().Headers.ShouldNotContainKey("Expect");
        FakeS3Request[] others = [.. Service.Requests.Where(r => r.Body.Length > 0 && r.Operation is FakeS3Operation.Put or FakeS3Operation.UploadPart)];
        others.ShouldContain(r => r.Operation == FakeS3Operation.Put);
        others.Count(r => r.Operation == FakeS3Operation.UploadPart).ShouldBeGreaterThan(2);
        others.ShouldAllBe(r => r.Headers["Expect"] == "100-continue");
    }

    // --- Pacing ---

    // Each write is measured from right before the call that made the one before it, which cannot have begun earlier. So nothing but one call that takes as long
    // as the interval could hide that a write was not paced, and nothing makes one that was paced look as if it was not.
    [TestMethod]
    public async Task WritesOfOneKey_ArePaced_AcrossWriters()
    {
        var interval = TimeSpan.FromSeconds(3);
        await (await CreateChainAsync()).DisposeAsync();
        Host.Settings = Host.Settings with { WriteInterval = interval };

        var commitCalls = new List<long>();
        var leaseCalls = new List<long>();

        for (int i = 0; i < 2; i++)
        {
            leaseCalls.Add(Stopwatch.GetTimestamp());
            var writer = await OpenAsync();

            for (byte content = 1; content <= 2; content++)
            {
                commitCalls.Add(Stopwatch.GetTimestamp());
                await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(content), BackupCondition.None, Token);
            }

            // The end of the writer writes the lease too.
            leaseCalls.Add(Stopwatch.GetTimestamp());
            await writer.DisposeAsync();
        }

        ShouldBePaced(BackupChainLayout.ChainInfoFileKey, commitCalls);
        ShouldBePaced(S3ChainObjects.LeaseKey, leaseCalls);

        void ShouldBePaced(string key, List<long> calls)
        {
            long[] times = [.. GetRequests(FakeS3Operation.Put, key)[^calls.Count..].Select(r => r.Timestamp)];

            for (int i = 1; i < times.Length; i++)
                Stopwatch.GetElapsedTime(calls[i - 1], times[i]).ShouldBeGreaterThan(interval - TimeSpan.FromMilliseconds(100), $"{key}, {i}");
        }
    }

    // With an interval that is longer than the test may take, a single wait for it shows.
    [TestMethod]
    public async Task WritesOfOtherKeys_AreNotPaced_AndNeitherArePuts()
    {
        await (await CreateChainAsync()).DisposeAsync();
        Host.Settings = Host.Settings with { WriteInterval = 2 * RepoOwnerTestHarness.Timeout };
        var writer = await OpenAsync();

        await WriteAsync().WaitAsync(RepoOwnerTestHarness.Timeout, Token);

        // The giving up of the lease would be paced.
        await Host.InterruptAsync(Chain, writer);

        async Task WriteAsync()
        {
            for (int run = 1; run <= 20; run++)
                await writer.CommitAsync(BackupChainLayout.GetManifestKey(run), Content(1), BackupCondition.MustNotExist, Token);

            string key = NewKey();

            for (byte content = 1; content <= 2; content++)
            {
                await writer.PutAsync(key, Content(content), Token);
                await writer.FlushAsync(Token);
            }
        }
    }
}
