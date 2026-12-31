using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;

namespace FulcrumFS;

// What every kind of backup target promises (the plan's 10.1; see BackupTarget, BackupChainReader and BackupChainWriter). A kind of target is supported when a
// class that is derived from this one for it passes. The derived class gives a host, which makes a storage for each test (see BackupTargetTestHost).
//
// The tests ask for nothing that only some kinds of target can do. They put valid content where a target may look at it (chain.info), never replace or delete a
// main file or a manifest, which a remote target refuses, and rely on no more than the contract: what is not flushed is never expected to be there or not to
// be. Errors that have to be brought about from outside are for the tests of each kind (for the fake target: FakeBackupTargetTests).
public abstract class BackupTargetConformanceTests
{
    private static readonly BackupPolicy _policy = new(TimeSpan.FromDays(90), "target");

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- Visibility ---

    [TestMethod]
    public async Task Put_AfterAFlush_IsThereWhole()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string first = NewVariantKey();
        string second = NewVariantKey();
        string marker = BackupChainLayout.GetIndeterminateKey(FileId.CreateSecure().Guid);

        await using var writer = await CreateChainAsync(target, chain);

        // Several at once.
        await Task.WhenAll(
            writer.PutAsync(first, Content([1, 2, 3]), Token).AsTask(),
            writer.PutAsync(second, Content([4]), Token).AsTask(),
            writer.PutAsync(marker, Content([]), Token).AsTask());

        await writer.FlushAsync(Token);

        // A flush with nothing to do is one like any other.
        await writer.FlushAsync(Token);

        await using var reader = await target.OpenReaderAsync(chain, Token);

        foreach (var user in (BackupChainReader[])[writer, reader])
        {
            (await user.TryGetInfoAsync(first, Token)).ShouldNotBeNull().Length.ShouldBe(3);
            (await user.TryGetInfoAsync(marker, Token)).ShouldNotBeNull().Length.ShouldBe(0);
            (await ReadAsync(user, first)).ShouldBe([1, 2, 3]);
            (await ReadAsync(user, second)).ShouldBe([4]);
            (await ReadAsync(user, marker)).ShouldBeEmpty();
        }

