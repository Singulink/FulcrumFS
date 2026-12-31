using System.Runtime.CompilerServices;
using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;

namespace FulcrumFS;

// What every kind of backup target promises (the plan's 10.1; see BackupTarget, BackupChainReader and BackupChainWriter). A kind of target is supported when a
// class that is derived from this one for it passes. The derived class gives a host, which makes a storage for each test (see BackupTargetTestHost).
//
// The tests ask for nothing that only some kinds of target can do. They put valid content where a target may look at it (chain.info), replace or delete a main
// file or a manifest only where they ask the host whether the target refuses that, and rely on no more than the contract: what is not flushed is never expected
// to be there or not to be. Errors are brought about by the host, as far as it can.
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

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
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

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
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

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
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
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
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

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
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

        await using var writer = await CreateChainAsync(target, chain);
        await using var reader = await target.OpenReaderAsync(chain, Token);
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
            await using var writer = await CreateFullChainAsync(target, chain);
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

    // --- What runs when a writer ends ---

    [TestMethod]
    public async Task Commit_MakesTheDeletionsBeforeItDurable_AsAFlushDoes()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt, "interrupt a writer");

        var chain = NewChain();
        string[] keys = [.. NewVariantKeys(20)];

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PutAllAsync(writer, keys, [1]);
        await writer.FlushAsync(Token);

        (await writer.DeleteAsync(keys, Token)).ShouldBeEmpty();
        await writer.CommitAsync(BackupChainLayout.GetPlanKey(1), Content([1]), BackupCondition.MustNotExist, Token);
        await EndAsync(host, chain, writer, interrupt: true);

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        (await ListAsync(next, "files/")).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Replacement_ThatWasFlushedOrCommitted_IsDurable()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt, "interrupt a writer");

        var chain = NewChain();
        string key = NewVariantKey();
        string planKey = BackupChainLayout.GetPlanKey(1);

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(key, Content([1]), Token);
        await writer.CommitAsync(planKey, Content([1]), BackupCondition.MustNotExist, Token);

        await writer.PutAsync(key, Content([2, 2]), Token);
        await writer.FlushAsync(Token);
        await writer.CommitAsync(planKey, Content([2, 2]), BackupCondition.None, Token);
        byte[] info = ChainInfoBytes(chain);
        string tag = (await writer.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)).ShouldNotBeNull().Tag.ShouldNotBeNull();
        tag = await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(info), BackupCondition.MustMatch(tag), Token);
        await EndAsync(host, chain, writer, interrupt: true);

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        (await ReadAsync(next, key)).ShouldBe([2, 2]);
        (await ReadAsync(next, planKey)).ShouldBe([2, 2]);
        (await ReadAsync(next, BackupChainLayout.ChainInfoFileKey)).ShouldBe(info);
        (await next.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)).ShouldNotBeNull().Tag.ShouldBe(tag);
    }

    [TestMethod]
    public async Task Put_ThatRunsWhenItsWriterIsInterrupted_ShowsNothing()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt, "interrupt a writer");

        var chain = NewChain();
        string[] keys = [NewVariantKey(), NewVariantKey()];
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(keys[1], Content([1, 2, 3]), Token);
        await writer.FlushAsync(Token);

        var puts = await StartPutsAsync(host, writer, keys);
        await host.InterruptAsync(chain, writer);
        await puts.EndAsync();
        await writer.DisposeAsync();
        await host.WaitForAbandonedLeaseAsync(Token);

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        await ShouldBeAsBeforeAsync(next, keys);
    }

    [TestMethod]
    public async Task Put_ThatRunsWhenItsWriterIsDisposed_Fails_AndIsNotSeenUnderTheNextWriter()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string[] keys = [NewVariantKey(), NewVariantKey()];
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(keys[1], Content([1, 2, 3]), Token);
        await writer.FlushAsync(Token);

        var puts = await StartPutsAsync(host, writer, keys);
        await writer.DisposeAsync();

        // A target need not give the lease up while something may still be on its way to it.
        await host.WaitForAbandonedLeaseAsync(Token);

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        (await puts.EndAsync()).ShouldAllBe(e => e is ObjectDisposedException);
        await ShouldBeAsBeforeAsync(next, keys);
    }

    [TestMethod]
    public async Task Put_ThatRunsWhenTheLeaseIsLost_IsNotSeenUnderTheNextWriter()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanTakeLeaseAway, "take a lease away");

        var chain = NewChain();
        string[] keys = [NewVariantKey(), NewVariantKey()];
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(keys[1], Content([1, 2, 3]), Token);
        await writer.FlushAsync(Token);

        var puts = await StartPutsAsync(host, writer, keys);
        await host.TakeLeaseAwayAsync(chain, writer);
        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);

        // It can end before the target asks whether the lease is still held, but nobody can flush it any more.
        (await puts.EndAsync()).ShouldAllBe(e => e == null || (e is BackupTargetException && ((BackupTargetException)e).Kind == BackupTargetErrorKind.LeaseLost));
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.FlushAsync(Token));
        await ShouldBeAsBeforeAsync(next, keys);
    }

    [TestMethod]
    public async Task Dispose_OfAWriterThatLostItsLease_LeavesTheNextWriterItsOwn()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanTakeLeaseAway, "take a lease away");

        var chain = NewChain();
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await host.TakeLeaseAwayAsync(chain, writer);
        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);

        await writer.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(async () => await writer.FlushAsync(Token));

        await ShouldFailAsync(
            BackupTargetErrorKind.LeaseHeld, async () => await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token));
        next.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await next.PutAsync(NewVariantKey(), Content([1]), Token);
        await next.FlushAsync(Token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lease_ThatSeveralWantAtOnce_HasOneHolder(bool isThere)
    {
        await using var host = await CreateHostAsync();

        for (int run = 0; run < 5; run++)
        {
            var chain = NewChain();

            if (isThere)
                await (await CreateChainAsync(host.GetTarget(), chain)).DisposeAsync();

            var writers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                try
                {
                    return await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld)
                {
                    return null;
                }
            })));

            await using var holder = writers.OfType<BackupChainWriter>().ShouldHaveSingleItem();

            // Also while the chain has no chain.info yet.
            await ShouldFailAsync(
                BackupTargetErrorKind.LeaseHeld, async () => await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token));
            await holder.PutAsync(NewVariantKey(), Content([1]), Token);
            await holder.FlushAsync(Token);
        }
    }

    // --- What else is seen of a put or a commit ---

    [TestMethod]
    public async Task List_WhileAPutRuns_ShowsNothingOfIt_AndAfterItOnlyWhatCanBeRead()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();

        await using var writer = await CreateChainAsync(target, chain);
        await using var reader = await target.OpenReaderAsync(chain, Token);

        for (int i = 0; i < 5; i++)
        {
            string[] keys = [NewVariantKey(), NewVariantKey()];
            await writer.PutAsync(keys[1], Content([1, 2, 3]), Token);
            await writer.FlushAsync(Token);

            var puts = await StartPutsAsync(host, writer, keys);

            foreach (var user in (BackupChainReader[])[writer, reader])
                await ShouldBeAsBeforeAsync(user, keys);

            (await puts.EndAsync()).ShouldAllBe(e => e == null);

            // An apply goes by the lengths of a listing, so what is in it has to be there.
            foreach (string key in keys)
            {
                await foreach (var info in reader.ListAsync(key, Token))
                    (await ReadAsync(reader, key)).LongLength.ShouldBeOneOf(info.Length, puts.Length);
            }

            await writer.FlushAsync(Token);

            foreach (string key in keys)
                (await ReadAsync(reader, key)).LongLength.ShouldBe(puts.Length);
        }
    }

    [TestMethod]
    public async Task Content_ThatCannotBeOpened_ComesOutAsItIs_AndContentIsClosedAlways()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string key = NewVariantKey();
        string planKey = BackupChainLayout.GetPlanKey(1);

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);

        foreach (int length in (int[])[1, (2 * host.PartLength) + 1])
        {
            // An apply goes by the type of what its content throws.
            var failure = new KeyNotFoundException("The source has gone.");
            var missing = new BackupContent(length, null, _ => throw failure);
            (await Should.ThrowAsync<KeyNotFoundException>(async () => await writer.PutAsync(key, missing, Token))).ShouldBeSameAs(failure);
            (await Should.ThrowAsync<KeyNotFoundException>(async () => await writer.CommitAsync(planKey, missing, BackupCondition.None, Token)))
                .ShouldBeSameAs(failure);

            // It is no put, so nothing is left to flush.
            await writer.DeleteAsync([key], Token);
            (await ListAsync(writer, string.Empty)).ShouldBe([BackupChainLayout.ChainInfoFileKey]);
        }

        var streams = new List<MemoryStream>();
        var content = new BackupContent(3, null, _ =>
        {
            streams.Add(new MemoryStream([1, 2, 3]));
            return new(streams[^1]);
        });

        await writer.PutAsync(key, content, Token);
        await writer.CommitAsync(planKey, content, BackupCondition.None, Token);
        streams.Count.ShouldBeGreaterThanOrEqualTo(2);
        streams.ShouldAllBe(s => !s.CanRead);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_WhoseContentFails_OrThatIsCancelled_ShowsNothing_AndLeavesWhatWasThere(bool cancel)
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string existingKey = BackupChainLayout.GetPlanKey(1);
        string newKey = BackupChainLayout.GetPlanKey(2);

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.CommitAsync(existingKey, Content([1, 2, 3]), BackupCondition.MustNotExist, Token);

        foreach (string key in (string[])[newKey, existingKey])
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var content = new BackupContent(host.PartLength * 2, null, _ => new(new BreakingStream(host.PartLength + 1, cancel ? cancellation : null)));
            var commit = writer.CommitAsync(key, content, BackupCondition.None, cancellation.Token).AsTask();

            if (cancel)
                await Should.ThrowAsync<OperationCanceledException>(() => commit);
            else
                (await Should.ThrowAsync<IOException>(() => commit)).Message.ShouldBe(BreakingStream.FailureMessage);
        }

        await writer.FlushAsync(Token);
        (await ListAsync(writer, string.Empty)).ShouldBe([existingKey, BackupChainLayout.ChainInfoFileKey]);
        (await ReadAsync(writer, existingKey)).ShouldBe([1, 2, 3]);
    }

    [TestMethod]
    public async Task Failure_OfOneCall_LosesNoneOfThePutsBeforeIt()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string planKey = BackupChainLayout.GetPlanKey(1);
        string[] keys = [.. NewVariantKeys(10)];

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.CommitAsync(planKey, Content([1]), BackupCondition.MustNotExist, Token);

        await PutAllAsync(writer, keys[..5], [1]);
        var wrong = new BackupContent(5, null, _ => new(new MemoryStream([1])));
        await ShouldFailAsync(BackupTargetErrorKind.Mismatch, async () => await writer.PutAsync(NewVariantKey(), wrong, Token));
        await writer.FlushAsync(Token);
        (await ListAsync(writer, "files/")).ShouldBe(Sorted(keys[..5]));

        await PutAllAsync(writer, keys[5..], [1]);
        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(planKey, Content([2]), BackupCondition.MustNotExist, Token));
        await writer.FlushAsync(Token);
        (await ListAsync(writer, "files/")).ShouldBe(Sorted(keys));
    }

    [TestMethod]
    public async Task Commit_MustNotExist_OfAChainInfoThatIsThere_IsAConflict()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        await (await CreateChainAsync(target, chain)).DisposeAsync();

        // As two that create the same chain, one after the other.
        await using var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
        byte[] before = await ReadAsync(writer, BackupChainLayout.ChainInfoFileKey);
        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict,
            async () => await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, ChainInfo(chain), BackupCondition.MustNotExist, Token));
        (await ReadAsync(writer, BackupChainLayout.ChainInfoFileKey)).ShouldBe(before);
    }

    [TestMethod]
    public async Task Read_FromAnOffset_SaysWhichObjectItIs()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string key = BackupChainLayout.GetPlanKey(1);
        int length = (2 * host.PartLength) + 1;

        await using var writer = await CreateChainAsync(target, chain);
        string tag = await writer.CommitAsync(key, Content(RandomContent(length)), BackupCondition.MustNotExist, Token);
        await using var reader = await target.OpenReaderAsync(chain, Token);

        // Whoever goes on with a download that broke off compares these.
        foreach (int offset in (int[])[0, 1, host.PartLength, length - 1, length])
        {
            await using var stream = await reader.OpenReadAsync(key, offset, Token);
            stream.Info.Tag.ShouldBe(tag, $"offset {offset}");
            stream.Info.Length.ShouldBe(length, $"offset {offset}");
        }
    }

    [TestMethod]
    public async Task DeleteChain_OfOneThatWasOnlyHalfCreated_LeavesNothing()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.RemovesChains, "remove a chain");

        var target = host.GetTarget();
        var chain = NewChain();

        await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token))
        {
            await PutAllAsync(writer, [.. NewVariantKeys(5)], [1]);
            await writer.FlushAsync(Token);
        }

        await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token))
            await writer.DeleteChainAsync(Token);

        await using var reader = await target.OpenReaderAsync(chain, Token);
        (await ListAsync(reader, string.Empty)).ShouldBeEmpty();
    }

    // --- What a trim does ---

    [TestMethod]
    public async Task Delete_OfMainFilesAndManifests_IsMade_OrRefusedForThoseKeysAlone()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string mainKey = NewMainKey();
        string variantKey = mainKey.Replace("$main.jpg", "thumb.jpg", StringComparison.Ordinal);
        string otherMainKey = NewMainKey();
        string manifestKey = BackupChainLayout.GetManifestKey(1);
        string otherManifestKey = BackupChainLayout.GetManifestKey(2);
        string[] allKeys = [mainKey, variantKey, otherMainKey, manifestKey, otherManifestKey, BackupChainLayout.ChainInfoFileKey];

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PutAllAsync(writer, [mainKey, variantKey, otherMainKey], [1]);
        await writer.CommitAsync(manifestKey, Content([1]), BackupCondition.MustNotExist, Token);
        await writer.CommitAsync(otherManifestKey, Content([2]), BackupCondition.MustNotExist, Token);

        // The groups first, and the manifest that names them after a flush.
        ShouldBeAnswered(await writer.DeleteAsync([variantKey, mainKey], Token), mainKey);
        await writer.FlushAsync(Token);
        ShouldBeAnswered(await writer.DeleteAsync([manifestKey], Token), manifestKey);
        await writer.FlushAsync(Token);

        (await ListAsync(writer, string.Empty)).ShouldBe(Sorted([.. allKeys.Except(host.IsWriteOnce ? [variantKey] : [variantKey, mainKey, manifestKey])]));

        // Made again after an interruption.
        ShouldBeAnswered(await writer.DeleteAsync([mainKey, variantKey, manifestKey], Token), mainKey, manifestKey);
        await writer.FlushAsync(Token);

        void ShouldBeAnswered(IReadOnlyList<BackupDeleteFailure> failures, params string[] refusedKeys)
        {
            failures.Select(f => f.Key).ShouldBe(host.IsWriteOnce ? refusedKeys : [], ignoreOrder: true);
            failures.ShouldAllBe(f => f.Exception.Kind == BackupTargetErrorKind.Refused);
        }
    }

    [TestMethod]
    public async Task Replacement_OfAMainFileOrAManifest_IsMadeOrRefused_AndTheSameContentIsPutAgain()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string mainKey = NewMainKey();
        string manifestKey = BackupChainLayout.GetManifestKey(1);

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.PutAsync(mainKey, Content([1, 2, 3]), Token);
        await writer.CommitAsync(manifestKey, Content([1, 2, 3]), BackupCondition.MustNotExist, Token);

        // As after an answer that was lost.
        await writer.PutAsync(mainKey, Content([1, 2, 3]), Token);
        await writer.FlushAsync(Token);
        (await ReadAsync(writer, mainKey)).ShouldBe([1, 2, 3]);

        if (host.IsWriteOnce)
        {
            await ShouldFailAsync(BackupTargetErrorKind.Refused, async () => await writer.PutAsync(mainKey, Content([4]), Token));
            await ShouldFailAsync(
                BackupTargetErrorKind.Refused, async () => await writer.CommitAsync(manifestKey, Content([4]), BackupCondition.None, Token));
        }
        else
        {
            await writer.PutAsync(mainKey, Content([4]), Token);
            await writer.CommitAsync(manifestKey, Content([4]), BackupCondition.None, Token);
        }

        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(manifestKey, Content([5]), BackupCondition.MustNotExist, Token));

        // Nothing was put that a flush would have to come before.
        await writer.DeleteAsync([NewVariantKey()], Token);
        await writer.FlushAsync(Token);
        (await ReadAsync(writer, mainKey)).ShouldBe(host.IsWriteOnce ? [1, 2, 3] : [4]);
        (await ReadAsync(writer, manifestKey)).ShouldBe(host.IsWriteOnce ? [1, 2, 3] : [4]);
    }

    [TestMethod]
    public async Task TrimsItself_IsSaidByEveryTargetOfTheStorage_AndOneThatDoesLeavesNoTrimToItsCallers()
    {
        await using var host = await CreateHostAsync();

        for (int i = 0; i < 3; i++)
            host.GetTarget().TrimsItself.ShouldBe(host.TrimsItself);

        // A run makes no trim on such a target, so a caller that could make one would only be somebody who should not. The tests of the two say what is refused.
        (host.IsWriteOnce, host.RemovesChains).ShouldBe((host.TrimsItself, !host.TrimsItself));
    }

    // --- How long a lease is held ---

    [TestMethod]
    public async Task LeaseHeld_SaysHowLongToWait_IfTheLeaseRunsForAPeriod()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);

        // Whoever has no next time waits for that long, and does not without it.
        for (int i = 0; i < 2; i++)
            ShouldSayHowLong(host, await GetLeaseHeldAsync(host, chain));
    }

    [TestMethod]
    public async Task Lease_OfAWriterThatWasInterrupted_IsHeldUntilItsPeriodEnds()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt, "interrupt a writer");
        SkipUnless(host, BackupTargetTestAbility.MoveTheClockOfTheLease);

        var chain = NewChain();
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await host.InterruptAsync(chain, writer);

        // The period may begin only now, for a target that has to see that the lease does not change any more.
        var held = await GetLeaseHeldAsync(host, chain);
        ShouldSayHowLong(host, held);

        host.Advance(held.RetryAfter!.Value - TimeSpan.FromSeconds(2));
        held = await GetLeaseHeldAsync(host, chain);
        held.RetryAfter.ShouldNotBeNull().ShouldBeInRange(TimeSpan.FromTicks(1), TimeSpan.FromSeconds(2));
        host.Advance(TimeSpan.FromSeconds(1));
        await GetLeaseHeldAsync(host, chain);

        // What it was told is enough.
        host.Advance(TimeSpan.FromSeconds(1));
        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
    }

    [TestMethod]
    public async Task Open_OfAnExistingChainThatIsHeldAndHasNoChainInfo_IsNotFound()
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();

        // Whoever opens an existing chain has seen its chain.info before, so it is gone, and no wait for the holder brings it back.
        await using var writer = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
        await ShouldFailAsync(
            BackupTargetErrorKind.NotFound, async () => await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token));
        await ShouldFailAsync(
            BackupTargetErrorKind.LeaseHeld, async () => await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token));

        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, ChainInfo(chain), BackupCondition.MustNotExist, Token);
        await GetLeaseHeldAsync(host, chain);
    }

    // --- Errors ---

    [TestMethod]
    [DataRow(nameof(BackupTargetTestCall.Read))]
    [DataRow(nameof(BackupTargetTestCall.Put))]
    [DataRow(nameof(BackupTargetTestCall.Flush))]
    [DataRow(nameof(BackupTargetTestCall.Commit))]
    [DataRow(nameof(BackupTargetTestCall.Delete))]
    public async Task Call_ThatFailsBeforeItsEffect_HasTheKindOfItsFailure_AndHasChangedNothing(string callName)
    {
        await using var host = await CreateHostAsync();
        var call = Enum.Parse<BackupTargetTestCall>(callName);

        // The others have tests of their own.
        BackupTargetErrorKind[] kinds = [.. Enum.GetValues<BackupTargetErrorKind>().Where(k => k is not (BackupTargetErrorKind.NotFound or
            BackupTargetErrorKind.Conflict or BackupTargetErrorKind.LeaseHeld or BackupTargetErrorKind.LeaseLost) && host.CanFail(call, k)),];

        if (kinds.Length is 0)
            SkipUnless(host, BackupTargetTestAbility.Fail);

        kinds.ShouldNotBeEmpty();

        foreach (var kind in kinds)
        {
            var chain = NewChain();
            string group = BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid);
            string key = group + "/a.jpg";
            string newKey = group + "/b.jpg";
            string planKey = BackupChainLayout.GetPlanKey(1);
            string newPlanKey = BackupChainLayout.GetPlanKey(2);

            await using var writer = await CreateChainAsync(host.GetTarget(), chain);
            await writer.PutAsync(key, Content([1]), Token);
            string tag = await writer.CommitAsync(planKey, Content([1]), BackupCondition.MustNotExist, Token);

            if (call is BackupTargetTestCall.Flush)
                await writer.PutAsync(newKey, Content([2, 2]), Token);

            // An error of the target that leaves the outcome open says nothing here of what is there.
            bool isKnown = kind is not BackupTargetErrorKind.Unreachable;

            switch (call)
            {
                case BackupTargetTestCall.Read:
                    await FailAsync(key, async () => await writer.OpenReadAsync(key, 0, Token));
                    break;

                case BackupTargetTestCall.Put:
                    await FailAsync(newKey, async () => await writer.PutAsync(newKey, Content([2, 2]), Token));
                    await FailAsync(key, async () => await writer.PutAsync(key, Content([2, 2]), Token));

                    // A put that was not made leaves nothing to be flushed.
                    if (isKnown)
                        await writer.DeleteAsync([], Token);

                    break;

                case BackupTargetTestCall.Flush:
                    await FailAsync(newKey, async () => await writer.FlushAsync(Token));
                    break;

                case BackupTargetTestCall.Commit:
                    await FailAsync(newPlanKey, async () => await writer.CommitAsync(newPlanKey, Content([2, 2]), BackupCondition.MustNotExist, Token));
                    await FailAsync(planKey, async () => await writer.CommitAsync(planKey, Content([2, 2]), BackupCondition.MustMatch(tag), Token));
                    break;

                case BackupTargetTestCall.Delete:
                    await FailAsync(key, async () => await writer.DeleteAsync([key], Token));
                    break;
            }

            // The same writer goes on, or the next one if a flush has ended it.
            bool hasEnded = !await TryFlushAsync(host, writer);

            if (hasEnded)
                await writer.DisposeAsync();

            await using var next = hasEnded ? await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token) : null;
            var current = next ?? writer;

            if (hasEnded)
            {
                await current.PutAsync(newKey, Content([2, 2]), Token);
                await current.FlushAsync(Token);
            }

            if (isKnown)
            {
                (await ReadAsync(current, key)).ShouldBe([1], $"{kind}");
                (await ReadAsync(current, planKey)).ShouldBe([1], $"{kind}");
                (await current.TryGetInfoAsync(newPlanKey, Token)).ShouldBeNull($"{kind}");
                (await current.TryGetInfoAsync(newKey, Token) is not null).ShouldBe(call is BackupTargetTestCall.Flush, $"{kind}");

                // Made again, it is made.
                await current.PutAsync(key, Content([3]), Token);
                await current.CommitAsync(newPlanKey, Content([3]), BackupCondition.MustNotExist, Token);
                (await current.DeleteAsync([newKey], Token)).ShouldBeEmpty();
                await current.FlushAsync(Token);
                (await ListAsync(current, string.Empty)).ShouldBe(Sorted(key, planKey, newPlanKey, BackupChainLayout.ChainInfoFileKey));
            }

            async Task FailAsync(string failingKey, Func<Task> action)
            {
                using (host.Fail(chain, call, failingKey, kind))
                    await ShouldFailAsync(kind, action);
            }
        }
    }

    [TestMethod]
    public async Task Delete_OneKeyAmongManyThatFails_IsReturnedAlone_AndTheOthersAreGone()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host, BackupTargetTestAbility.FailDeletionOfKey);

        var chain = NewChain();
        string[] keys = [.. NewVariantKeys(25)];
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PutAllAsync(writer, keys, [1]);
        await writer.FlushAsync(Token);

        using (host.FailDeletionOfKey(chain, keys[7]))
        {
            // Missing ones among them, which are no failures.
            (await writer.DeleteAsync([.. keys, .. NewVariantKeys(3)], Token)).ShouldHaveSingleItem().Key.ShouldBe(keys[7]);
            await writer.FlushAsync(Token);
        }

        (await ListAsync(writer, "files/")).ShouldBe([keys[7]]);
        (await writer.DeleteAsync(keys, Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);
        (await ListAsync(writer, "files/")).ShouldBeEmpty();
    }

    // --- Calls whose outcome is not known ---

    [TestMethod]
    [DynamicData(nameof(LostAnswers))]
    public async Task Call_WhoseAnswerIsLost_IsSettledByItsCaller(string callName, string outcomeName)
    {
        await using var host = await CreateHostAsync();
        var call = Enum.Parse<BackupTargetTestCall>(callName);
        SkipUnless(host, BackupTargetTestAbility.LoseAnswer);
        SkipUnless(call is not BackupTargetTestCall.Flush || host.CanFail(call, BackupTargetErrorKind.Unreachable), "lose the answer of a flush");

        var chain = NewChain();
        string key = GetKeyOf(call);
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PrepareAsync(writer, call, key);

        using (host.LoseAnswer(chain, call, key, Enum.Parse<BackupTargetTestOutcome>(outcomeName)))
        {
            // A target can also find out by itself what became of the call.
            try
            {
                await MakeAsync(writer, call, key, Token);
            }
            catch (BackupTargetException ex)
            {
                ex.Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
            }
        }

        await ShouldBeSettledAsync(host, writer, call, key);
    }

    // By then the target has carried the call out, and nobody hears of it.
    [TestMethod]
    [DataRow(nameof(BackupTargetTestCall.Put))]
    [DataRow(nameof(BackupTargetTestCall.Commit))]
    [DataRow(nameof(BackupTargetTestCall.Delete))]
    public async Task Call_ThatIsCancelledAfterItsEffect_IsSettledByItsCaller(string callName)
    {
        await using var host = await CreateHostAsync();
        var call = Enum.Parse<BackupTargetTestCall>(callName);
        SkipUnless(host, BackupTargetTestAbility.HoldAnswer);

        var chain = NewChain();
        string key = GetKeyOf(call);
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PrepareAsync(writer, call, key);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var carriedOut = host.HoldAnswer(chain, call, key);
        var made = MakeAsync(writer, call, key, cancellation.Token);
        await carriedOut.WaitAsync(TimeSpan.FromMinutes(1), Token);
        made.IsCompleted.ShouldBeFalse();
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => made);

        await ShouldBeSettledAsync(host, writer, call, key);
    }

    // What an apply rests on when it ends a stage with a flush: what it sends after that is not undone by anything that it has sent before.
    [TestMethod]
    [DataRow(nameof(BackupTargetTestCall.Put))]
    [DataRow(nameof(BackupTargetTestCall.Commit))]
    [DataRow(nameof(BackupTargetTestCall.Delete))]
    public async Task Flush_LeavesNothingOnItsWay_ThatWasSentBeforeIt(string callName)
    {
        await using var host = await CreateHostAsync();
        var call = Enum.Parse<BackupTargetTestCall>(callName);
        SkipUnless(host, BackupTargetTestAbility.LoseAnswer);

        for (int i = 0; i < 5; i++)
        {
            var chain = NewChain();
            string key = GetKeyOf(call);
            await using var writer = await CreateChainAsync(host.GetTarget(), chain);
            await PrepareAsync(writer, call, key);

            using (host.LoseAnswer(chain, call, key, BackupTargetTestOutcome.Late))
            {
                try
                {
                    await MakeAsync(writer, call, key, Token);
                }
                catch (BackupTargetException ex)
                {
                    ex.Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
                }
            }

            await host.WaitAsync(writer, writer.FlushAsync(Token).AsTask());

            // Whatever became of it is so for good.
            byte[]? before = await TryReadAsync(writer, key);
            host.DeliverLateRequests();
            byte[]? after = await TryReadAsync(writer, key);
            (after is null).ShouldBe(before is null);
            after?.ShouldBe(before!);

            // And this comes after it.
            if (call is BackupTargetTestCall.Commit)
                await writer.CommitAsync(key, Content([9]), BackupCondition.None, Token);
            else
                await writer.PutAsync(key, Content([9]), Token);

            await writer.FlushAsync(Token);
            host.DeliverLateRequests();
            await writer.FlushAsync(Token);
            (await ReadAsync(writer, key)).ShouldBe([9]);
        }
    }

    // --- Content that ends early ---

    [TestMethod]
    public async Task Content_ThatBreaksOff_IsAFailureOfTheTarget_AndIsGoneOnWithAtItsOffset()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host, BackupTargetTestAbility.OpenBreaking);

        var chain = NewChain();
        string key = BackupChainLayout.GetPlanKey(1);
        byte[] content = RandomContent(host.PartLength);
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.CommitAsync(key, Content(content), BackupCondition.MustNotExist, Token);
        await using var reader = await host.GetTarget().OpenReaderAsync(chain, Token);

        var read = new MemoryStream();
        BackupObjectInfo info;

        // It does not look like the end of the content.
        await using (var stream = await host.OpenBreakingAsync(chain, reader, key, Token))
        {
            info = stream.Info;
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => stream.Content.CopyToAsync(read, Token));
        }

        info.Length.ShouldBe(content.Length);
        read.Length.ShouldBeLessThan(content.Length);

        await using (var stream = await reader.OpenReadAsync(key, read.Length, Token))
        {
            (stream.Info.Length, stream.Info.Tag).ShouldBe((info.Length, info.Tag));
            await stream.Content.CopyToAsync(read, Token);
        }

        read.ToArray().AsSpan().SequenceEqual(content).ShouldBeTrue();
    }

    // --- The order of a removal ---

    [TestMethod]
    public async Task DeleteChain_ThatIsInterruptedAfterAnyOfItsSteps_LeavesChainInfoOrNothing()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host, BackupTargetTestAbility.InterruptRemoval);

        var target = host.GetTarget();
        bool isInterrupted = true;
        int steps = 0;

        for (; isInterrupted; steps++)
        {
            var chain = NewChain();
            await using var writer = await CreateFullChainAsync(target, chain, host.RemovedFileCount);
            await MarkAsBeingDeletedAsync(writer, chain);
            isInterrupted = await host.InterruptRemovalAsync(chain, writer, steps, Token);
            await writer.DisposeAsync();
            await host.WaitForAbandonedLeaseAsync(Token);

            await using (var reader = await target.OpenReaderAsync(chain, Token))
            {
                string[] keys = await ListAsync(reader, string.Empty);
                (keys.Length is 0 || keys.Contains(BackupChainLayout.ChainInfoFileKey)).ShouldBeTrue($"after {steps} steps: {string.Join(' ', keys)}");

                if (!isInterrupted)
                    keys.ShouldBeEmpty();
            }

            if ((await ListChainsAsync(target, chain.RepositoryId)).Length is 0)
                continue;

            await using (var next = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
                await next.DeleteChainAsync(Token);

            (await ListChainsAsync(target, chain.RepositoryId)).ShouldBeEmpty();
        }

        // Otherwise the host does not see the steps.
        steps.ShouldBeGreaterThan(3);
    }

    // The same for whoever looks while it runs, with every kind of target.
    [TestMethod]
    public async Task DeleteChain_WhileItRuns_ShowsChainInfoForAsLongAsAnythingElse()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.RemovesChains, "remove a chain");

        var target = host.GetTarget();

        for (int i = 0; i < 3; i++)
        {
            var chain = NewChain();
            await using var writer = await CreateFullChainAsync(target, chain);
            await MarkAsBeingDeletedAsync(writer, chain);
            await using var reader = await target.OpenReaderAsync(chain, Token);
            var removal = Task.Run(async () => await writer.DeleteChainAsync(Token), Token);
            bool isLast;

            do
            {
                isLast = removal.IsCompleted;

                // One listing alone would not say in which order it has looked. This one opens no file, which would stand in the way of the removal.
                try
                {
                    if ((await ListAsync(reader, BackupChainLayout.ChainInfoFileKey)).Length is 0)
                        (await ListAsync(reader, string.Empty)).ShouldBeEmpty();
                }
                catch (BackupTargetException) when (!isLast)
                {
                    // A look that fails says nothing that is wrong. The file-system target has it fail on Windows if it comes upon a file that is just being
                    // deleted, to which the system denies the access.
                }
            }
            while (!isLast);

            await removal;
            (await ListAsync(reader, string.Empty)).ShouldBeEmpty();
        }
    }

    // --- A target that is not there, and one that cannot keep a key ---

    [TestMethod]
    public async Task Target_ThatIsMissing_IsUnreachable_AndNeverLooksLikeOneThatHoldsNothing()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host, BackupTargetTestAbility.RemoveTarget);

        var chain = NewChain();
        string key = NewVariantKey();

        await using (var writer = await CreateChainAsync(host.GetTarget(), chain))
        {
            await writer.PutAsync(key, Content([1]), Token);
            await writer.FlushAsync(Token);
        }

        host.RemoveTarget();

        await RunWithKnownGapAsync(host, async () =>
        {
            var target = host.GetTarget();
            var wrong = new List<string>();

            await LookAsync("the listing of all chains", () => ListChainsAsync(target, null));
            await LookAsync("the listing of the chains of a repository", () => ListChainsAsync(target, chain.RepositoryId));

            foreach (var mode in Enum.GetValues<BackupChainOpenMode>())
            {
                await LookAsync($"opening the writer ({mode})", async () =>
                {
                    // One that is had by mistake is given up, so that the cleanup of the host hides nothing.
                    await using var writer = await target.OpenWriterAsync(chain, mode, Token);
                });
            }

            await LookAsync("looking for chain.info", () => ReadWithAsync(async r => await r.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)));
            await LookAsync("looking for a file", () => ReadWithAsync(async r => await r.TryGetInfoAsync(key, Token)));
            await LookAsync("reading", () => ReadWithAsync(r => ReadAsync(r, key)));
            await LookAsync("listing", () => ReadWithAsync(r => ListAsync(r, string.Empty)));
            wrong.ToArray().ShouldBeEmpty();

            async Task LookAsync(string what, Func<Task> look)
            {
                try
                {
                    await look();
                    wrong.Add($"{what}: nothing");
                }
                catch (BackupTargetException ex)
                {
                    if (ex.Kind is not BackupTargetErrorKind.Unreachable)
                        wrong.Add($"{what}: {ex.Kind}");
                }
            }

            // It may fail with the opening already.
            async Task ReadWithAsync(Func<BackupChainReader, Task> read)
            {
                await using var reader = await target.OpenReaderAsync(chain, Token);
                await read(reader);
            }
        });
    }

    [TestMethod]
    [DataRow(200)]
    [DataRow(300)]
    [DataRow(2000)]
    public async Task Key_WhoseNameIsLong_IsKept_OrIsUnsupportedAtTheFlushAtTheLatest(int length)
    {
        await using var host = await CreateHostAsync();
        var chain = NewChain();
        string other = NewVariantKey();
        string key = $"{BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid)}/v.{new string('x', length)}";
        bool isKept = true;

        await using (var writer = await CreateChainAsync(host.GetTarget(), chain))
        {
            await writer.PutAsync(other, Content([1]), Token);
            await writer.FlushAsync(Token);

            try
            {
                await writer.PutAsync(key, Content([2]), Token);
                await writer.FlushAsync(Token);
            }
            catch (BackupTargetException ex)
            {
                await RunWithKnownGapAsync(host, () =>
                {
                    ex.Kind.ShouldBe(BackupTargetErrorKind.Unsupported);
                    return Task.CompletedTask;
                });

                isKept = false;
            }
            catch (ArgumentException)
            {
                // It is no key for the target, which is as good.
                isKept = false;
            }
        }

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        (await ListAsync(next, "files/")).ShouldBe(Sorted(isKept ? [other, key] : [other]));

        if (isKept)
            (await ReadAsync(next, key)).ShouldBe([2]);
    }

    // --- What was let through until the second review ---

    [TestMethod]
    public async Task Look_ThatFails_IsNoAnswer_AndAListingThatFailsDoesNotJustEnd()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host, BackupTargetTestAbility.FailLooks);

        var chain = NewChain();
        string[] keys = Sorted([.. NewVariantKeys((2 * host.PageLength) + 5)]);
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await PutAllAsync(writer, keys, [1]);
        await writer.FlushAsync(Token);
        await using var reader = await host.GetTarget().OpenReaderAsync(chain, Token);

        foreach (var user in (BackupChainReader[])[writer, reader])
        {
            var listed = new List<string>();

            // An apply goes by what a listing does not have, and takes a key that is missing for one that it has to put.
            using (host.FailLooks(chain, keys[^2]))
            {
                await Should.ThrowAsync<BackupTargetException>(async () => await user.TryGetInfoAsync(keys[^2], Token));

                await Should.ThrowAsync<BackupTargetException>(async () =>
                {
                    await foreach (var info in user.ListAsync("files/", Token))
                        listed.Add(info.Key);
                });
            }

            listed.ShouldBe(keys[..listed.Count]);
            (await ListAsync(user, "files/")).ShouldBe(keys);
        }
    }

    // The number of a new chain is above the highest run that any chain of the repository has, so one that is missing in the listing is one too few.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ListChains_ThatFailsAfterSomeOfThem_DoesNotJustEnd(bool ofOneRepository)
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host, BackupTargetTestAbility.FailListingOfChains);

        var target = host.GetTarget();
        var first = NewChain();
        BackupChainAddress[] chains = [first, .. Enumerable.Range(0, 3).Select(_ => first with { ChainId = Guid.NewGuid() })];
        Guid? repositoryId = ofOneRepository ? first.RepositoryId : null;

        foreach (var chain in chains)
            await (await CreateChainAsync(target, chain)).DisposeAsync();

        foreach (var failing in chains)
        {
            var listed = new List<BackupChainAddress>();
            bool failed = false;

            using (host.FailListingOfChains(failing))
            {
                try
                {
                    await foreach (var chain in target.ListChainsAsync(repositoryId, Token))
                        listed.Add(chain);
                }
                catch (BackupTargetException)
                {
                    failed = true;
                }
            }

            listed.ShouldBeUnique();
            listed.ShouldBeSubsetOf(chains);

            // A target may list a chain that it could not look at and leave the failure to whoever reads it. What it may not do is leave one out.
            if (!failed)
                listed.ShouldBe(chains, ignoreOrder: true);
        }

        (await ListChainsAsync(target, repositoryId)).ShouldBe(chains, ignoreOrder: true);
    }

    // The chain is another's by then, who may not have it deleted under them.
    [TestMethod]
    public async Task DeleteChain_WhoseLeaseIsLostAfterAnyOfItsSteps_DeletesNothingMore()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host, BackupTargetTestAbility.RemoveAndLoseLease);

        var target = host.GetTarget();

        for (int steps = 0; ; steps++)
        {
            var chain = NewChain();
            await using var writer = await CreateFullChainAsync(target, chain, host.RemovedFileCount);
            await MarkAsBeingDeletedAsync(writer, chain);
            await using var reader = await target.OpenReaderAsync(chain, Token);

            var exception = await host.RemoveAndLoseLeaseAsync(chain, writer, steps, Token).WaitAsync(TimeSpan.FromMinutes(1), Token);

            if (exception is null)
            {
                // Otherwise the host does not see the steps.
                steps.ShouldBeGreaterThan(3);
                break;
            }

            exception.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.LeaseLost, $"after {steps} steps");
            string[] left = await ListAsync(reader, string.Empty);

            // Nothing of it goes on, and a chain that is still one can be had.
            await writer.DisposeAsync();

            if (left.Length > 0)
            {
                await using var next = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
                (await ListAsync(next, string.Empty)).ShouldBe(left, $"after {steps} steps");
            }
        }
    }

    // A failed commit of this kind leaves nothing to be flushed, so its caller may delete at once, and goes by what it has put.
    [TestMethod]
    public async Task Commit_ThatIsAConflict_HasMadeItsFlush()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt, "interrupt a writer");

        var chain = NewChain();
        string[] keys = Sorted([.. NewVariantKeys(20)]);
        string planKey = BackupChainLayout.GetPlanKey(1);

        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.CommitAsync(planKey, Content([1]), BackupCondition.MustNotExist, Token);
        await PutAllAsync(writer, keys, [1]);
        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(planKey, Content([2]), BackupCondition.MustNotExist, Token));
        (await writer.DeleteAsync([], Token)).ShouldBeEmpty();
        await EndAsync(host, chain, writer, interrupt: true);

        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        (await ListAsync(next, "files/")).ShouldBe(keys);
    }

    // Either it covers what the first one was to cover, or the writer has ended and says so each time.
    [TestMethod]
    public async Task Flush_MadeAgainAfterOneThatFailed_IsDurable_OrFailsInTheSameWay()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt, "interrupt a writer");

        BackupTargetErrorKind[] kinds = [.. Enum.GetValues<BackupTargetErrorKind>().Where(k => k is not (BackupTargetErrorKind.NotFound or
            BackupTargetErrorKind.Conflict or BackupTargetErrorKind.LeaseHeld or BackupTargetErrorKind.LeaseLost) &&
            host.CanFail(BackupTargetTestCall.Flush, k)),];

        SkipUnless(kinds.Length > 0, "have a flush fail");

        foreach (var kind in kinds)
        {
            var chain = NewChain();
            string key = NewVariantKey();
            await using var writer = await CreateChainAsync(host.GetTarget(), chain);
            await writer.PutAsync(key, Content([1]), Token);
            await writer.FlushAsync(Token);
            await writer.PutAsync(key, Content([2, 2]), Token);

            using (host.Fail(chain, BackupTargetTestCall.Flush, key, kind))
                await ShouldFailAsync(kind, async () => await writer.FlushAsync(Token));

            bool isFlushed = await TryFlushAsync(host, writer);

            if (!isFlushed)
            {
                await ShouldFailAsync(kind, async () => await writer.FlushAsync(Token));
                await ShouldFailAsync(kind, async () => await writer.PutAsync(key, Content([3]), Token));
                await ShouldFailAsync(kind, async () => await writer.TryGetInfoAsync(key, Token));
            }

            await EndAsync(host, chain, writer, interrupt: true);

            await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
            (await ReadAsync(next, key)).ShouldBeOneOf(isFlushed ? [[2, 2]] : [[1], [2, 2]], ByteArrayComparer.Instance);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_ThatRunsWhenItsWriterEnds_ChangesNothingUnderTheNextWriter(bool isLeaseLost)
    {
        await using var host = await CreateHostAsync();
        SkipUnless(!isLeaseLost || host.CanTakeLeaseAway, "take a lease away");

        var chain = NewChain();
        string key = BackupChainLayout.GetPlanKey(1);
        await using var writer = await CreateChainAsync(host.GetTarget(), chain);
        await writer.CommitAsync(key, Content([1]), BackupCondition.MustNotExist, Token);

        byte[] content = RandomContent((2 * host.PartLength) + 1);
        var isWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = writer.CommitAsync(
            key,
            new BackupContent(content.Length, null, _ => new(new PausingStream(content, host.PartLength + 1, isWaiting, goOn.Task))),
            BackupCondition.None,
            Token).AsTask();
        await isWaiting.Task.WaitAsync(TimeSpan.FromMinutes(1), Token);

        // A target may wait for the end of the commit before the lease is another's. So its content goes on in any case, but not before the end has begun.
        var end = isLeaseLost ? host.TakeLeaseAwayAsync(chain, writer).AsTask() : writer.DisposeAsync().AsTask();
        await Task.WhenAny(end, Task.Delay(500, Token));
        goOn.SetResult();
        await end;

        try
        {
            await commit;
        }
        catch (Exception ex) when (ex is ObjectDisposedException || (ex as BackupTargetException)?.Kind is BackupTargetErrorKind.LeaseLost)
        {
        }

        await host.WaitForAbandonedLeaseAsync(Token);
        await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        (await ReadAsync(next, key)).ShouldBe(commit.IsCompletedSuccessfully ? content : [1]);
    }

    // --- What a derived class gives ---

    private protected abstract ValueTask<BackupTargetTestHost> CreateHostAsync();

    // --- Helpers ---

    private static BackupChainAddress NewChain() => new(Guid.NewGuid(), Guid.NewGuid());

    private static string NewVariantKey() => $"{BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid)}/thumb.jpg";

    private static string NewMainKey() => $"{BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid)}/$main.jpg";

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

    private static void SkipUnless(BackupTargetTestHost host, BackupTargetTestAbility ability)
    {
        if (host.GetObstacle(ability) is { } reason)
            throw new AssertInconclusiveException($"The tests cannot do this with this kind of target ({ability}): {reason}.");
    }

    private static async Task ShouldFailAsync(BackupTargetErrorKind kind, Func<Task> action)
    {
        (await Should.ThrowAsync<BackupTargetException>(action)).Kind.ShouldBe(kind);
    }

    // Runs what a kind of target may not keep yet (see BackupTargetTestHost.GetKnownGap).
    private static Task RunWithKnownGapAsync(BackupTargetTestHost host, Func<Task> test, [CallerMemberName] string testName = "")
    {
        return BackupTargetTestGap.RunAsync(host.GetKnownGap(testName), test);
    }

    // --- A call whose outcome is not known, and how its caller settles it ---

    private static IEnumerable<object[]> LostAnswers =>
        from call in (BackupTargetTestCall[])[BackupTargetTestCall.Put, BackupTargetTestCall.Flush, BackupTargetTestCall.Commit, BackupTargetTestCall.Delete]
        from outcome in Enum.GetValues<BackupTargetTestOutcome>()
        where call is not BackupTargetTestCall.Flush || outcome is not BackupTargetTestOutcome.Late
        select (object[])[call.ToString(), outcome.ToString()];

    private static string GetKeyOf(BackupTargetTestCall call) => call is BackupTargetTestCall.Commit ? BackupChainLayout.GetPlanKey(1) : NewVariantKey();

    // What is there before the call: nothing under the key of a commit, and otherwise an object with the content 1. The put of a flush is made already.
    private async Task PrepareAsync(BackupChainWriter writer, BackupTargetTestCall call, string key)
    {
        if (call is BackupTargetTestCall.Commit)
            return;

        await writer.PutAsync(key, Content([1]), Token);
        await writer.FlushAsync(Token);

        if (call is BackupTargetTestCall.Flush)
            await writer.PutAsync(key, Content([2, 2]), Token);
    }

    // The call: it deletes the key, or puts the content 2, 2.
    private static async Task MakeAsync(BackupChainWriter writer, BackupTargetTestCall call, string key, CancellationToken cancellationToken)
    {
        switch (call)
        {
            case BackupTargetTestCall.Put:
                await writer.PutAsync(key, Content([2, 2]), cancellationToken);
                break;

            case BackupTargetTestCall.Flush:
                await writer.FlushAsync(cancellationToken);
                break;

            case BackupTargetTestCall.Commit:
                await writer.CommitAsync(key, Content([2, 2]), BackupCondition.MustNotExist, cancellationToken);
                break;

            default:
                (await writer.DeleteAsync([key], cancellationToken)).ShouldBeEmpty();
                break;
        }
    }

    // Does what the contract tells a caller to do that does not know what became of the call, and checks that everything is then as if it had been answered.
    private async Task ShouldBeSettledAsync(BackupTargetTestHost host, BackupChainWriter writer, BackupTargetTestCall call, string key)
    {
        // Until then what is seen is the old or the new, whole, and it can change at any moment.
        if (await TryReadAsync(writer, key) is { } seen)
            seen.ShouldBeOneOf([[1], [2, 2]], ByteArrayComparer.Instance);

        // One that may not be flushed is not flushed.
        if (call is BackupTargetTestCall.Put or BackupTargetTestCall.Flush)
            await ShouldNotBeFlushedAsync();

        try
        {
            await host.WaitAsync(writer, MakeAsync(writer, call, key, Token));
        }
        catch (BackupTargetException ex) when (call is BackupTargetTestCall.Commit && ex.Kind is BackupTargetErrorKind.Conflict)
        {
            // It is its own.
            (await ReadAsync(writer, key)).ShouldBe([2, 2]);
        }

        await host.WaitAsync(writer, writer.FlushAsync(Token).AsTask());
        await ShouldBeMadeAsync();

        // And nothing comes after that.
        host.DeliverLateRequests();
        await writer.FlushAsync(Token);
        await ShouldBeMadeAsync();

        async Task ShouldBeMadeAsync()
        {
            if (call is BackupTargetTestCall.Delete)
                (await writer.TryGetInfoAsync(key, Token)).ShouldBeNull();
            else
                (await ReadAsync(writer, key)).ShouldBe([2, 2]);
        }

        // A target that has settled the put by itself may know that it needs no flush, but it cannot say so to its caller, who has to flush in any case.
        async Task ShouldNotBeFlushedAsync()
        {
            await Should.ThrowAsync<InvalidOperationException>(async () => await writer.DeleteAsync([NewVariantKey()], Token));
        }
    }

    // Returns false if an earlier failure has ended the writer.
    private async Task<bool> TryFlushAsync(BackupTargetTestHost host, BackupChainWriter writer)
    {
        try
        {
            await host.WaitAsync(writer, writer.FlushAsync(Token).AsTask());
            return true;
        }
        catch (BackupTargetException)
        {
            return false;
        }
    }

    private async Task<BackupTargetException> GetLeaseHeldAsync(BackupTargetTestHost host, BackupChainAddress chain)
    {
        var exception = await Should.ThrowAsync<BackupTargetException>(
            async () => await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token));
        exception.Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);

        return exception;
    }

    private static void ShouldSayHowLong(BackupTargetTestHost host, BackupTargetException held)
    {
        if (host.LeasePeriod == TimeSpan.Zero)
            held.RetryAfter.ShouldBeNull();
        else
            held.RetryAfter.ShouldNotBeNull().ShouldBeInRange(TimeSpan.FromTicks(1), host.LeasePeriod);
    }

    // A chain with its first commit made.
    private async Task<BackupChainWriter> CreateChainAsync(BackupTarget target, BackupChainAddress chain)
    {
        var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);

        try
        {
            await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, ChainInfo(chain), BackupCondition.MustNotExist, Token);
            return writer;
        }
        catch
        {
            await writer.DisposeAsync();
            throw;
        }
    }

    // A chain with an object of each kind.
    private async Task<BackupChainWriter> CreateFullChainAsync(BackupTarget target, BackupChainAddress chain, int variantCount = 20)
    {
        var writer = await CreateChainAsync(target, chain);
        var file = FileId.CreateSecure().Guid;

        string[] keys = [$"{BackupChainLayout.GetGroupKey(file)}/$main.jpg", BackupChainLayout.GetIndeterminateKey(file), .. NewVariantKeys(variantCount)];

        try
        {
            await PutAllAsync(writer, keys, [1]);
            await writer.CommitAsync(BackupChainLayout.GetManifestKey(1), Content([1]), BackupCondition.MustNotExist, Token);
            await writer.CommitAsync(BackupChainLayout.GetPlanKey(2), Content([1]), BackupCondition.MustNotExist, Token);

            return writer;
        }
        catch
        {
            await writer.DisposeAsync();
            throw;
        }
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

    // Starts a put of each key, and returns once each has given more than one part of its content. They come to no end before RunningPuts.EndAsync.
    private async Task<RunningPuts> StartPutsAsync(BackupTargetTestHost host, BackupChainWriter writer, string[] keys)
    {
        byte[] content = RandomContent((2 * host.PartLength) + 1);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new List<Task>();

        foreach (string key in keys)
        {
            var isWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            tasks.Add(writer.PutAsync(
                key,
                new BackupContent(content.Length, null, _ => new(new PausingStream(content, host.PartLength + 1, isWaiting, goOn.Task))),
                Token).AsTask());

            await isWaiting.Task.WaitAsync(TimeSpan.FromMinutes(1), Token);
        }

        return new RunningPuts(content.Length, goOn, tasks);
    }

    // For the two keys of puts that run or have come to nothing: the first is not there, and the second is what was put before.
    private async Task ShouldBeAsBeforeAsync(BackupChainReader user, string[] keys)
    {
        (await user.TryGetInfoAsync(keys[0], Token)).ShouldBeNull();
        (await ListAsync(user, keys[0])).ShouldBeEmpty();
        (await user.TryGetInfoAsync(keys[1], Token)).ShouldNotBeNull().Length.ShouldBe(3);
        (await ReadAsync(user, keys[1])).ShouldBe([1, 2, 3]);
        (await ListAsync(user, keys[1])).ShouldBe([keys[1]]);

        await foreach (var info in user.ListAsync(keys[1], Token))
            info.Length.ShouldBe(3);
    }

    private async Task<byte[]> ReadAsync(BackupChainReader reader, string key)
    {
        await using var stream = await reader.OpenReadAsync(key, 0, Token);
        return await ReadToEndAsync(stream);
    }

    // Null for an object that is not there.
    private async Task<byte[]?> TryReadAsync(BackupChainReader reader, string key)
    {
        try
        {
            return await ReadAsync(reader, key);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
            return null;
        }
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

    private sealed record RunningPuts(long Length, TaskCompletionSource GoOn, IReadOnlyList<Task> Tasks)
    {
        // Lets the puts come to their end, and returns what each threw, or null.
        public async Task<Exception?[]> EndAsync()
        {
            GoOn.TrySetResult();

            return await Task.WhenAll(Tasks.Select(async t =>
            {
                try
                {
                    await t;
                    return null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            }));
        }
    }

    // Gives a number of bytes, and the rest only once it may.
    private sealed class PausingStream(byte[] content, int length, TaskCompletionSource isWaiting, Task goOn) : MemoryStream(content, writable: false)
    {
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < length)
                return await base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, length - Position)], cancellationToken);

            isWaiting.TrySetResult();
            await goOn.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }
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

    // --- Interruptions at each step, and a power loss after them ---

    // The puts of before go with the commit, and what the next writer has seen is there to stay: whoever goes by it writes that down elsewhere.
    [TestMethod]
    public async Task Commit_ThatIsInterruptedAtAnyStep_LeavesTheOldObjectOrTheNew_AndTheNextWriterMakesItStay()
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        byte[][] contents = [[1], [2, 2]];
        bool isInterrupted = true;
        int step = 0;

        for (; isInterrupted; step++)
        {
            await using var host = await CreateHostAsync();
            SkipUnless(host, BackupTargetTestAbility.InterruptAtSteps);
            host.KeepWhatIsDurable();

            var chain = NewChain();
            string key = NewVariantKey();
            var writer = await CreateChainAsync(host.GetTarget(), chain);
            await writer.PutAsync(key, Content(contents[0]), Token);
            string tag = await writer.CommitAsync(planKey, Content(contents[0]), BackupCondition.MustNotExist, Token);
            await writer.PutAsync(key, Content(contents[1]), Token);

            isInterrupted = await host.InterruptAtStepAsync(
                chain, writer, step, async () => await writer.CommitAsync(planKey, Content(contents[1]), BackupCondition.MustMatch(tag), Token));

            await writer.DisposeAsync();
            await host.WaitForAbandonedLeaseAsync(Token);
            byte[] plan, content;

            await using (var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
            {
                plan = await ReadAsync(next, planKey);
                content = await ReadAsync(next, key);
                plan.ShouldBeOneOf(contents, ByteArrayComparer.Instance);
                content.ShouldBeOneOf(contents, ByteArrayComparer.Instance);

                if (plan.Length is 2)
                    content.ShouldBe(contents[1], $"step {step}");
            }

            await host.LosePowerAsync();

            await using var last = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
            (await ReadAsync(last, planKey)).ShouldBe(plan, $"step {step}");
            (await ReadAsync(last, key)).ShouldBe(content, $"step {step}");

            if (!isInterrupted)
                plan.ShouldBe(contents[1]);
        }

        step.ShouldBeGreaterThan(1);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Flush_KeepsTheOrderOfTwoStages_WhereverItIsInterrupted(bool deletes)
    {
        bool isInterrupted = true;
        int step = 0;

        for (; isInterrupted; step++)
        {
            await using var host = await CreateHostAsync();
            SkipUnless(host, BackupTargetTestAbility.InterruptAtSteps);
            host.KeepWhatIsDurable();

            var chain = NewChain();
            string key = NewVariantKey();
            string[] first = [key, key + "2"];
            key = NewVariantKey();
            string[] second = [key, key + "2"];
            var writer = await CreateChainAsync(host.GetTarget(), chain);

            if (deletes)
            {
                await PutAllAsync(writer, [.. first, .. second], [1]);
                await writer.FlushAsync(Token);
            }

            isInterrupted = await host.InterruptAtStepAsync(chain, writer, step, async () =>
            {
                foreach (string[] stage in (string[][])[first, second])
                {
                    if (deletes)
                        (await writer.DeleteAsync(stage, Token)).ShouldBeEmpty();
                    else
                        await PutAllAsync(writer, stage, [1]);

                    await writer.FlushAsync(Token);
                }
            });

            await writer.DisposeAsync();
            await host.WaitForAbandonedLeaseAsync(Token);

            // What is seen beside the writer before its flush has ended, what a power loss leaves of that, and what the next writer sees.
            await using (var reader = await host.GetTarget().OpenReaderAsync(chain, Token))
                await ShouldBeInOrderAsync(reader);

            await host.LosePowerAsync();

            await using var next = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
            await ShouldBeInOrderAsync(next);

            async Task ShouldBeInOrderAsync(BackupChainReader user)
            {
                string[] keys = await ListAsync(user, "files/");
                bool HasChanged(string key) => keys.Contains(key) != deletes;

                if (second.Any(HasChanged) || !isInterrupted)
                    first.All(HasChanged).ShouldBeTrue($"step {step}");

                if (!isInterrupted)
                    second.All(HasChanged).ShouldBeTrue();
            }
        }

        step.ShouldBeGreaterThan(1);
    }

    // As DeleteChain_ThatIsInterruptedAfterAnyOfItsSteps_LeavesChainInfoOrNothing, with a power loss after the interruption.
    [TestMethod]
    public async Task DeleteChain_ThatEndsWithAPowerLossAtAnyStep_LeavesChainInfoOrNothing_AndGoesOn()
    {
        bool isInterrupted = true;
        int step = 0;

        for (; isInterrupted; step++)
        {
            await using var host = await CreateHostAsync();
            SkipUnless(host, BackupTargetTestAbility.InterruptRemoval);
            SkipUnless(host.CanLosePower, "take anything by a power loss");
            host.KeepWhatIsDurable();

            var target = host.GetTarget();
            var chain = NewChain();
            var writer = await CreateFullChainAsync(target, chain, host.RemovedFileCount);
            await MarkAsBeingDeletedAsync(writer, chain);
            isInterrupted = await host.InterruptRemovalAsync(chain, writer, step, Token);
            await writer.DisposeAsync();
            await host.WaitForAbandonedLeaseAsync(Token);
            await host.LosePowerAsync();

            string[] keys;

            await using (var reader = await target.OpenReaderAsync(chain, Token))
                keys = await ListAsync(reader, string.Empty);

            bool isListed = (await ListChainsAsync(target, chain.RepositoryId)).Length > 0;
            keys.Contains(BackupChainLayout.ChainInfoFileKey).ShouldBe(isListed, $"step {step}");

            if (!isListed)
            {
                keys.ShouldBeEmpty($"step {step}");
                continue;
            }

            isInterrupted.ShouldBeTrue();

            await using (var next = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
                await next.DeleteChainAsync(Token);

            (await ListChainsAsync(target, chain.RepositoryId)).ShouldBeEmpty();
        }

        step.ShouldBeGreaterThan(3);
    }

    [TestMethod]
    public async Task Flush_IsForTheChainOfItsWriterOnly()
    {
        await using var host = await CreateHostAsync();
        SkipUnless(host.CanInterrupt, "interrupt a writer");
        host.KeepWhatIsDurable();

        var target = host.GetTarget();
        var chain = NewChain();
        var otherChain = chain with { ChainId = Guid.NewGuid() };
        string key = NewVariantKey();
        var writer = await CreateChainAsync(target, chain);
        var otherWriter = await CreateChainAsync(target, otherChain);

        // The same key in both.
        await otherWriter.PutAsync(key, Content([2, 2]), Token);
        await writer.PutAsync(key, Content([1]), Token);
        await writer.FlushAsync(Token);

        // The put of the other writer is as it was: one that was not flushed.
        await Should.ThrowAsync<InvalidOperationException>(async () => await otherWriter.DeleteAsync([key], Token));
        (await writer.DeleteAsync([NewVariantKey()], Token)).ShouldBeEmpty();

        await host.InterruptAsync(chain, writer);
        await host.InterruptAsync(otherChain, otherWriter);
        await host.WaitForAbandonedLeaseAsync(Token);
        await writer.DisposeAsync();
        await otherWriter.DisposeAsync();
        await host.LosePowerAsync();

        await using var next = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        (await ReadAsync(next, key)).ShouldBe([1]);
        await using var otherNext = await target.OpenWriterAsync(otherChain, BackupChainOpenMode.Existing, Token);
        await ShouldBeWholeOrMissingAsync(otherNext, key, [2, 2]);
    }

    // --- Listings beside a writer ---

    [TestMethod]
    public async Task List_OfManyKeysThatAreBeingReplaced_HasEachOnce()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = NewChain();
        string[] keys = Sorted([.. Enumerable.Range(0, 500).Select(_ => BackupChainLayout.GetIndeterminateKey(FileId.CreateSecure().Guid))]);

        await using var writer = await CreateChainAsync(target, chain);
        await PutAllAsync(writer, keys, []);
        await writer.FlushAsync(Token);
        using var end = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var replacing = Task.Run(async () =>
        {
            for (int i = 0; !end.IsCancellationRequested; i++)
            {
                await PutAllAsync(writer, [.. Enumerable.Range(0, 20).Select(j => keys[((i * 20) + (j * 7)) % keys.Length])], []);
                await writer.FlushAsync(Token);
            }
        });

        try
        {
            await using var reader = await target.OpenReaderAsync(chain, Token);

            for (int i = 0; i < 10; i++)
                (await ListAsync(reader, "indeterminate/")).ShouldBe(keys);
        }
        finally
        {
            await end.CancelAsync();
            await replacing;
        }
    }
}
