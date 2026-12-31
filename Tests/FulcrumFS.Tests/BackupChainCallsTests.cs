using FulcrumFS.Backup;

namespace FulcrumFS;

// The listing and the closing of chains (the plan's 9.1, 10.1 and 10.9; see FileRepoBackup.ListChainsAsync and BackupChainClose), which are the same on every
// kind of target. The derived class gives the host. What needs a target that fails or changes in the middle of a call is in BackupChainCloseTests.
public abstract class BackupChainCallsTests
{
    private static readonly BackupPolicy _policy = new(TimeSpan.FromDays(90), "target");

    private static readonly DateTime _now = new(2026, 11, 13, 2, 0, 0, DateTimeKind.Utc);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- Listing ---

    [TestMethod]
    public async Task List_WithoutAChain_IsEmpty()
    {
        await using var host = await CreateHostAsync();

        (await ListAsync(host.GetTarget())).ShouldBeEmpty();
        (await ListAsync(host.GetTarget(), Guid.NewGuid())).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task List_GivesTheChainsOfEveryRepository_OrOfOne()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        BackupChainAddress[] chains = [new(first, Guid.NewGuid()), new(first, Guid.NewGuid()), new(second, Guid.NewGuid())];

        foreach (var chain in chains)
            await CreateChainAsync(target, NewInfo(chain));

        (await ListAsync(target)).Select(c => c.Address).ShouldBe(chains, ignoreOrder: true);
        (await ListAsync(target, first)).Select(c => c.Address).ShouldBe(chains[..2], ignoreOrder: true);
        (await ListAsync(target, second)).Select(c => c.Address).ShouldBe(chains[2..]);
        (await ListAsync(target, Guid.NewGuid())).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task List_DescribesAChain_WithWhatItsChainInfoSays()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();

        var policy = new BackupPolicy(TimeSpan.FromDays(35), "target") { TimeValidation = BackupTimeValidation.SystemClock, AllowedClockOffset = TimeSpan.FromMinutes(7) };

        var full = new BackupChainInfoFile(Guid.NewGuid(), Guid.NewGuid(), BackupTargetContent.DeletedFilesOnly, policy)
        {
            FirstRestorableRun = 12,
            AsOf = new ChangeSetReference(42, Guid.NewGuid()),
            TrimmedThrough = new BackupRunBound(20, _now),
            Bytes = 183_421_177,
        };

        await CreateChainAsync(target, full);
        var chain = (await ListAsync(target, full.RepositoryId)).ShouldHaveSingleItem();

        chain.Failure.ShouldBeNull();
        (chain.RepositoryId, chain.ChainId, chain.Content).ShouldBe((full.RepositoryId, full.ChainId, BackupTargetContent.DeletedFilesOnly));
        (chain.IsClosed, chain.ClosedAt, chain.IsBeingDeleted).ShouldBe((false, null, false));
        (chain.FirstRestorableRun, chain.AsOfRun, chain.TrimmedThroughRun).ShouldBe((12, 42, 20));
        (chain.Retention, chain.TimeValidation).ShouldBe((TimeSpan.FromDays(35), BackupTimeValidation.SystemClock));
        (chain.AllowedClockOffset, chain.Bytes).ShouldBe((TimeSpan.FromMinutes(7), 183_421_177));

        // One that nothing was applied to yet.
        var empty = NewInfo();
        await CreateChainAsync(target, empty);
        chain = (await ListAsync(target, empty.RepositoryId)).ShouldHaveSingleItem();

        (chain.Content, chain.IsClosed, chain.IsBeingDeleted).ShouldBe((BackupTargetContent.AllFiles, false, false));
        (chain.FirstRestorableRun, chain.AsOfRun, chain.TrimmedThroughRun, chain.Bytes).ShouldBe((null, null, null, 0));
        (chain.Retention, chain.TimeValidation).ShouldBe((_policy.Retention, BackupTimeValidation.ReferenceSource));
        chain.AllowedClockOffset.ShouldBe(_policy.AllowedClockOffset);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task List_GivesAChainThatIsClosed_WithItsTime_AndOneThatIsBeingDeleted(bool isBeingDeleted, bool hasTime)
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        await CreateChainAsync(target, NewInfo() with { Closing = new BackupChainClosing(null, hasTime ? _now : null), IsBeingDeleted = isBeingDeleted });

        var chain = (await ListAsync(target)).ShouldHaveSingleItem();
        (chain.IsClosed, chain.IsBeingDeleted).ShouldBe((true, isBeingDeleted));
        chain.ClosedAt.ShouldBe(hasTime ? new DateTimeOffset(_now, TimeSpan.Zero) : null);
    }