        // A put replaces what is there.
        await writer.PutAsync(first, Content([5, 6]), Token);
        await writer.FlushAsync(Token);
        (await ReadAsync(reader, first)).ShouldBe([5, 6]);
    }

    [TestMethod]
    public async Task Put_ThatWasNotFlushed_IsSeenWholeOrNotAtAll()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        byte[] content = RandomContent(3 * host.PartLength);

        await using var writer = await CreateChainAsync(target, chain);
        await using var reader = await target.OpenReaderAsync(chain, Token);

        for (int i = 0; i < 5; i++)
        {
            string key = NewVariantKey();
            var put = writer.PutAsync(key, Content(content), Token).AsTask();

            do
                await ShouldBeWholeOrMissingAsync(reader, key, content);
            while (!put.IsCompleted);

            await put;
            await ShouldBeWholeOrMissingAsync(reader, key, content);
            await writer.FlushAsync(Token);
            (await ReadAsync(reader, key)).ShouldBe(content);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Put_WhoseContentFails_OrThatIsCancelled_ShowsNothing_AndLeavesWhatWasThere(bool cancel)
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string newKey = NewVariantKey();
        string existingKey = NewVariantKey();

        await using var writer = await CreateChainAsync(target, chain);
        await writer.PutAsync(existingKey, Content([1, 2, 3]), Token);
        await writer.FlushAsync(Token);

        foreach (string key in (string[])[newKey, existingKey])
        {
            // The end of the content never comes.
            var streams = new List<BreakingStream>();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var content = new BackupContent(host.PartLength * 2, null, _ =>
            {
                var stream = new BreakingStream(host.PartLength + 1, cancel ? cancellation : null);
                streams.Add(stream);

                return new(stream);
            });

            var put = writer.PutAsync(key, content, cancellation.Token).AsTask();

            // What the content throws comes out as it is.
            if (cancel)
                await Should.ThrowAsync<OperationCanceledException>(() => put);
            else
                (await Should.ThrowAsync<IOException>(() => put)).Message.ShouldBe(BreakingStream.FailureMessage);

            streams.ShouldNotBeEmpty();
            streams.ShouldAllBe(s => s.IsDisposed);
        }

        await writer.FlushAsync(Token);

        (await writer.TryGetInfoAsync(newKey, Token)).ShouldBeNull();
        (await ReadAsync(writer, existingKey)).ShouldBe([1, 2, 3]);
        (await ListAsync(writer, string.Empty)).ShouldBe(Sorted(BackupChainLayout.ChainInfoFileKey, existingKey));
    }

    // --- Durability ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Writer_ThatEndsWithoutAFlush_LeavesWhatWasFlushed_AndNothingInPart(bool interrupt)
    {
        await using var host = await CreateHostAsync();
        SkipUnless(!interrupt || host.CanInterrupt, "interrupt a writer");

        var chain = NewChain();
        byte[] content = RandomContent(host.PartLength + 1);
        string[] flushed = [.. NewVariantKeys(5)];
        string[] notFlushed = [.. NewVariantKeys(20)];
        string planKey = BackupChainLayout.GetPlanKey(1);

        var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PutAllAsync(writer, flushed[..^1], content);
        await writer.FlushAsync(Token);

        // A commit flushes as well.
        await PutAllAsync(writer, flushed[^1..], content);
        await writer.CommitAsync(planKey, Content([7]), BackupCondition.MustNotExist, Token);

        // One of them replaces what was flushed.
        await PutAllAsync(writer, [.. notFlushed, flushed[0]], [1, 2]);
        await EndAsync(host, chain, writer, interrupt);

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);

        foreach (string key in flushed[1..])
            (await ReadAsync(next, key)).ShouldBe(content);

        (await ReadAsync(next, planKey)).ShouldBe([7]);
        (await ReadAsync(next, flushed[0])).ShouldBeOneOf([content, [1, 2]], ByteArrayComparer.Instance);

        foreach (string key in notFlushed)
            await ShouldBeWholeOrMissingAsync(next, key, [1, 2]);

        // Nothing changes any more: what the next writer sees is there to stay.
        string[] keys = await ListAsync(next, string.Empty);
        await next.FlushAsync(Token);
        (await ListAsync(next, string.Empty)).ShouldBe(keys);
        keys.ShouldBeSubsetOf([.. flushed, .. notFlushed, planKey, BackupChainLayout.ChainInfoFileKey]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Deletion_ThatWasFlushed_IsDurable_AndOneThatWasNot_LeavesTheObjectWholeOrGone(bool interrupt)
    {
        await using var host = await CreateHostAsync();
        SkipUnless(!interrupt || host.CanInterrupt, "interrupt a writer");

        var chain = NewChain();
        string[] keys = [.. NewVariantKeys(20)];

        var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PutAllAsync(writer, keys, [1, 2, 3]);
        await writer.FlushAsync(Token);

        (await writer.DeleteAsync(keys[..10], Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);
        (await writer.DeleteAsync(keys[10..19], Token)).ShouldBeEmpty();
        await EndAsync(host, chain, writer, interrupt);

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);

        foreach (string key in keys[..10])
            (await next.TryGetInfoAsync(key, Token)).ShouldBeNull();

        foreach (string key in keys[10..19])
            await ShouldBeWholeOrMissingAsync(next, key, [1, 2, 3]);

        (await ReadAsync(next, keys[19])).ShouldBe([1, 2, 3]);
    }

    // --- Commits ---

    [TestMethod]
    public async Task Commit_IsThereWhenItReturns_WithTheTagThatEveryReadingGives()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();

        await using var writer = await CreateChainAsync(target, chain);
        await using var reader = await target.OpenReaderAsync(chain, Token);

        string[] keys = [BackupChainLayout.GetPlanKey(1), BackupChainLayout.GetManifestKey(1)];

        foreach (string key in keys)
        {
            byte[] content = RandomContent(100);
            string tag = await writer.CommitAsync(key, Content(content), BackupCondition.MustNotExist, Token);

            tag.ShouldNotBeNullOrEmpty();
            (await reader.TryGetInfoAsync(key, Token)).ShouldNotBeNull().Tag.ShouldBe(tag);

            await using var stream = await reader.OpenReadAsync(key, 0, Token);
            stream.Info.Tag.ShouldBe(tag);
            (await ReadToEndAsync(stream)).ShouldBe(content);

            // A listing may leave the tag out, and gives no other.
            await foreach (var info in reader.ListAsync(key, Token))
                (info.Tag ?? tag).ShouldBe(tag);
        }
    }

    [TestMethod]
    public async Task Commit_MustNotExist_OfAKeyThatIsThere_IsAConflict_WhichIsSettledByReadingBack()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);

        foreach (string key in (string[])[BackupChainLayout.GetPlanKey(1), BackupChainLayout.GetManifestKey(1)])
        {
            await writer.CommitAsync(key, Content([1, 2, 3]), BackupCondition.MustNotExist, Token);

            // What is there stays, and shows whose it is.
            await ShouldFailAsync(
                BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(key, Content([4]), BackupCondition.MustNotExist, Token));
            (await ReadAsync(writer, key)).ShouldBe([1, 2, 3]);
        }

        // Once it is gone nothing stands in the way.
        string planKey = BackupChainLayout.GetPlanKey(1);
        await writer.DeleteAsync([planKey], Token);
        await writer.FlushAsync(Token);
        await writer.CommitAsync(planKey, Content([5]), BackupCondition.MustNotExist, Token);
        (await ReadAsync(writer, planKey)).ShouldBe([5]);
    }

    [TestMethod]
    public async Task Commit_MustNotExist_SeveralAtOnce_HaveOneWinner()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);

        for (int run = 1; run <= 5; run++)
        {
            string key = BackupChainLayout.GetPlanKey(run);

            string?[] tags = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
            {
                try
                {
                    return await writer.CommitAsync(key, Content([(byte)i]), BackupCondition.MustNotExist, Token);
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
                {
                    return null;
                }
            })));

            int winner = Array.FindIndex(tags, t => t is not null);
            tags.Count(t => t is not null).ShouldBe(1);
            (await ReadAsync(writer, key)).ShouldBe([(byte)winner]);
            (await writer.TryGetInfoAsync(key, Token)).ShouldNotBeNull().Tag.ShouldBe(tags[winner]);
        }
    }

    [TestMethod]
    public async Task Commit_MustMatch_ReplacesOnlyWhatHasTheTag()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        const string Key = BackupChainLayout.ChainInfoFileKey;

        await using var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
        string firstTag = await writer.CommitAsync(Key, ChainInfo(chain), BackupCondition.MustNotExist, Token);

        byte[] second = ChainInfoBytes(chain);
        string secondTag = await writer.CommitAsync(Key, Content(second), BackupCondition.MustMatch(firstTag), Token);
        secondTag.ShouldNotBe(firstTag);

        // The tag of before is out of date.
        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict,
            async () => await writer.CommitAsync(Key, ChainInfo(chain), BackupCondition.MustMatch(firstTag), Token));
        (await ReadAsync(writer, Key)).ShouldBe(second);

        // The tag that a reading gives is as good as that of the commit.
        await using (var reader = await target.OpenReaderAsync(chain, Token))
            secondTag = (await reader.TryGetInfoAsync(Key, Token)).ShouldNotBeNull().Tag.ShouldNotBeNull();

        byte[] third = ChainInfoBytes(chain);
        await writer.CommitAsync(Key, Content(third), BackupCondition.MustMatch(secondTag), Token);
        (await ReadAsync(writer, Key)).ShouldBe(third);
    }

    [TestMethod]
    public async Task Commit_MustMatch_OfAKeyThatIsMissing_PutsNothing()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string key = BackupChainLayout.GetPlanKey(1);

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        string tag = await writer.CommitAsync(key, Content([1]), BackupCondition.MustNotExist, Token);
        await writer.DeleteAsync([key], Token);
        await writer.FlushAsync(Token);

        var exception = await Should.ThrowAsync<BackupTargetException>(
            async () => await writer.CommitAsync(key, Content([2]), BackupCondition.MustMatch(tag), Token));

        // A service that says that the object is missing, and not that the condition failed, is asked again and is no conflict.
        exception.Kind.ShouldBeOneOf(BackupTargetErrorKind.Conflict, BackupTargetErrorKind.Unreachable);
        (await writer.TryGetInfoAsync(key, Token)).ShouldBeNull();
    }

    [TestMethod]
    public async Task Commit_OfSeveralParts_GoesByItsConditionToo()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string key = BackupChainLayout.GetPlanKey(1);
        byte[][] contents = [.. Enumerable.Range(0, 3).Select(_ => RandomContent((2 * host.PartLength) + 1))];

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        string firstTag = await writer.CommitAsync(key, Content(contents[0]), BackupCondition.MustNotExist, Token);

        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(key, Content(contents[1]), BackupCondition.MustNotExist, Token));
        (await ReadAsync(writer, key)).AsSpan().SequenceEqual(contents[0]).ShouldBeTrue();

        string secondTag = await writer.CommitAsync(key, Content(contents[1]), BackupCondition.MustMatch(firstTag), Token);
        secondTag.ShouldNotBe(firstTag);

        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(key, Content(contents[2]), BackupCondition.MustMatch(firstTag), Token));
        (await ReadAsync(writer, key)).AsSpan().SequenceEqual(contents[1]).ShouldBeTrue();
        (await writer.TryGetInfoAsync(key, Token)).ShouldNotBeNull().Tag.ShouldBe(secondTag);
    }

    [TestMethod]
    public async Task Commit_WithNoCondition_PutsAndReplaces()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string key = BackupChainLayout.GetPlanKey(1);

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);

        string firstTag = await writer.CommitAsync(key, Content([1]), BackupCondition.None, Token);
        string secondTag = await writer.CommitAsync(key, Content([2, 3]), BackupCondition.None, Token);

        secondTag.ShouldNotBe(firstTag);
        (await ReadAsync(writer, key)).ShouldBe([2, 3]);
    }

    // --- The lease ---

    [TestMethod]
    public async Task Lease_KeepsASecondWriterOut_AndNobodyElse()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        var otherChain = chain with { ChainId = Guid.NewGuid() };

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);

        foreach (var mode in Enum.GetValues<BackupChainOpenMode>())
            await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await host.GetTarget().OpenWriterAsync(chain, mode, Token));

        // Reading takes no lease, and another chain has one of its own.
        await using var reader = await host.GetTarget().OpenReaderAsync(chain, Token);
        (await ListAsync(reader, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey]);

        await using var otherWriter = await CreateChainAsync(host.GetTarget(), otherChain);

        // The writer that was there first is as good as before.
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await writer.PutAsync(NewVariantKey(), Content([1]), Token);
        await writer.FlushAsync(Token);
    }

    [TestMethod]
    public async Task Lease_ThatWasGivenUp_CanBeHadAtOnce_AndTakingItChangesNothing()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string key = NewVariantKey();

        var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(key, Content([1]), Token);
        await writer.FlushAsync(Token);
        string tag = (await writer.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)).ShouldNotBeNull().Tag.ShouldNotBeNull();
        var leaseLost = writer.LeaseLost;
        await writer.DisposeAsync();
        await writer.DisposeAsync();

        foreach (var mode in Enum.GetValues<BackupChainOpenMode>())
        {
            await using var next = await host.GetTarget().OpenWriterAsync(chain, mode, Token);
            (await ListAsync(next, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey, key]);
            (await next.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)).ShouldNotBeNull().Tag.ShouldBe(tag);
        }

        // It was given up and not lost.
        leaseLost.IsCancellationRequested.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Lease_OfAWriterThatWasInterrupted_EndsByItself()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt, "interrupt a writer");

        var chain = NewChain();
        var writer = await CreateChainAsync(host.GetTarget(), chain);
        await host.InterruptAsync(chain, writer);
        await host.WaitForAbandonedLeaseAsync(Token);

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        await next.PutAsync(NewVariantKey(), Content([1]), Token);
        await next.FlushAsync(Token);
    }

    [TestMethod]
    public async Task Lease_ThatIsLost_IsSignalled_AndStopsEveryCall()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanTakeLeaseAway, "take a lease away");

        var chain = NewChain();
        string flushed = NewVariantKey();
        string planKey = BackupChainLayout.GetPlanKey(1);

        var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(flushed, Content([1]), Token);
        await writer.FlushAsync(Token);

        var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = writer.LeaseLost.Register(signalled.SetResult);
        await host.TakeLeaseAwayAsync(chain, writer);
        await signalled.Task.WaitAsync(TimeSpan.FromMinutes(2), Token);

        // Another holds the chain, or nobody does. Either way the calls are refused.
        await using (var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
            await ShouldAllFailAsync();

        await ShouldAllFailAsync();
        await writer.DisposeAsync();

        await using (var last = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
            (await ListAsync(last, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey, flushed]);

        async Task ShouldAllFailAsync()
        {
            const BackupTargetErrorKind Lost = BackupTargetErrorKind.LeaseLost;

            await ShouldFailAsync(Lost, async () => await writer.TryGetInfoAsync(flushed, Token));
            await ShouldFailAsync(Lost, async () => await ListAsync(writer, string.Empty));
            await ShouldFailAsync(Lost, async () => await writer.OpenReadAsync(flushed, 0, Token));
            await ShouldFailAsync(Lost, async () => await writer.PutAsync(NewVariantKey(), Content([1]), Token));
            await ShouldFailAsync(Lost, async () => await writer.FlushAsync(Token));
            await ShouldFailAsync(Lost, async () => await writer.CommitAsync(planKey, Content([1]), BackupCondition.None, Token));
            await ShouldFailAsync(Lost, async () => await writer.DeleteAsync([flushed], Token));
            await ShouldFailAsync(Lost, async () => await writer.DeleteChainAsync(Token));
        }
    }

    [TestMethod]
    public async Task Calls_AfterADispose_Throw()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string key = NewVariantKey();

        var writer = await CreateChainAsync(target, chain);
        var reader = await target.OpenReaderAsync(chain, Token);
        await writer.DisposeAsync();
        await reader.DisposeAsync();
        await reader.DisposeAsync();

        foreach (var user in (BackupChainReader[])[writer, reader])
        {
            await Should.ThrowAsync<ObjectDisposedException>(async () => await user.TryGetInfoAsync(key, Token));
            await Should.ThrowAsync<ObjectDisposedException>(async () => await ListAsync(user, string.Empty));
            await Should.ThrowAsync<ObjectDisposedException>(async () => await user.OpenReadAsync(key, 0, Token));
        }

        await Should.ThrowAsync<ObjectDisposedException>(async () => await writer.PutAsync(key, Content([1]), Token));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await writer.FlushAsync(Token));
        await Should.ThrowAsync<ObjectDisposedException>(
            async () => await writer.CommitAsync(BackupChainLayout.GetPlanKey(1), Content([1]), BackupCondition.None, Token));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await writer.DeleteAsync([key], Token));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await writer.DeleteChainAsync(Token));
    }

    // --- Listings ---

    [TestMethod]
    public async Task List_GivesTheKeysOfAPrefix_InTheOrderOfTheirBytes_OverSeveralPages()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        var file = FileId.CreateSecure().Guid;
        string group = BackupChainLayout.GetGroupKey(file);

        // Names whose order is not that of a language, and a listing of more than two pages. The last two are in another order as UTF-16.
        List<string> keys =
        [
            .. ((string[])["$main.jpg", "a-b.jpg", "a.jpg", "a@1.del", "a@2.$main.jpg.alias", "a@2.del", "a_b.jpg", "ab", "z@10", "z@9",
                "z@9.\uFF5A", "z@9.\U00010428",]).Select(n => $"{group}/{n}"),
            .. NewVariantKeys((2 * host.PageLength) + 1),
            BackupChainLayout.GetIndeterminateKey(file),
            BackupChainLayout.GetIndeterminateKey(FileId.CreateSecure().Guid),
        ];

        await using var writer = await CreateChainAsync(target, chain);
        await PutAllAsync(writer, keys, [1, 2, 3]);
        keys.Add(BackupChainLayout.ChainInfoFileKey);

        foreach (long run in (long[])[2, 10, 9])
        {
            string manifestKey = BackupChainLayout.GetManifestKey(run);
            await writer.CommitAsync(manifestKey, Content([1, 2, 3]), BackupCondition.MustNotExist, Token);
            keys.Add(manifestKey);
        }

        await writer.CommitAsync(BackupChainLayout.GetPlanKey(10), Content([1, 2, 3]), BackupCondition.MustNotExist, Token);
        keys.Add(BackupChainLayout.GetPlanKey(10));

        await using var reader = await target.OpenReaderAsync(chain, Token);

        string[] prefixes =
        [
            string.Empty, "files/", "files", group + "/", group + "/a", group + "/a@2", group + "/z@9.\U00010428", "indeterminate/", "backups/",
            "backups/00000000", "c", "chain.info", group[..7], group[..^1], group[..10],
            BackupChainLayout.GetManifestKey(10), "files/zz/", "x", "/", "../", "temp/", "chain.info/",
        ];

        foreach (var user in (BackupChainReader[])[writer, reader])
        {
            foreach (string prefix in prefixes)
            {
                string[] expected = [.. Sorted([.. keys]).Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
                (await ListAsync(user, prefix)).ShouldBe(expected, $"prefix '{prefix}'");
            }
        }

        // Each with its length.
        await foreach (var info in reader.ListAsync(group + "/", Token))
            info.Length.ShouldBe(3, info.Key);
    }

    [TestMethod]
    public async Task List_HasWhatWasFlushedBeforeItBegan_WhateverChangesWhileItRuns()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string[] keys = Sorted([.. NewVariantKeys((2 * host.PageLength) + 5)]);

        await using var writer = await CreateChainAsync(target, chain);
        await PutAllAsync(writer, keys, [1]);
        await writer.FlushAsync(Token);

        // Deleted before the listing begins, and deleted or added while it runs.
        string deletedBefore = keys[3];
        string[] deletedDuring = [keys[0], keys[2], keys[^2]];
        string[] addedDuring = [.. NewVariantKeys(10)];

        await writer.DeleteAsync([deletedBefore], Token);
        await writer.FlushAsync(Token);

        await using var reader = await target.OpenReaderAsync(chain, Token);
        var listed = new List<string>();

        await foreach (var info in reader.ListAsync("files/", Token))
        {
            listed.Add(info.Key);

            if (listed.Count is 2)
            {
                await writer.DeleteAsync(deletedDuring, Token);
                await writer.FlushAsync(Token);
                await PutAllAsync(writer, addedDuring, [1]);
                await writer.FlushAsync(Token);
            }
        }

        listed.ShouldBe(Sorted([.. listed]));
        listed.ShouldBeUnique();
        listed.ShouldNotContain(deletedBefore);
        keys.Except([deletedBefore, .. deletedDuring]).ShouldBeSubsetOf(listed);

        // A listing that begins now has all of it.
        (await ListAsync(reader, "files/")).ShouldBe(Sorted([.. keys.Except([deletedBefore, .. deletedDuring]), .. addedDuring]));
    }

    [TestMethod]
    public async Task Machinery_OfTheTarget_IsNeverShown_AndAKeyOfNoChainIsMissing()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string key = NewVariantKey();

        await using var writer = await CreateChainAsync(target, chain);
        await writer.PutAsync(key, Content([1]), Token);

        // Whatever the target has written for a put by now, a listing shows none of it.
        (await ListAsync(writer, string.Empty)).ShouldBeSubsetOf([key, BackupChainLayout.ChainInfoFileKey]);
        await writer.FlushAsync(Token);
        (await ListAsync(writer, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey, key]);

        string group = key[..key.LastIndexOf('/')];
        string[] noKeys =
        [
            string.Empty, "fulcrumfs.info", "fulcrumfs.lock", "lease", "temp", "temp/", "files", "files/", group, group + "/", "backups", "Chain.info",
            "chain.info/", "/chain.info", "./chain.info", "files/../chain.info", $"../{chain.ChainId:D}/chain.info",

            // Names that a file system could take for that of another key, or that have no UTF-8 form.
            group + "/Thumb.jpg", group + "/thumb.JPG", group + "/thumb.\u00DC", group + "/thumb.\uD801", group + "/thumb.\uDC28x",
        ];

        foreach (string text in noKeys)
        {
            (await writer.TryGetInfoAsync(text, Token)).ShouldBeNull(text);
            await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await writer.OpenReadAsync(text, 0, Token));
            await Should.ThrowAsync<ArgumentException>(async () => await writer.PutAsync(text, Content([1]), Token), text);
            await Should.ThrowAsync<ArgumentException>(async () => await writer.CommitAsync(text, Content([1]), BackupCondition.None, Token), text);
            await Should.ThrowAsync<ArgumentException>(async () => await writer.DeleteAsync([key, text], Token), text);
        }

        (await ReadAsync(writer, key)).ShouldBe([1]);
    }

    // --- Deletions ---

    [TestMethod]
    public async Task Delete_OfMoreThanAThousandKeys_AndOfMissingOnes_Succeeds()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string kept = NewVariantKey();
        string[] keys = [.. NewVariantKeys(3), BackupChainLayout.GetIndeterminateKey(FileId.CreateSecure().Guid)];

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PutAllAsync(writer, [.. keys, kept], [1]);
        await writer.CommitAsync(BackupChainLayout.GetPlanKey(1), Content([1]), BackupCondition.MustNotExist, Token);

        (await writer.DeleteAsync([], Token)).ShouldBeEmpty();
        (await writer.DeleteAsync([keys[0], .. NewVariantKeys(1100), .. keys[1..], BackupChainLayout.GetPlanKey(1)], Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);
        (await ListAsync(writer, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey, kept]);

        // Made again it changes nothing.
        (await writer.DeleteAsync(keys, Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);
        (await ListAsync(writer, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey, kept]);

        // A key can be put again after a flush.
        await writer.PutAsync(keys[0], Content([2]), Token);
        await writer.FlushAsync(Token);
        (await ReadAsync(writer, keys[0])).ShouldBe([2]);
    }

    [TestMethod]
    public async Task Delete_WhileAPutIsNotFlushed_ThrowsAndDeletesNothing()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string key = NewVariantKey();
        string otherKey = NewVariantKey();

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(key, Content([1]), Token);
        await writer.FlushAsync(Token);

        await writer.PutAsync(otherKey, Content([2]), Token);
        await ShouldThrowAsync();
        await writer.FlushAsync(Token);
        (await ReadAsync(writer, key)).ShouldBe([1]);

        // One that is still running is not flushed either, whatever is flushed meanwhile.
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var put = writer.PutAsync(otherKey, new BackupContent(1, null, async _ =>
        {
            opened.TrySetResult();
            await goOn.Task;
            return new MemoryStream([3]);
        }), Token).AsTask();

        await opened.Task.WaitAsync(TimeSpan.FromMinutes(1), Token);
        await writer.FlushAsync(Token);
        await ShouldThrowAsync();
        goOn.SetResult();
        await put;
        await ShouldThrowAsync();

        // A commit flushes as well.
        await writer.CommitAsync(BackupChainLayout.GetPlanKey(1), Content([1]), BackupCondition.MustNotExist, Token);
        (await writer.DeleteAsync([key], Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);
        (await writer.TryGetInfoAsync(key, Token)).ShouldBeNull();
        (await ReadAsync(writer, otherKey)).ShouldBe([3]);

        async Task ShouldThrowAsync()
        {
            await Should.ThrowAsync<InvalidOperationException>(async () => await writer.DeleteAsync([key], Token));
            await Should.ThrowAsync<InvalidOperationException>(async () => await writer.DeleteChainAsync(Token));
        }
    }

    [TestMethod]
    public async Task DeleteChain_RemovesTheWholeChain_AndNoOther()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        var otherChain = chain with { ChainId = Guid.NewGuid() };
        string key = NewVariantKey();

        await using (var otherWriter = await CreateChainAsync(target, otherChain))
        {
            await otherWriter.PutAsync(key, Content([1]), Token);
            await otherWriter.FlushAsync(Token);
        }

        await using (var writer = await CreateFullChainAsync(target, chain))
        {
            if (!host.RemovesChains)
            {
                await ShouldFailAsync(BackupTargetErrorKind.Refused, async () => await writer.DeleteChainAsync(Token));
                return;
            }

            await MarkAsBeingDeletedAsync(writer, chain);
            await writer.DeleteChainAsync(Token);

            // As after an answer that was lost.
            await writer.DeleteChainAsync(Token);
        }

        (await ListChainsAsync(target, chain.RepositoryId)).ShouldBe([otherChain]);
        await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token));

        await using (var reader = await target.OpenReaderAsync(chain, Token))
            (await ListAsync(reader, string.Empty)).ShouldBeEmpty();

        await using (var reader = await target.OpenReaderAsync(otherChain, Token))
            (await ListAsync(reader, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey, key]);
    }

    [TestMethod]
    public async Task DeleteChain_ThatIsInterrupted_LeavesChainInfoOrNothing_AndGoesOn()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt && host.RemovesChains, "interrupt the removal of a chain");

        var target = host.GetTarget();

        for (int i = 0; i < 5; i++)
        {
            var chain = NewChain();
            var writer = await CreateFullChainAsync(target, chain);
            await MarkAsBeingDeletedAsync(writer, chain);

            // Later each time. Whether the removal ends before the interruption is not the test's to say.
            var removal = Task.Run(async () => await writer.DeleteChainAsync(Token), Token);
            await Task.Delay(i, Token);
            await host.InterruptAsync(chain, writer);
            await removal.ContinueWith(_ => { }, Token, TaskContinuationOptions.None, TaskScheduler.Default);
            await writer.DisposeAsync();
            await host.WaitForAbandonedLeaseAsync(Token);

            bool isListed = (await ListChainsAsync(target, chain.RepositoryId)).Length > 0;

            await using (var reader = await target.OpenReaderAsync(chain, Token))
            {
                string[] keys = await ListAsync(reader, string.Empty);
                keys.Contains(BackupChainLayout.ChainInfoFileKey).ShouldBe(isListed);

                if (!isListed)
                    keys.ShouldBeEmpty();
            }

            if (!isListed)
                continue;

            await using (var next = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
                await next.DeleteChainAsync(Token);

            (await ListChainsAsync(target, chain.RepositoryId)).ShouldBeEmpty();
        }
    }

    // --- Content ---

    [TestMethod]
    public async Task Content_OfAnyLength_IsReadAsItWasPut_FromAnyOffset()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        int part = host.PartLength;

        await using var writer = await CreateChainAsync(target, chain);
        await using var reader = await target.OpenReaderAsync(chain, Token);

        foreach (int length in (int[])[0, 1, part - 1, part, part + 1, (3 * part) + 1])
        {
            byte[] content = RandomContent(length);
            uint checksum = Crc32C.Compute(content);
            string key = NewVariantKey();
            string planKey = BackupChainLayout.GetPlanKey(length + 1);

            // From a stream that cannot seek and gives a little at a time.
            await writer.PutAsync(key, new BackupContent(length, checksum, _ => new(new BackupTestSupport.PieceStream(content, 10_007))), Token);
            await writer.CommitAsync(planKey, BackupContent.FromBytes(content, checksum), BackupCondition.MustNotExist, Token);

            foreach (string read in (string[])[key, planKey])
            {
                foreach (int offset in (int[])[0, length / 2, Math.Max(length - 1, 0), length])
                {
                    await using var stream = await reader.OpenReadAsync(read, offset, Token);

                    stream.Info.Key.ShouldBe(read);
                    stream.Info.Length.ShouldBe(length);
                    (stream.Info.Crc32C ?? checksum).ShouldBe(checksum);
                    (await ReadToEndAsync(stream)).AsSpan().SequenceEqual(content.AsSpan(offset)).ShouldBeTrue($"{length} bytes from {offset}");
                }

                await ShouldFailAsync(BackupTargetErrorKind.Mismatch, async () => await reader.OpenReadAsync(read, length + 1, Token));
                await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await reader.OpenReadAsync(read, -1, Token));
            }
        }

        await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await reader.OpenReadAsync(NewVariantKey(), 0, Token));
    }

    [TestMethod]
    public async Task Content_OfAnotherLengthOrChecksum_IsAMismatch_AndLeavesWhatWasThere()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string newKey = NewVariantKey();
        string existingKey = NewVariantKey();
        string planKey = BackupChainLayout.GetPlanKey(1);
        string newPlanKey = BackupChainLayout.GetPlanKey(2);

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(existingKey, Content([1, 2, 3]), Token);
        await writer.CommitAsync(planKey, Content([1, 2, 3]), BackupCondition.MustNotExist, Token);

        foreach (int length in (int[])[2, host.PartLength, (2 * host.PartLength) + 1])
        {
            byte[] content = RandomContent(length);
            uint checksum = Crc32C.Compute(content);

            BackupContent[] wrong =
            [
                new(length - 1, null, _ => new(new MemoryStream(content))),
                new(length + 1, null, _ => new(new MemoryStream(content))),
                new(0, null, _ => new(new MemoryStream(content))),
                new(length, checksum ^ 1, _ => new(new MemoryStream(content))),
            ];

            foreach (var part in wrong)
            {
                foreach (string key in (string[])[newKey, existingKey])
                    await ShouldFailAsync(BackupTargetErrorKind.Mismatch, async () => await writer.PutAsync(key, part, Token));

                foreach (string key in (string[])[newPlanKey, planKey])
                {
                    await ShouldFailAsync(
                        BackupTargetErrorKind.Mismatch, async () => await writer.CommitAsync(key, part, BackupCondition.None, Token));
                }
            }
        }

        await writer.FlushAsync(Token);
        (await ListAsync(writer, string.Empty)).ShouldBe(Sorted(BackupChainLayout.ChainInfoFileKey, existingKey, planKey));
        (await ReadAsync(writer, existingKey)).ShouldBe([1, 2, 3]);
        (await ReadAsync(writer, planKey)).ShouldBe([1, 2, 3]);
    }

    [TestMethod]
    public async Task Stream_OfAnObjectThatIsReplacedOrDeleted_NeverGivesContentOfTwo()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        byte[] before = [.. Enumerable.Repeat((byte)1, 3 * host.PartLength)];
        byte[] after = [.. Enumerable.Repeat((byte)2, 3 * host.PartLength)];

        await using var writer = await CreateChainAsync(target, chain);
        await using var reader = await target.OpenReaderAsync(chain, Token);

        foreach (bool delete in (bool[])[false, true])
        {
            string key = NewVariantKey();
            await writer.PutAsync(key, Content(before), Token);
            await writer.FlushAsync(Token);

            await using var stream = await reader.OpenReadAsync(key, 0, Token);
            byte[] start = new byte[10];
            await stream.Content.ReadExactlyAsync(start, Token);

            Task change;

            if (delete)
                change = writer.DeleteAsync([key], Token).AsTask();
            else
                change = writer.PutAsync(key, Content(after), Token).AsTask();

            // A target on which an open file stands in the way of its replacement gives up after a time, which is a failure that can be repeated.
            await ShouldSucceedOrBeUnreachableAsync(change);
            await ShouldSucceedOrBeUnreachableAsync(writer.FlushAsync(Token).AsTask());

            try
            {
                byte[] rest = await ReadToEndAsync(stream);
                (start.Length + rest.Length).ShouldBe(before.Length);
                rest.ShouldAllBe(b => b == 1);
            }
            catch (BackupTargetException)
            {
                // A stream may fail instead.
            }
        }

        static async Task ShouldSucceedOrBeUnreachableAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Unreachable)
            {
            }
        }
    }

    [TestMethod]
    public async Task Replacement_NeverMakesAKeyOrAChainLookMissing_AndIsReadWhole()
    {
        const int Count = 50;

        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string key = NewVariantKey();
        string planKey = BackupChainLayout.GetPlanKey(1);
        string[] allKeys = Sorted(key, planKey, BackupChainLayout.ChainInfoFileKey);

        await using var writer = await CreateChainAsync(target, chain);
        await writer.PutAsync(key, Content(GetContent(1)), Token);
        await writer.CommitAsync(planKey, Content(GetContent(1)), BackupCondition.MustNotExist, Token);

        var replacing = Task.Run(async () =>
        {
            for (int length = 2; length <= Count; length++)
            {
                await RepeatAsync(async () => await writer.PutAsync(key, Content(GetContent(length)), Token));
                await RepeatAsync(async () => await writer.FlushAsync(Token));
                await RepeatAsync(async () => await writer.CommitAsync(planKey, Content(GetContent(length)), BackupCondition.None, Token));
                await RepeatAsync(async () => await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, ChainInfo(chain), BackupCondition.None, Token));
            }
        });

        // Whoever reads holds no lease.
        var reading = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            await using var reader = await target.OpenReaderAsync(chain, Token);

            while (!replacing.IsCompleted)
            {
                foreach (string replaced in (string[])[key, planKey])
                {
                    await using (var stream = await reader.OpenReadAsync(replaced, 0, Token))
                    {
                        ShouldBeOneContent(stream.Info);
                        (await ReadToEndAsync(stream)).ShouldBe(GetContent((int)stream.Info.Length));
                    }

                    ShouldBeOneContent((await reader.TryGetInfoAsync(replaced, Token)).ShouldNotBeNull());
                }

                (await reader.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)).ShouldNotBeNull();
                var infos = new List<BackupObjectInfo>();

                await foreach (var info in reader.ListAsync(string.Empty, Token))
                    infos.Add(info);

                infos.Select(i => i.Key).ShouldBe(allKeys);

                foreach (var info in infos.Where(i => i.Key is not BackupChainLayout.ChainInfoFileKey))
                    ShouldBeOneContent(info);

                (await ListChainsAsync(target, chain.RepositoryId)).ShouldBe([chain]);
                await Task.Delay(1, Token);
            }
        }));

        await Task.WhenAll([replacing, .. reading]);
        (await ReadAsync(writer, key)).ShouldBe(GetContent(Count));

        // The length says which content it is.
        static byte[] GetContent(int length) => [.. Enumerable.Repeat((byte)length, length)];

        static void ShouldBeOneContent(BackupObjectInfo info)
        {
            info.Length.ShouldBeInRange(1, Count);

            if (info.Crc32C is { } checksum)
                checksum.ShouldBe(Crc32C.Compute(GetContent((int)info.Length)));
        }

        // A target on which an open file stands in the way of its replacement can give up after a time.
        static async Task RepeatAsync(Func<Task> call)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await call();
                    return;
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Unreachable && attempt < 20)
                {
                }
            }
        }
    }

    // --- Keys ---

    [TestMethod]
    public async Task Keys_WithEveryCharacterThatTheyCanHave_AreKeptApart()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string group = BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid) + "/";
        string longest = new('v', TouchMarker.MaxVariantIdLength);

        // The names of a group (see RepoGroupEntryName), with extensions that are not letters, and a name that a system reserves.
        string[] names =
        [
            "$main", "$main.c#", "$main.jpg", "thumb.$main.jpg.alias", "thumb.jpg", "thumb@1.$main..alias", "thumb@1.del", "thumb@1.thumb@2.c#.alias",
            "thumb@2.c#", "thumb@2147483647.jpg", "con.jpg", "thumb.a+b%20 &='()", "thumb.ü", longest + ".jpg", longest,
        ];

        await using var writer = await CreateChainAsync(target, chain);

        for (int i = 0; i < names.Length; i++)
            await writer.PutAsync(group + names[i], Content([(byte)i]), Token);

        await writer.FlushAsync(Token);
        await using var reader = await target.OpenReaderAsync(chain, Token);

        for (int i = 0; i < names.Length; i++)
        {
            (await reader.TryGetInfoAsync(group + names[i], Token)).ShouldNotBeNull(names[i]).Key.ShouldBe(group + names[i]);
            (await ReadAsync(reader, group + names[i])).ShouldBe([(byte)i], names[i]);
        }

        (await ListAsync(reader, group)).ShouldBe(Sorted([.. names.Select(n => group + n)]));

        string[] deleted = [.. names.Where(n => !n.StartsWith("$main", StringComparison.Ordinal)).Select(n => group + n)];
        (await writer.DeleteAsync(deleted, Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);
        (await ListAsync(reader, group)).ShouldBe([group + "$main", group + "$main.c#", group + "$main.jpg"]);
    }

    [TestMethod]
    public async Task Keys_OfTheObjectsThatACommitPuts_HaveNoOtherWay()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string key = NewVariantKey();

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);

        foreach (string commitKey in (string[])[BackupChainLayout.ChainInfoFileKey, BackupChainLayout.GetManifestKey(1), BackupChainLayout.GetPlanKey(1)])
            await Should.ThrowAsync<ArgumentException>(async () => await writer.PutAsync(commitKey, Content([1]), Token), commitKey);

        await Should.ThrowAsync<ArgumentException>(async () => await writer.CommitAsync(key, Content([1]), BackupCondition.None, Token));

        // And chain.info goes only with the chain.
        await Should.ThrowAsync<ArgumentException>(async () => await writer.DeleteAsync([BackupChainLayout.ChainInfoFileKey], Token));

        await writer.FlushAsync(Token);
        (await ListAsync(writer, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey]);
    }

    // --- Chains ---

    [TestMethod]
    public async Task ListChains_GivesThoseThatHaveAChainInfo_OfOneRepositoryOrOfAll()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        (await ListChainsAsync(target, null)).ShouldBeEmpty();

        var first = NewChain();
        var second = first with { ChainId = Guid.NewGuid() };
        var other = NewChain();
        var halfCreated = first with { ChainId = Guid.NewGuid() };

        foreach (var chain in (BackupChainAddress[])[first, second, other])
            await (await CreateChainAsync(target, chain)).DisposeAsync();

        // One whose writer ended before its first commit, and one that is being created.
        await using (var writer = await target.OpenWriterAsync(halfCreated, BackupChainOpenMode.CreateIfMissing, Token))
        {
            await writer.PutAsync(NewVariantKey(), Content([1]), Token);
            await writer.FlushAsync(Token);
            await ShouldBeListedAsync();
        }

        await ShouldBeListedAsync();

        // It has to be created again, and then it is there.
        await ShouldFailAsync(
            BackupTargetErrorKind.NotFound, async () => await target.OpenWriterAsync(halfCreated, BackupChainOpenMode.Existing, Token));
        await using var next = await CreateChainAsync(target, halfCreated);
        (await ListChainsAsync(target, first.RepositoryId)).ShouldBe([first, second, halfCreated], ignoreOrder: true);

        async Task ShouldBeListedAsync()
        {
            (await ListChainsAsync(target, null)).ShouldBe([first, second, other], ignoreOrder: true);
            (await ListChainsAsync(target, first.RepositoryId)).ShouldBe([first, second], ignoreOrder: true);
            (await ListChainsAsync(target, other.RepositoryId)).ShouldBe([other]);
            (await ListChainsAsync(target, Guid.NewGuid())).ShouldBeEmpty();
        }
    }

    [TestMethod]
    public async Task Open_OfAChainThatIsMissing_IsNotFoundForAWriterOfAnExistingOne_AndCreatesNothing()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();

        for (int i = 0; i < 2; i++)
            await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token));

        // To a reader it looks like a chain that holds nothing.
        await using (var reader = await target.OpenReaderAsync(chain, Token))
        {
            (await reader.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)).ShouldBeNull();
            (await ListAsync(reader, string.Empty)).ShouldBeEmpty();
            await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await reader.OpenReadAsync(BackupChainLayout.ChainInfoFileKey, 0, Token));
        }

        (await ListChainsAsync(target, null)).ShouldBeEmpty();

        // Nothing holds it either.
        await using var writer = await CreateChainAsync(target, chain);
        (await ListChainsAsync(target, null)).ShouldBe([chain]);
    }

    // --- What a derived class gives ---

    private protected abstract ValueTask<BackupTargetTestHost> CreateHostAsync();

    // --- Helpers ---

    private static BackupChainAddress NewChain() => new(Guid.NewGuid(), Guid.NewGuid());

    private static string NewVariantKey() => $"{BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid)}/thumb.jpg";

    private static IEnumerable<string> NewVariantKeys(int count) => Enumerable.Range(0, count).Select(_ => NewVariantKey());

    // By the bytes themselves and not by BackupKeyOrder, so that an error in that would show.
    private static string[] Sorted(params string[] keys)
    {
        return [.. keys.OrderBy(Encoding.UTF8.GetBytes, Comparer<byte[]>.Create((x, y) => x.AsSpan().SequenceCompareTo(y)))];
    }

    private static BackupContent Content(byte[] content) => BackupContent.FromBytes(content);

    // Valid content, with a write ID of its own each time.
    private static byte[] ChainInfoBytes(BackupChainAddress chain) => NewChainInfo(chain).GetContent(Guid.NewGuid());

    private static BackupContent ChainInfo(BackupChainAddress chain) => Content(ChainInfoBytes(chain));

    private static BackupChainInfoFile NewChainInfo(BackupChainAddress chain)
    {
        return new BackupChainInfoFile(chain.ChainId, chain.RepositoryId, BackupTargetContent.AllFiles, _policy);
    }

    private static byte[] RandomContent(int length)
    {
        byte[] content = new byte[length];
        Random.Shared.NextBytes(content);

        return content;
    }

    private static void SkipUnless(bool canRun, string what)
    {
        if (!canRun)
            throw new AssertInconclusiveException($"The tests cannot {what} of this kind of target.");
    }

    private static async Task ShouldFailAsync(BackupTargetErrorKind kind, Func<Task> action)
    {
        (await Should.ThrowAsync<BackupTargetException>(action)).Kind.ShouldBe(kind);
    }

    // A chain with its first commit made.
    private async Task<BackupChainWriter> CreateChainAsync(BackupTarget target, BackupChainAddress chain)
    {
        var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, ChainInfo(chain), BackupCondition.MustNotExist, Token);

        return writer;
    }

    // A chain with an object of each kind.
    private async Task<BackupChainWriter> CreateFullChainAsync(BackupTarget target, BackupChainAddress chain)
    {
        var writer = await CreateChainAsync(target, chain);
        var file = FileId.CreateSecure().Guid;

        string[] keys = [$"{BackupChainLayout.GetGroupKey(file)}/$main.jpg", BackupChainLayout.GetIndeterminateKey(file), .. NewVariantKeys(20)];
        await PutAllAsync(writer, keys, [1]);
        await writer.CommitAsync(BackupChainLayout.GetManifestKey(1), Content([1]), BackupCondition.MustNotExist, Token);
        await writer.CommitAsync(BackupChainLayout.GetPlanKey(2), Content([1]), BackupCondition.MustNotExist, Token);

        return writer;
    }

    private async Task MarkAsBeingDeletedAsync(BackupChainWriter writer, BackupChainAddress chain)
    {
        var info = NewChainInfo(chain) with { Closing = new BackupChainClosing(null, null), IsBeingDeleted = true };
        string tag = (await writer.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)).ShouldNotBeNull().Tag.ShouldNotBeNull();
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(info.GetContent(Guid.NewGuid())), BackupCondition.MustMatch(tag), Token);
    }

    private async Task PutAllAsync(BackupChainWriter writer, IReadOnlyList<string> keys, byte[] content)
    {
        await Parallel.ForEachAsync(
            keys,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Token },
            async (key, ct) => await writer.PutAsync(key, Content(content), ct));
    }

    private async Task EndAsync(BackupTargetTestHost host, BackupChainAddress chain, BackupChainWriter writer, bool interrupt)
    {
        if (interrupt)
        {
            await host.InterruptAsync(chain, writer);
            await host.WaitForAbandonedLeaseAsync(Token);
        }

        await writer.DisposeAsync();
    }

    private async Task ShouldBeWholeOrMissingAsync(BackupChainReader reader, string key, byte[] content)
    {
        if (await reader.TryGetInfoAsync(key, Token) is not { } info)
            return;

        // What can be seen is there to stay.
        info.Length.ShouldBe(content.Length);
        (await ReadAsync(reader, key)).AsSpan().SequenceEqual(content).ShouldBeTrue(key);
    }

    private async Task<byte[]> ReadAsync(BackupChainReader reader, string key)
    {
        await using var stream = await reader.OpenReadAsync(key, 0, Token);
        return await ReadToEndAsync(stream);
    }

    private async Task<byte[]> ReadToEndAsync(BackupObjectStream stream)
    {
        var content = new MemoryStream();
        await stream.Content.CopyToAsync(content, Token);

        return content.ToArray();
    }

    private async Task<string[]> ListAsync(BackupChainReader reader, string prefix)
    {
        var keys = new List<string>();

        await foreach (var info in reader.ListAsync(prefix, Token))
            keys.Add(info.Key);

        return [.. keys];
    }

    private async Task<BackupChainAddress[]> ListChainsAsync(BackupTarget target, Guid? repositoryId)
    {
        var chains = new List<BackupChainAddress>();

        await foreach (var chain in target.ListChainsAsync(repositoryId, Token))
            chains.Add(chain);

        return [.. chains];
    }

    private sealed class ByteArrayComparer : IEqualityComparer<byte[]>
    {
        public static ByteArrayComparer Instance { get; } = new();

        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj) => obj.Length;
    }

    // Gives a number of bytes and then fails, or cancels and waits for whoever reads it to notice.
    private sealed class BreakingStream(int length, CancellationTokenSource? cancellation) : Stream
    {
        public const string FailureMessage = "The content cannot be read any further.";

        private int _remaining = length;

        public bool IsDisposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining is 0)
            {
                if (cancellation is null)
                    throw new IOException(FailureMessage);

                await cancellation.CancelAsync();
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            }

            int count = Math.Min(buffer.Length, _remaining);
            buffer.Span[..count].Clear();
            _remaining -= count;

            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("The content is read asynchronously.");

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
