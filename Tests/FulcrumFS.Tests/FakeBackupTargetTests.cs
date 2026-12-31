using FulcrumFS.Backup;

namespace FulcrumFS;

// What the fake backup target can do beside the contract, which BackupTargetConformanceTests cover: errors of every kind and calls that end in the middle, a
// crash of the writer, and what the random source decides, which a seed repeats.
[PrefixTestClass]
public sealed class FakeBackupTargetTests
{
    private const string PlanKey = "backups/0000000001.plan";

    private static readonly BackupChainAddress _chain = new(Guid.NewGuid(), Guid.NewGuid());
    private static readonly string[] _keys = [.. Enumerable.Range(0, 20).Select(i => GetKey((uint)i))];

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- What the seed decides ---

    [TestMethod]
    public async Task Crash_KeepsAnyPartOfWhatWasNotFlushed_AndTheSameOneForTheSameSeed()
    {
        var outcomes = new HashSet<string>();

        for (int seed = 0; seed < 20; seed++)
        {
            string outcome = await RunAsync(seed);
            (await RunAsync(seed)).ShouldBe(outcome, $"seed {seed}");
            outcomes.Add(outcome);
        }

        outcomes.Count.ShouldBeGreaterThan(15);

        async Task<string> RunAsync(int seed)
        {
            var target = new FakeBackupTarget(seed);
            await using var writer = await CreateChainAsync(target);

            foreach (string key in _keys[..10])
                await writer.PutAsync(key, Content(1), Token);

            await writer.FlushAsync(Token);
            await writer.DeleteAsync(_keys[..5], Token);

            foreach (string key in _keys[5..])
                await writer.PutAsync(key, Content(2), Token);

            // What can be seen of the puts by now is durable. A deletion is not, and can be undone.
            var visible = target.GetObjects(_chain);
            target.CrashWriter(_chain);
            var left = target.GetObjects(_chain);

            foreach (string key in _keys[5..].Where(k => visible.TryGetValue(k, out byte[]? content) && content[0] is 2))
                left[key].ShouldBe([2]);

            left.Keys.ShouldContain(BackupChainLayout.ChainInfoFileKey);
            left.Values.ShouldAllBe(c => c.Length == 1);

            foreach (string key in _keys[5..10])
                left.Keys.ShouldContain(key);

            return string.Join(' ', _keys.Select(k => left.TryGetValue(k, out byte[]? content) ? content[0] : 0));
        }
    }

    [TestMethod]
    public async Task TwoChangesOfOneKey_WithNoFlushBetweenThem_ComeInEitherOrder()
    {
        var puts = new HashSet<byte>();
        var putsAfterADeletion = new HashSet<bool>();

        for (int seed = 0; seed < 50; seed++)
        {
            var target = new FakeBackupTarget(seed);
            await using var writer = await CreateChainAsync(target);
            await writer.PutAsync(_keys[0], Content(1), Token);
            await writer.PutAsync(_keys[0], Content(2), Token);
            await writer.PutAsync(_keys[1], Content(1), Token);
            await writer.FlushAsync(Token);
            puts.Add(target.GetObjects(_chain)[_keys[0]][0]);

            await writer.DeleteAsync([_keys[1]], Token);
            await writer.PutAsync(_keys[1], Content(2), Token);
            await writer.FlushAsync(Token);
            putsAfterADeletion.Add(target.GetObjects(_chain).ContainsKey(_keys[1]));
        }

        puts.Order().ShouldBe([(byte)1, (byte)2]);
        putsAfterADeletion.Order().ShouldBe([false, true]);
    }

    [TestMethod]
    [DataRow((int)FakeBackupVisibility.AtOnce, 20, 20)]
    [DataRow((int)FakeBackupVisibility.AtFlush, 0, 0)]
    [DataRow((int)FakeBackupVisibility.Random, 1, 19)]
    public async Task Visibility_OfWhatWasNotFlushed(int visibility, int least, int most)
    {
        var target = new FakeBackupTarget(1) { Visibility = (FakeBackupVisibility)visibility };
        await using var writer = await CreateChainAsync(target);

        await PutAllAsync(writer);
        target.GetObjects(_chain).Keys.Intersect(_keys).Count().ShouldBeInRange(least, most);
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).Keys.Intersect(_keys).Count().ShouldBe(20);