    [TestMethod]
    public async Task List_LeavesOutAChainThatWasOnlyHalfCreated()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var info = NewInfo();

        await CreateChainAsync(target, info);
        await (await target.OpenWriterAsync(new(info.RepositoryId, Guid.NewGuid()), BackupChainOpenMode.CreateIfMissing, Token)).DisposeAsync();

        (await ListAsync(target)).ShouldHaveSingleItem().ChainId.ShouldBe(info.ChainId);
    }

    [TestMethod]
    [DataRow(BadInfo.Damaged)]
    [DataRow(BadInfo.TooLong)]
    [DataRow(BadInfo.OfAnotherChain)]
    [DataRow(BadInfo.OfAnotherRepository)]
    [DataRow(BadInfo.Newer)]
    public async Task List_GivesAChainThatCannotBeRead_WithTheReason_AndTheOthers(BadInfo kind)
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var (bad, content, failure) = NewBadInfo(kind);
        var good = NewInfo();

        await CreateChainAsync(target, bad, content);
        await CreateChainAsync(target, good);

        var chains = (await ListAsync(target)).ToDictionary(c => c.Address);
        chains.Count.ShouldBe(2);
        chains[new(good.RepositoryId, good.ChainId)].Bytes.ShouldBe(0);

        var chain = chains[bad];
        chain.Failure.ShouldNotBeNull().ShouldBeOfType(failure);
        chain.Failure.Message.ShouldContain(bad.ToString());
        (chain.RepositoryId, chain.ChainId).ShouldBe((bad.RepositoryId, bad.ChainId));

        // Nothing else is known, and none of it is given as if it were.
        Func<object?>[] others =
        [
            () => chain.Content, () => chain.IsClosed, () => chain.IsBeingDeleted, () => chain.FirstRestorableRun, () => chain.AsOfRun,
            () => chain.TrimmedThroughRun, () => chain.Retention, () => chain.TimeValidation, () => chain.AllowedClockOffset, () => chain.Bytes,
            () => chain.ClosedAt,
        ];

        foreach (var other in others)
            Should.Throw<InvalidOperationException>(other).InnerException.ShouldBeSameAs(chain.Failure);

        chain.ToString().ShouldNotBeNullOrEmpty();
    }

    // --- Closing ---

    [TestMethod]
    [DataRow(BackupTimeValidation.SystemClock)]
    [DataRow(BackupTimeValidation.ReferenceSource)]
    public async Task Close_OpenChain_RecordsTheRunAndTheTime_AndChangesNothingElse(BackupTimeValidation validation)
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();

        var before = NewInfo(validation: validation) with
        {
            FirstRestorableRun = 3,
            AsOf = new ChangeSetReference(42, Guid.NewGuid()),
            TrimmedThrough = new BackupRunBound(2, _now.AddDays(-1)),
            SealedBefore = new BackupRunBound(41, _now.AddDays(-1)),
            Bytes = 5,
        };

        var chain = await CreateChainAsync(target, before);

        (await BackupChainClose.CloseAsync(target, chain, new ManualTimeProvider(_now), Token)).ShouldBeTrue();

        // The time counts only if the chain says that the system clock does. The write has an ID of its own.
        var after = await ReadInfoAsync(target, chain);
        after.Closing.ShouldBe(new BackupChainClosing(42, validation is BackupTimeValidation.SystemClock ? _now : null));
        after.WriteId.ShouldNotBe(Guid.Empty);
        (after with { Closing = null, WriteId = Guid.Empty }).ShouldBe(before);

        (await ListAsync(target)).ShouldHaveSingleItem().IsClosed.ShouldBeTrue();
    }

    // The newest manifest says when the clock was last seen, and is longer than what is read of it.
    [TestMethod]
    [DataRow(-1, false)]
    [DataRow(1, true)]
    public async Task Close_ChainWithManifests_RecordsTheTime_UnlessTheNewestIsLater(int hoursAfterTheSeal, bool isRecorded)
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var newest = new ChangeSetReference(12, Guid.NewGuid());
        var chain = await CreateChainAsync(target, NewInfo(validation: BackupTimeValidation.SystemClock) with { FirstRestorableRun = 3, AsOf = newest });

        await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
        {
            await PutManifestAsync(new(9, Guid.NewGuid()), _now.AddDays(-1));
            await PutManifestAsync(newest, _now.AddHours(-hoursAfterTheSeal));

            async Task PutManifestAsync(ChangeSetReference run, DateTime sealedAt)
            {
                var header = new ManifestHeader(chain.ChainId, run, run.Run, null, new(sealedAt, sealedAt, sealedAt, BackupTimeValidation.SystemClock));
                var lines = Enumerable.Range(0, 100).Select(_ => ManifestLine.Added(run.Run, FileId.CreateSecure().Guid, 5));
                var content = BackupContent.FromBytes(RestoreTestHarness.Write(header, lines));

                await writer.CommitAsync(BackupChainLayout.GetManifestKey(run.Run), content, BackupCondition.MustNotExist, Token);
            }
        }

        (await BackupChainClose.CloseAsync(target, chain, new ManualTimeProvider(_now), Token)).ShouldBeTrue();
        (await ReadInfoAsync(target, chain)).Closing.ShouldBe(new BackupChainClosing(12, isRecorded ? _now : null));
    }

    [TestMethod]
    public async Task Close_ChainWhoseFirstFullBackupHasNotCompleted_RecordsNoRun()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = await CreateChainAsync(target, NewInfo());

        await FileRepoBackup.CloseChainAsync(target, (await ListAsync(target)).ShouldHaveSingleItem(), Token);
        (await ReadInfoAsync(target, chain)).Closing.ShouldBe(new BackupChainClosing(null, null));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Close_ChainThatIsClosed_OrIsBeingDeleted_ChangesNothing_AndIsSaidUnderTheLeaseOnly(bool isBeingDeleted)
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = await CreateChainAsync(target, NewInfo(validation: BackupTimeValidation.SystemClock));

        (await BackupChainClose.CloseAsync(target, chain, new ManualTimeProvider(_now), Token)).ShouldBeTrue();

        BackupChainInfoFile before;

        await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
        {
            if (isBeingDeleted)
                await ReplaceInfoAsync(writer, chain, info => info with { IsBeingDeleted = true });

            before = await ReadInfoAsync(target, chain);

            // What can be seen beside a writer need not be durable yet.
            (await Should.ThrowAsync<BackupTargetException>(() => BackupChainClose.CloseAsync(target, chain, TimeProvider.System, Token)))
                .Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);
        }

        // A later close does not make it any younger.
        (await BackupChainClose.CloseAsync(target, chain, new ManualTimeProvider(_now.AddDays(1)), Token)).ShouldBeTrue();
        await FileRepoBackup.CloseChainAsync(target, (await ListAsync(target)).ShouldHaveSingleItem(), Token);

        var after = await ReadInfoAsync(target, chain);
        after.ShouldBe(before);
        after.Closing!.Value.Time.ShouldBe(_now);
    }

    [TestMethod]
    public async Task Close_ChainThatAWriterHolds_IsRefused_AndTheWriterGoesOn()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = await CreateChainAsync(target, NewInfo());
        var before = await ReadInfoAsync(target, chain);

        await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token))
        {
            (await Should.ThrowAsync<BackupTargetException>(() => BackupChainClose.CloseAsync(target, chain, TimeProvider.System, Token)))
                .Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);

            (await ReadInfoAsync(target, chain)).ShouldBe(before);
            writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
            await ReplaceInfoAsync(writer, chain, info => info with { Bytes = 7 });
        }

        (await BackupChainClose.CloseAsync(target, chain, TimeProvider.System, Token)).ShouldBeTrue();
        var after = await ReadInfoAsync(target, chain);
        (after.Closing is not null, after.Bytes).ShouldBe((true, 7));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Close_ChainThatIsNotThere_OrWasOnlyHalfCreated_IsNotFound_AndCreatesNothing(bool isHalfCreated)
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var info = NewInfo();
        var chain = new BackupChainAddress(info.RepositoryId, info.ChainId);

        if (isHalfCreated)
            await (await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token)).DisposeAsync();

        (await BackupChainClose.CloseAsync(target, chain, TimeProvider.System, Token)).ShouldBeFalse();

        var failure = await Should.ThrowAsync<BackupTargetException>(() => FileRepoBackup.CloseChainAsync(target, new BackupChainInfo(info), Token));
        failure.Kind.ShouldBe(BackupTargetErrorKind.NotFound);
        failure.Message.ShouldContain(chain.ToString());

        (await ListAsync(target)).ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(BadInfo.Damaged)]
    [DataRow(BadInfo.TooLong)]
    [DataRow(BadInfo.OfAnotherChain)]
    [DataRow(BadInfo.OfAnotherRepository)]
    [DataRow(BadInfo.Newer)]
    public async Task Close_ChainThatCannotBeRead_Fails_AndChangesNothing(BadInfo kind)
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var (chain, content, failure) = NewBadInfo(kind);

        await CreateChainAsync(target, chain, content);
        var listed = (await ListAsync(target)).ShouldHaveSingleItem();

        (await Should.ThrowAsync(() => FileRepoBackup.CloseChainAsync(target, listed, Token), failure)).Message.ShouldBe(listed.Failure!.Message);
        (await ReadContentAsync(target, chain)).ShouldBe(content);
    }

    [TestMethod]
    public async Task Writer_ThatOpensAClosedChain_FindsItClosed_AndOneWithAnEarlierLookCannotReplaceIt()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        var chain = await CreateChainAsync(target, NewInfo());
        string earlier;

        await using (var reader = await target.OpenReaderAsync(chain, Token))
            earlier = (await BackupChainInfoReader.TryReadAsync(reader, chain, Token)).ShouldNotBeNull().Tag;

        (await BackupChainClose.CloseAsync(target, chain, TimeProvider.System, Token)).ShouldBeTrue();

        // The target does not know what closed means: whoever opens the chain reads its chain.info, and stops there.
        await using var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        (await BackupChainInfoReader.TryReadAsync(writer, chain, Token)).ShouldNotBeNull().File.Closing.ShouldNotBeNull();

        var content = BackupContent.FromBytes(NewInfo(chain).GetContent(Guid.NewGuid()));

        (await Should.ThrowAsync<BackupTargetException>(
            () => writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, content, BackupCondition.MustMatch(earlier), Token).AsTask()))
            .Kind.ShouldBe(BackupTargetErrorKind.Conflict);

        (await ReadInfoAsync(target, chain)).Closing.ShouldNotBeNull();
    }

    [TestMethod]
    public async Task Calls_WithACancelledToken_AreCancelled_AndChangeNothing()
    {
        await using var host = await CreateHostAsync();
        var target = host.GetTarget();
        await CreateChainAsync(target, NewInfo());
        var chain = (await ListAsync(target)).ShouldHaveSingleItem();
        var cancelled = new CancellationToken(true);

        await Should.ThrowAsync<OperationCanceledException>(() => FileRepoBackup.CloseChainAsync(target, chain, cancelled));

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in FileRepoBackup.ListChainsAsync(target, null, cancelled))
            {
            }
        });

        (await ListAsync(target)).ShouldHaveSingleItem().IsClosed.ShouldBeFalse();
    }

    private protected abstract ValueTask<BackupTargetTestHost> CreateHostAsync();

    private static BackupChainInfoFile NewInfo(BackupChainAddress? chain = null, BackupTimeValidation validation = BackupTimeValidation.ReferenceSource)
    {
        var address = chain ?? new(Guid.NewGuid(), Guid.NewGuid());
        var policy = new BackupPolicy(_policy.Retention, "target") { TimeValidation = validation };

        return new BackupChainInfoFile(address.ChainId, address.RepositoryId, BackupTargetContent.AllFiles, policy);
    }

    // A chain, the content of its chain.info, and the type of the failure to read it.
    private static (BackupChainAddress Chain, byte[] Content, Type Failure) NewBadInfo(BadInfo kind)
    {
        var info = NewInfo();
        var chain = new BackupChainAddress(info.RepositoryId, info.ChainId);
        byte[] content = info.GetContent(Guid.NewGuid());

        return kind switch
        {
            BadInfo.Damaged => (chain, content[..^10], typeof(InvalidDataException)),
            BadInfo.TooLong => (chain, [.. content, .. new byte[BackupKeyReader.MaxFileLength]], typeof(InvalidDataException)),
            BadInfo.OfAnotherChain => (chain with { ChainId = Guid.NewGuid() }, content, typeof(InvalidDataException)),
            BadInfo.OfAnotherRepository => (chain with { RepositoryId = Guid.NewGuid() }, content, typeof(InvalidDataException)),
            _ => (chain, [.. "version=2\n"u8, .. content.AsSpan(content.IndexOf((byte)'\n') + 1)], typeof(NotSupportedException)),
        };
    }

    private async Task<BackupChainAddress> CreateChainAsync(BackupTarget target, BackupChainInfoFile info)
    {
        var chain = new BackupChainAddress(info.RepositoryId, info.ChainId);
        await CreateChainAsync(target, chain, info.GetContent(Guid.NewGuid()));

        return chain;
    }

    private async Task CreateChainAsync(BackupTarget target, BackupChainAddress chain, byte[] content)
    {
        await using var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, BackupContent.FromBytes(content), BackupCondition.MustNotExist, Token);
    }

    private async Task ReplaceInfoAsync(BackupChainWriter writer, BackupChainAddress chain, Func<BackupChainInfoFile, BackupChainInfoFile> change)
    {
        var (file, tag) = (await BackupChainInfoReader.TryReadAsync(writer, chain, Token)).ShouldNotBeNull();
        var content = BackupContent.FromBytes(change(file).GetContent(Guid.NewGuid()));

        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, content, BackupCondition.MustMatch(tag), Token);
    }

    private async Task<BackupChainInfoFile> ReadInfoAsync(BackupTarget target, BackupChainAddress chain)
    {
        return BackupChainInfoFile.Parse(await ReadContentAsync(target, chain)).File.ShouldNotBeNull();
    }

    private async Task<byte[]> ReadContentAsync(BackupTarget target, BackupChainAddress chain)
    {
        await using var reader = await target.OpenReaderAsync(chain, Token);
        await using var stream = await reader.OpenReadAsync(BackupChainLayout.ChainInfoFileKey, 0, Token);
        var content = new MemoryStream();
        await stream.Content.CopyToAsync(content, Token);

        return content.ToArray();
    }

    private async Task<List<BackupChainInfo>> ListAsync(BackupTarget target, Guid? repositoryId = null)
    {
        var chains = new List<BackupChainInfo>();

        await foreach (var chain in FileRepoBackup.ListChainsAsync(target, repositoryId, Token))
            chains.Add(chain);

        return chains;
    }

    public enum BadInfo
    {
        Damaged,
        TooLong,
        OfAnotherChain,
        OfAnotherRepository,
        Newer,
    }
}

[PrefixTestClass]
public sealed class FakeBackupChainCallsTests : BackupChainCallsTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync()
    {
        var target = new FakeBackupTarget(Random.Shared.Next());
        TestContext.WriteLine($"Seed: {target.Seed}");

        return new(new FakeBackupTargetTestHost(target, null));
    }
}

[PrefixTestClass]
public sealed class FileSystemBackupChainCallsTests : BackupChainCallsTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync()
    {
        return new(new FileSystemBackupTargetTestHost(BackupChecksum.None) { AccessWait = TimeSpan.FromMilliseconds(200) });
    }
}

// Against the service in memory.
[PrefixTestClass]
public sealed class S3BackupChainCallsTests : BackupChainCallsTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync() => new(new S3BackupTargetTestHost(new FakeS3Service()));
}

// And against a real one. Inconclusive if there is none (see S3TestService).
[PrefixTestClass]
public sealed class S3ServiceBackupChainCallsTests : BackupChainCallsTests
{
    private protected override async ValueTask<BackupTargetTestHost> CreateHostAsync() => new S3BackupTargetTestHost(await S3TestService.GetAsync());
}
