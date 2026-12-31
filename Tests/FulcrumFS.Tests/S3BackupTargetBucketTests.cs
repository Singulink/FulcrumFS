using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// What the S3-style target says of a bucket that is not there, and of a chain that it cannot look at. Found by the reviews of the contract of a target and of the
// listing and closing of chains.
[PrefixTestClass]
public sealed class S3BackupTargetBucketTests : S3BackupTargetTestHarness
{
    private static readonly FakeS3Fault _missingBucket = FakeS3Fault.Answer(404, "NoSuchBucket");

    // A place that is not there is no chain that is not there: a target directory that is missing is Unreachable.
    [TestMethod]
    public async Task S3Bucket_ThatIsMissing_IsNoMissingChain()
    {
        Service.Fault = _ => _missingBucket;

        var exception = await Should.ThrowAsync<BackupTargetException>(async () => await OpenAsync());
        bool? isThere = null;

        try
        {
            isThere = await BackupChainClose.CloseAsync(Host.GetTarget(), Chain, TimeProvider.System, Token);
        }
        catch (BackupTargetException)
        {
        }

        (exception.Kind, isThere).ShouldBe((BackupTargetErrorKind.Unreachable, (bool?)null));
    }

    [TestMethod]
    public async Task Bucket_ThatIsMissing_IsUnreachable_WhateverIsAskedFor()
    {
        await using var writer = await CreateChainAsync();
        await using var reader = await Host.GetTarget().OpenReaderAsync(Chain, Token);
        Service.Fault = _ => _missingBucket;

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await OpenAsync(BackupChainOpenMode.CreateIfMissing));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await reader.TryGetInfoAsync(NewKey(), Token));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await reader.OpenReadAsync(NewKey(), 0, Token));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await ListAsync(reader, string.Empty));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(NewKey(), Content(1), Token));
        await ShouldFailAsync(
            BackupTargetErrorKind.Unreachable,
            async () => await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(1), BackupCondition.MustMatch("\"1\""), Token));
    }

    // One request more, and only where an object is missing.
    [TestMethod]
    public async Task LookUp_AsksForTheBucketOnlyIfTheObjectIsMissing()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        await writer.PutAsync(key, Content(1), Token);
        int before = Service.Requests.Length;

        (await writer.TryGetInfoAsync(key, Token)).ShouldNotBeNull();
        Service.Requests.Length.ShouldBe(before + 1);
        (await writer.TryGetInfoAsync(NewKey(), Token)).ShouldBeNull();
        Service.Requests.Length.ShouldBe(before + 3);
    }

    // What answers the look-up may not be the service, whose listing shows the object. It is looked up again, and is not missing as long as the listing shows it.
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task LookUp_OfAnObjectThatAListingShows_IsMadeAgain(int failures)
    {
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.Head, FakeS3Fault.Answer(404, string.Empty), failures);
        int before = Service.Requests.Length;
        var lookUp = async () => await writer.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token);

        if (failures < 4)
            (await lookUp()).ShouldNotBeNull();
        else
            (await ShouldFailAsync(BackupTargetErrorKind.Unreachable, lookUp)).Message.ShouldContain("a listing shows it");

        Service.Requests[before..].Count(r => r.Operation is FakeS3Operation.Head).ShouldBe(Math.Min(failures + 1, 4));
    }

    // One whose key only begins with that of the missing one says nothing.
    [TestMethod]
    public async Task LookUp_OfAnObjectThatIsMissing_IsNotMisledByAnotherKey()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        Service.SetObject(Host.GetObjectKey(Chain, key) + "2", [1]);
        (await writer.TryGetInfoAsync(key, Token)).ShouldBeNull();
    }

    // The worker of a repository's target takes "no such chain" for closed, and the chain is not reported as left open. A bucket that is not there, as after a
    // mistake in the configuration, must not say the same.
    [TestMethod]
    public async Task WorkerClose_OnABucketThatIsNotThere_IsNotDone()
    {
        await using var h = await CreateAsync();
        await h.OpenOwnerAsync();
        Service.Fault = _ => _missingBucket;

        var work = new BackupTargetWork(h.Owner, h.Repo.Time);
        var request = new BackupTargetRequest(TargetId, Guid.NewGuid());

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => work.CloseChainAsync(Host.GetTarget(), request, Guid.NewGuid(), Token));
        Service.Fault = null;
    }

    // The listing asks for each chain.info, and the key has no right to that of one chain.
    [TestMethod]
    public async Task List_ChainThatAServiceDeniesTheLookAt_IsGivenWithTheFailure_AndTheOthersAreRead()
    {
        var target = Host.GetTarget();
        BackupChainAddress[] chains = [new(Guid.NewGuid(), Guid.NewGuid()), new(Guid.NewGuid(), Guid.NewGuid())];

        foreach (var chain in chains)
        {
            var info = new BackupChainInfoFile(chain.ChainId, chain.RepositoryId, BackupTargetContent.AllFiles, new BackupPolicy(TimeSpan.FromDays(90), "target"));
            await using var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
            var content = BackupContent.FromBytes(info.GetContent(Guid.NewGuid()));
            await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, content, BackupCondition.MustNotExist, Token);
        }

        Service.Fault = r => r.Key.EndsWith($"{chains[0]}/{BackupChainLayout.ChainInfoFileKey}", StringComparison.Ordinal) ? FakeS3Fault.Answer(403, "AccessDenied") : null;
        var listed = new List<BackupChainInfo>();

        await foreach (var chain in FileRepoBackup.ListChainsAsync(target, cancellationToken: Token))
            listed.Add(chain);

        listed.Select(c => c.Address).ShouldBe(chains, ignoreOrder: true);
        listed.Single(c => c.Address == chains[0]).Failure.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.AccessDenied);
        listed.Single(c => c.Address == chains[1]).Failure.ShouldBeNull();
    }
}