        await writer.DeleteAsync(_keys, Token);
        (20 - target.GetObjects(_chain).Keys.Intersect(_keys).Count()).ShouldBeInRange(least, most);
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).Keys.Intersect(_keys).ShouldBeEmpty();
    }

    // --- Errors ---

    [TestMethod]
    public async Task Fail_EveryKindThatACallCanHave_ComesOutOnce_WithNothingDone()
    {
        FakeBackupOperation[] operations =
        [
            FakeBackupOperation.ListChains, FakeBackupOperation.OpenReader, FakeBackupOperation.OpenWriter, FakeBackupOperation.GetInfo,
            FakeBackupOperation.List, FakeBackupOperation.OpenRead, FakeBackupOperation.Put, FakeBackupOperation.Flush, FakeBackupOperation.Commit,
            FakeBackupOperation.Delete, FakeBackupOperation.DeleteChain,
        ];

        var kinds = new HashSet<BackupTargetErrorKind>();

        foreach (var operation in operations)
        {
            foreach (var kind in Enum.GetValues<BackupTargetErrorKind>())
            {
                var target = new FakeBackupTarget(1) { Visibility = FakeBackupVisibility.AtOnce };
                var writer = await CreateChainAsync(target);
                await writer.PutAsync(_keys[0], Content(1), Token);
                await writer.FlushAsync(Token);
                await using var reader = await target.OpenReaderAsync(_chain, Token);
                var before = target.GetObjects(_chain);

                try
                {
                    target.Fail(new FakeBackupFailure(operation, kind));
                }
                catch (ArgumentException)
                {
                    // No target answers this call like that.
                    continue;
                }

                kinds.Add(kind);

                if (operation is FakeBackupOperation.OpenWriter)
                    await writer.DisposeAsync();

                await ShouldFailAsync(kind, () => CallAsync(target, reader, writer, operation));
                target.GetObjects(_chain).ShouldBe(before, $"{operation}, {kind}");

                if (kind is BackupTargetErrorKind.LeaseLost)
                {
                    writer.LeaseLost.IsCancellationRequested.ShouldBeTrue();
                    await ShouldFailAsync(kind, () => CallAsync(target, reader, writer, operation));
                }
                else
                {
                    // Made again it goes through, once what is unknown about a put has been settled.
                    await CallAsync(target, reader, writer, operation);
                }
            }
        }

        kinds.Count.ShouldBe(Enum.GetValues<BackupTargetErrorKind>().Length);
    }

    [TestMethod]
    public void Fail_WithAnErrorThatTheCallCannotHave_Throws()
    {
        var target = new FakeBackupTarget(1);

        Should.Throw<ArgumentException>(() => target.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.Conflict)));
        Should.Throw<ArgumentException>(() => target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.LeaseHeld)));
        Should.Throw<ArgumentException>(() => target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Conflict) { IsCarriedOut = true }));
        Should.Throw<ArgumentException>(() => target.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.AccessDenied) { IsCarriedOut = true }));
        Should.Throw<ArgumentException>(() => target.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.AccessDenied) { IsLate = true }));
        Should.Throw<ArgumentException>(() => target.Fail(new(FakeBackupOperation.Flush, BackupTargetErrorKind.Unreachable) { IsLate = true }));
        Should.Throw<ArgumentException>(() => target.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.Unreachable) { WaitsForCancellation = true }));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Unreachable_LeavesOpenWhetherTheCallWasCarriedOut(bool isCarriedOut)
    {
        var target = new FakeBackupTarget(1);
        await using var writer = await CreateChainAsync(target);

        // A put: the caller has to flush before it can delete anything, and then it is there or not.
        Fail(FakeBackupOperation.Put);
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(_keys[0], Content(1), Token));
        await Should.ThrowAsync<InvalidOperationException>(async () => await writer.DeleteAsync([_keys[1]], Token));
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).ContainsKey(_keys[0]).ShouldBe(isCarriedOut);
        await writer.DeleteAsync([_keys[1]], Token);

        // A flush.
        await writer.PutAsync(_keys[2], Content(1), Token);
        Fail(FakeBackupOperation.Flush);
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.FlushAsync(Token));
        await Should.ThrowAsync<InvalidOperationException>(async () => await writer.DeleteAsync([_keys[1]], Token));
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).ShouldContainKey(_keys[2]);

        // A commit, which reading back settles: what is there is the caller's own, or nothing stands in the way.
        Fail(FakeBackupOperation.Commit);
        await ShouldFailAsync(
            BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync(PlanKey, Content(7), BackupCondition.MustNotExist, Token));
        target.GetObjects(_chain).ContainsKey(PlanKey).ShouldBe(isCarriedOut);

        if (isCarriedOut)
        {
            await ShouldFailAsync(
                BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(PlanKey, Content(7), BackupCondition.MustNotExist, Token));
        }
        else
        {
            await writer.CommitAsync(PlanKey, Content(7), BackupCondition.MustNotExist, Token);
        }

        target.GetObjects(_chain)[PlanKey].ShouldBe([7]);

        // A deletion.
        Fail(FakeBackupOperation.Delete);
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteAsync([_keys[2], PlanKey], Token));
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).ContainsKey(PlanKey).ShouldBe(!isCarriedOut);
        (await writer.DeleteAsync([_keys[2], PlanKey], Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);

        // The removal of the chain.
        Fail(FakeBackupOperation.DeleteChain);
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteChainAsync(Token));
        (target.GetObjects(_chain).Count is 0).ShouldBe(isCarriedOut);
        await writer.DeleteChainAsync(Token);
        target.GetObjects(_chain).ShouldBeEmpty();
        await Should.ThrowAsync<InvalidOperationException>(async () => await writer.PutAsync(_keys[0], Content(1), Token));

        void Fail(FakeBackupOperation operation)
        {
            target.Fail(new(operation, BackupTargetErrorKind.Unreachable) { IsCarriedOut = isCarriedOut });
        }
    }

    // The request of a writer that is still alive arrives when it likes: before or after a newer one for the same key, but never after a flush.
    [TestMethod]
    public async Task LateRequest_ComesBeforeOrAfterNewerOnes_AndNeverAfterAFlush()
    {
        var puts = new HashSet<byte>();
        var commits = new HashSet<string>();

        for (int seed = 0; seed < 50; seed++)
        {
            var target = new FakeBackupTarget(seed);
            await using var writer = await CreateChainAsync(target);

            target.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.Unreachable) { IsLate = true });
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(_keys[0], Content(1), Token));
            await writer.PutAsync(_keys[0], Content(2), Token);
            await writer.FlushAsync(Token);
            puts.Add(target.GetObjects(_chain)[_keys[0]][0]);

            // Whoever reads a commit back can find nothing, and then finds it in the way when the commit is made again, which flushes first.
            target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { IsLate = true });
            await ShouldFailAsync(
                BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync(PlanKey, Content(7), BackupCondition.MustNotExist, Token));
            commits.Add(await writer.TryGetInfoAsync(PlanKey, Token) is null ? "not there" : "there");
            await ShouldFailAsync(
                BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(PlanKey, Content(8), BackupCondition.MustNotExist, Token));

            // One that comes after another commit finds that its condition does not hold.
            target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { IsLate = true });
            string tag = (await writer.TryGetInfoAsync(PlanKey, Token)).ShouldNotBeNull().Tag!;
            await ShouldFailAsync(
                BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync(PlanKey, Content(9), BackupCondition.MustMatch(tag), Token));
            target.SetObject(_chain, PlanKey, [10]);
            await writer.FlushAsync(Token);
            target.GetObjects(_chain)[PlanKey].ShouldBe([10]);

            var before = target.GetObjects(_chain);
            target.DeliverLateRequests();
            target.GetObjects(_chain).ShouldBe(before);
        }

        puts.Order().ShouldBe([(byte)1, (byte)2]);
        commits.Order().ShouldBe(["not there", "there"]);
    }

    // The lease can be lost while a call is under way that is carried out all the same.
    [TestMethod]
    public async Task LeaseLost_AfterACommitWasCarriedOut_LeavesItThere()
    {
        var target = new FakeBackupTarget(1);
        await using var writer = await CreateChainAsync(target);
        target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.LeaseLost) { IsCarriedOut = true });

        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.CommitAsync(PlanKey, Content(7), BackupCondition.MustNotExist, Token));
        writer.LeaseLost.IsCancellationRequested.ShouldBeTrue();
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.FlushAsync(Token));

        await using var next = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);
        (await next.TryGetInfoAsync(PlanKey, Token)).ShouldNotBeNull();
    }

    // The failure of one key among several says no more than that of a call: after an Unreachable the object is there, is gone, or goes later.
    [TestMethod]
    [DataRow("not carried out")]
    [DataRow("carried out")]
    [DataRow("late")]
    public async Task Delete_OneKeyWhoseOutcomeIsNotKnown_MayBeGone(string what)
    {
        var target = new FakeBackupTarget(1) { Visibility = FakeBackupVisibility.AtOnce };
        await using var writer = await CreateChainAsync(target);
        await PutAllAsync(writer);
        await writer.FlushAsync(Token);

        target.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.Unreachable)
        {
            Key = _keys[3], IsCarriedOut = what is "carried out", IsLate = what is "late",
        });

        (await writer.DeleteAsync(_keys[..5], Token)).ShouldHaveSingleItem().Key.ShouldBe(_keys[3]);
        target.GetObjects(_chain).ContainsKey(_keys[3]).ShouldBe(what is not "carried out");
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).ContainsKey(_keys[3]).ShouldBe(what is "not carried out");

        (await writer.DeleteAsync(_keys[..5], Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).ContainsKey(_keys[3]).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Call_ThatWaitsForItsCancellation_EndsWithTheDisposeOfItsWriterToo()
    {
        var target = new FakeBackupTarget(1);
        await using var writer = await CreateChainAsync(target);
        var failure = new FakeBackupFailure(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { IsCarriedOut = true, WaitsForCancellation = true };
        target.Fail(failure);

        var commit = writer.CommitAsync(PlanKey, Content(7), BackupCondition.MustNotExist, Token).AsTask();
        await failure.CarriedOut.WaitAsync(TimeSpan.FromMinutes(1), Token);
        commit.IsCompleted.ShouldBeFalse();
        await writer.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(() => commit);
        target.GetObjects(_chain)[PlanKey].ShouldBe([7]);
    }

    // --- The remote backup service ---

    // The rules that it holds a client to (the plan's 10.10), one by one. What the service does itself is held to none.
    [TestMethod]
    public async Task WriteOnce_HoldsAClientToTheRules_AndTheServiceToNone()
    {
        string group = BackupChainLayout.GetGroupKey(BackupTestSupport.MakeFile(1, 1)) + "/";
        string main = group + "$main.txt";
        string manifest = BackupChainLayout.GetManifestKey(1);
        string[] allowed = [group + "a.png", group + "b.$main.txt.alias", group + "a@1.del"];
        string[] foreign = [group + "$other", group + "a.b.rebase", group + "$deleted", group + "x.alias"];

        var target = new FakeBackupTarget(1) { IsWriteOnce = true, KeepsChecksums = true };

        await using (var writer = await CreateChainAsync(target))
        {
            // Each kind of entry can be put, and replaced if it is no main file.
            foreach (string key in (string[])[main, .. allowed, .. allowed])
                await writer.PutAsync(key, Content(1), Token);

            // Before and after its flush the main file stays as it is, and only the length and the checksum are looked at.
            for (int i = 0; i < 2; i++)
            {
                await writer.PutAsync(main, Content(1), Token);
                await writer.PutAsync(main, BackupContent.FromBytes([1], Crc32C.Compute([1])), Token);
                await writer.PutAsync(main, Content(2), Token);
                await ShouldFailAsync(
                    BackupTargetErrorKind.Refused, async () => await writer.PutAsync(main, BackupContent.FromBytes([2], Crc32C.Compute([2])), Token));
                await ShouldFailAsync(BackupTargetErrorKind.Refused, async () => await writer.PutAsync(main, BackupContent.FromBytes([1, 1]), Token));
                await writer.FlushAsync(Token);
            }

            target.GetObjects(_chain)[main].ShouldBe([1]);

            foreach (string key in foreign)
                await ShouldFailAsync(BackupTargetErrorKind.Refused, async () => await writer.PutAsync(key, Content(1), Token));

            // A manifest goes in once, and under one condition.
            await writer.CommitAsync(manifest, Content(1), BackupCondition.MustNotExist, Token);
            await ShouldFailAsync(
                BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(manifest, Content(1), BackupCondition.MustNotExist, Token));
            string tag = (await writer.TryGetInfoAsync(manifest, Token)).ShouldNotBeNull().Tag!;

            foreach (var condition in (BackupCondition[])[BackupCondition.None, BackupCondition.MustMatch(tag)])
                await ShouldFailAsync(BackupTargetErrorKind.Refused, async () => await writer.CommitAsync(manifest, Content(1), condition, Token));

            // The plan is the client's own.
            await writer.CommitAsync(PlanKey, Content(1), BackupCondition.MustNotExist, Token);
            await writer.CommitAsync(PlanKey, Content(2), BackupCondition.None, Token);

            foreach (string key in foreign)
                target.SetObject(_chain, key, []);

            var failures = await writer.DeleteAsync([main, manifest, PlanKey, .. allowed, .. foreign], Token);
            failures.Select(f => f.Key).ShouldBe([main, manifest, .. foreign]);
            failures.ShouldAllBe(f => f.Exception.Kind == BackupTargetErrorKind.Refused);
            await writer.FlushAsync(Token);
            target.GetObjects(_chain).Keys.ShouldBe([BackupChainLayout.ChainInfoFileKey, main, manifest, .. foreign], ignoreOrder: true);
            await ShouldFailAsync(BackupTargetErrorKind.Refused, async () => await writer.DeleteChainAsync(Token));
        }

        // Every breach is noted, for a test that wants to know what its caller asks for.
        target.RefusedCalls.Count(c => c.Operation is FakeBackupOperation.DeleteKey).ShouldBe(2 + foreign.Length);
        target.RefusedCalls.Count(c => c.Operation is FakeBackupOperation.Put).ShouldBe(4 + foreign.Length);
        target.RefusedCalls.Count(c => c.Operation is FakeBackupOperation.Commit).ShouldBe(2);
        target.RefusedCalls.Count(c => c.Operation is FakeBackupOperation.DeleteChain).ShouldBe(1);

        // A trim of the service, and its removal of the chain. Both hold the one lease.
        await using (var service = await target.AsService.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token))
        {
            await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token));
            await service.PutAsync(main, Content(3), Token);
            await service.CommitAsync(manifest, Content(3), BackupCondition.None, Token);
            (await service.DeleteAsync([main, manifest], Token)).ShouldBeEmpty();
            await service.FlushAsync(Token);
            target.GetObjects(_chain).Keys.ShouldBe([BackupChainLayout.ChainInfoFileKey, .. foreign], ignoreOrder: true);
            await service.DeleteChainAsync(Token);
        }

        target.GetObjects(_chain).ShouldBeEmpty();
    }

    // --- Calls side by side ---

    // Without the option a call is done when it returns, so that calls that a test makes at once come one after another.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task YieldsCalls_HasCallsRunSideBySide(bool yields)
    {
        var target = new FakeBackupTarget(1) { YieldsCalls = yields };
        await using var writer = await CreateChainAsync(target);
        var puts = new List<Task>();
        int completed = 0;

        for (int i = 0; i < 200; i++)
        {
            puts.Add(writer.PutAsync(GetKey((uint)i), Content(1), Token).AsTask());
            completed += puts[^1].IsCompleted ? 1 : 0;
        }

        if (yields)
            completed.ShouldBeLessThan(200);
        else
            completed.ShouldBe(200);

        await Task.WhenAll(puts);
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).Count.ShouldBe(201);
    }

    [TestMethod]
    public async Task Fail_SkipsAndRepeats_AndCanBeForOneKey()
    {
        var target = new FakeBackupTarget(1);
        await using var writer = await CreateChainAsync(target);
        target.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.OutOfSpace) { Key = _keys[0], Skip = 1, Times = 2 });

        await writer.PutAsync(_keys[0], Content(1), Token);
        await ShouldFailAsync(BackupTargetErrorKind.OutOfSpace, async () => await writer.PutAsync(_keys[0], Content(1), Token));
        await writer.PutAsync(_keys[1], Content(1), Token);
        await ShouldFailAsync(BackupTargetErrorKind.OutOfSpace, async () => await writer.PutAsync(_keys[0], Content(1), Token));
        await writer.PutAsync(_keys[0], Content(1), Token);
    }

    [TestMethod]
    public async Task Listing_FailsAfterSomeOfItsEntries()
    {
        var target = new FakeBackupTarget(1) { PageLength = 3 };
        await using var writer = await CreateChainAsync(target);
        await PutAllAsync(writer);
        await writer.FlushAsync(Token);

        foreach (int after in (int[])[0, 1, 3, 4, 20, 100])
        {
            target.Fail(new(FakeBackupOperation.List, BackupTargetErrorKind.Unreachable) { After = after });
            var listed = new List<string>();

            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () =>
            {
                await foreach (var info in writer.ListAsync("files/", Token))
                    listed.Add(info.Key);
            });

            // One that is to come after more entries than there are comes at the end.
            listed.ShouldBe(_keys.Take(after));
        }

        target.Fail(new(FakeBackupOperation.ListChains, BackupTargetErrorKind.Unreachable) { After = 1 });
        int chains = 0;

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () =>
        {
            await foreach (var chain in target.ListChainsAsync(null, Token))
                chains++;
        });

        chains.ShouldBe(1);
    }

    [TestMethod]
    public async Task Stream_BreaksOff_AndGoesOnAtItsOffset()
    {
        var target = new FakeBackupTarget(1);
        await using var writer = await CreateChainAsync(target);
        byte[] content = [.. Enumerable.Range(0, 200).Select(i => (byte)i)];
        await writer.PutAsync(_keys[0], BackupContent.FromBytes(content), Token);
        await writer.FlushAsync(Token);

        target.Fail(new(FakeBackupOperation.Read, BackupTargetErrorKind.Unreachable) { After = 70 });
        var read = new MemoryStream();

        await using (var stream = await writer.OpenReadAsync(_keys[0], 0, Token))
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => stream.Content.CopyToAsync(read, Token));

        read.Length.ShouldBe(70);

        await using (var stream = await writer.OpenReadAsync(_keys[0], read.Length, Token))
            await stream.Content.CopyToAsync(read, Token);

        read.ToArray().ShouldBe(content);
    }

    [TestMethod]
    public async Task Delete_OneKeyAmongManyThatFails_IsReturned_AndACallCanEndInTheMiddle()
    {
        var target = new FakeBackupTarget(1);
        await using var writer = await CreateChainAsync(target);
        await PutAllAsync(writer);
        await writer.FlushAsync(Token);

        target.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = _keys[3] });
        var failure = (await writer.DeleteAsync(_keys[..5], Token)).ShouldHaveSingleItem();
        failure.Key.ShouldBe(_keys[3]);
        failure.Exception.Kind.ShouldBe(BackupTargetErrorKind.AccessDenied);
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).Keys.Intersect(_keys).ShouldBe([_keys[3], .. _keys[5..]]);

        target.Fail(new(FakeBackupOperation.Delete, BackupTargetErrorKind.Unreachable) { After = 2 });
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteAsync(_keys[5..10], Token));
        await writer.FlushAsync(Token);
        target.GetObjects(_chain).Keys.Intersect(_keys).ShouldBe([_keys[3], .. _keys[7..]]);
    }

    [TestMethod]
    public async Task DeleteChain_InterruptedAtAnyStep_LeavesChainInfoOrNothing_AndGoesOn()
    {
        // The keys, the flush and chain.info.
        for (int steps = 0; steps <= _keys.Length + 2; steps++)
        {
            var target = new FakeBackupTarget(steps);
            var writer = await CreateChainAsync(target);
            await PutAllAsync(writer);
            await writer.FlushAsync(Token);

            target.Fail(new(FakeBackupOperation.DeleteChain, BackupTargetErrorKind.Unreachable) { After = steps });
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteChainAsync(Token));
            target.CrashWriter(_chain);

            var left = target.GetObjects(_chain);
            left.ContainsKey(BackupChainLayout.ChainInfoFileKey).ShouldBe(steps < _keys.Length + 2);

            if (steps > _keys.Length)
                left.Keys.Intersect(_keys).ShouldBeEmpty();

            if (steps == _keys.Length + 2)
            {
                await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token));
                continue;
            }

            await using var next = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);
            await next.DeleteChainAsync(Token);
            target.GetObjects(_chain).ShouldBeEmpty();
        }
    }

    // --- The lease and the crash ---

    [TestMethod]
    public async Task Lease_ThatWasNotGivenUp_IsHeldForItsPeriod_AndSaysHowLong()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var target = new FakeBackupTarget(1, time) { LeasePeriod = TimeSpan.FromMinutes(1) };
        var writer = await CreateChainAsync(target);

        // It ended without a word, its giving up did not arrive, or the answer to its opening was lost.
        (await GetRetryAfterAsync()).ShouldBe(TimeSpan.FromMinutes(1));
        target.CrashWriter(_chain);
        await AssertHeldForAMinuteAsync();

        writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);
        target.Fail(new(FakeBackupOperation.GiveUp, BackupTargetErrorKind.Unreachable));
        await writer.DisposeAsync();
        await AssertHeldForAMinuteAsync();

        target.Fail(new(FakeBackupOperation.OpenWriter, BackupTargetErrorKind.Unreachable) { IsCarriedOut = true });
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token));
        await AssertHeldForAMinuteAsync();

        // One that was lost to another writer is not held any more.
        writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);
        target.TakeLeaseAway(_chain);
        writer.LeaseLost.IsCancellationRequested.ShouldBeTrue();
        await using var next = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);

        async Task AssertHeldForAMinuteAsync()
        {
            time.Advance(TimeSpan.FromSeconds(20));
            (await GetRetryAfterAsync()).ShouldBe(TimeSpan.FromSeconds(40));
            time.Advance(TimeSpan.FromSeconds(40));
            await (await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token)).DisposeAsync();
        }

        async Task<TimeSpan?> GetRetryAfterAsync()
        {
            var exception = await Should.ThrowAsync<BackupTargetException>(
                async () => await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token));
            exception.Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);

            return exception.RetryAfter;
        }
    }

    // Where nobody can see that a writer has ended, whoever wants the lease has to watch it for a whole period first.
    [TestMethod]
    public async Task Lease_ThatHasToBeWatched_IsHeldForAPeriodFromTheFirstRefusal()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var target = new FakeBackupTarget(1, time) { LeasePeriod = TimeSpan.FromMinutes(1), WatchesLease = true };
        await CreateChainAsync(target);
        target.CrashWriter(_chain);

        // However long ago it was.
        time.Advance(TimeSpan.FromHours(1));
        (await GetRetryAfterAsync()).ShouldBe(TimeSpan.FromMinutes(1));
        time.Advance(TimeSpan.FromSeconds(50));
        (await GetRetryAfterAsync()).ShouldBe(TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromSeconds(10));
        var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);

        // One that was given up is had at once, and of one whose giving up failed it is known that nobody renews it.
        await writer.DisposeAsync();
        writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);
        target.Fail(new(FakeBackupOperation.GiveUp, BackupTargetErrorKind.Unreachable));
        await writer.DisposeAsync();
        time.Advance(TimeSpan.FromSeconds(50));
        (await GetRetryAfterAsync()).ShouldBe(TimeSpan.FromSeconds(10));

        async Task<TimeSpan?> GetRetryAfterAsync()
        {
            var exception = await Should.ThrowAsync<BackupTargetException>(
                async () => await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token));
            exception.Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);

            return exception.RetryAfter;
        }
    }

    [TestMethod]
    public async Task Calling_SeesEveryCall_AndCanCrashTheWriterAtAnyOfThem()
    {
        var target = new FakeBackupTarget(1);
        await using var writer = await CreateChainAsync(target);
        var calls = new List<FakeBackupCall>();

        target.Calling = call =>
        {
            calls.Add(call);

            if (call.Operation is FakeBackupOperation.Flush)
                target.CrashWriter(call.Chain);

            return Task.CompletedTask;
        };

        await writer.PutAsync(_keys[0], Content(1), Token);
        await Should.ThrowAsync<FakeBackupCrashException>(async () => await writer.FlushAsync(Token));
        await Should.ThrowAsync<FakeBackupCrashException>(async () => await writer.PutAsync(_keys[1], Content(1), Token));

        // The crash is no loss of the lease, which a process that has ended does not notice.
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        calls.ShouldBe([new(FakeBackupOperation.Put, _chain, _keys[0]), new(FakeBackupOperation.Flush, _chain, null)]);
    }

    [TestMethod]
    public async Task Storage_CanBeChangedBehindTheBackOfEverybody()
    {
        var target = new FakeBackupTarget(1);
        await using var writer = await CreateChainAsync(target);
        string tag = await writer.CommitAsync(PlanKey, Content(1), BackupCondition.MustNotExist, Token);

        target.SetObject(_chain, PlanKey, [2]);
        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(PlanKey, Content(3), BackupCondition.MustMatch(tag), Token));

        target.RemoveObject(_chain, PlanKey);
        (await writer.TryGetInfoAsync(PlanKey, Token)).ShouldBeNull();

        await writer.DisposeAsync();
        target.RemoveChain(_chain);
        await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token));
    }

    // Keys whose order is that of the numbers.
    private static string GetKey(uint number) => $"{BackupChainLayout.GetGroupKey(BackupTestSupport.MakeFile(0, number))}/thumb.jpg";

    private static BackupContent Content(byte value) => BackupContent.FromBytes([value]);

    private static async Task ShouldFailAsync(BackupTargetErrorKind kind, Func<Task> action)
    {
        (await Should.ThrowAsync<BackupTargetException>(action)).Kind.ShouldBe(kind);
    }

    private async Task<BackupChainWriter> CreateChainAsync(FakeBackupTarget target)
    {
        var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.CreateIfMissing, Token);
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(0), BackupCondition.MustNotExist, Token);

        return writer;
    }

    private async Task PutAllAsync(BackupChainWriter writer)
    {
        foreach (string key in _keys)
            await writer.PutAsync(key, Content(1), Token);
    }

    private async Task CallAsync(FakeBackupTarget target, BackupChainReader reader, BackupChainWriter writer, FakeBackupOperation operation)
    {
        switch (operation)
        {
            case FakeBackupOperation.ListChains:
                await foreach (var chain in target.ListChainsAsync(null, Token))
                    chain.ShouldBe(_chain);

                break;

            case FakeBackupOperation.OpenReader:
                await (await target.OpenReaderAsync(_chain, Token)).DisposeAsync();
                break;

            case FakeBackupOperation.OpenWriter:
                await (await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token)).DisposeAsync();
                break;

            case FakeBackupOperation.GetInfo:
                (await reader.TryGetInfoAsync(_keys[0], Token)).ShouldNotBeNull();
                break;

            case FakeBackupOperation.List:
                await foreach (var info in reader.ListAsync("files/", Token))
                    info.Key.ShouldBe(_keys[0]);

                break;

            case FakeBackupOperation.OpenRead:
                await (await reader.OpenReadAsync(_keys[0], 0, Token)).DisposeAsync();
                break;

            case FakeBackupOperation.Put:
                await writer.PutAsync(_keys[1], Content(1), Token);
                break;

            case FakeBackupOperation.Flush:
                await writer.FlushAsync(Token);
                break;

            case FakeBackupOperation.Commit:
                await writer.CommitAsync(PlanKey, Content(1), BackupCondition.MustNotExist, Token);
                break;

            case FakeBackupOperation.Delete:
                await writer.DeleteAsync([_keys[0]], Token);
                break;

            case FakeBackupOperation.DeleteChain:
                await writer.DeleteChainAsync(Token);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }
}
