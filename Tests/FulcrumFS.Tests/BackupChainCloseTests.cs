using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The closing and the listing of chains on a target that fails, or changes, in the middle of a call, and the wait of the closing for a lease. What holds on
// every kind of target is in BackupChainCallsTests.
[PrefixTestClass]
public sealed class BackupChainCloseTests
{
    private static readonly DateTime _now = new(2026, 11, 13, 2, 0, 0, DateTimeKind.Utc);

    private static readonly BackupChainInfoFile _info = new(
        Guid.NewGuid(), Guid.NewGuid(), BackupTargetContent.AllFiles, new BackupPolicy(TimeSpan.FromDays(90), "target") { TimeValidation = BackupTimeValidation.SystemClock })
    {
        FirstRestorableRun = 3,
        AsOf = new ChangeSetReference(42, Guid.NewGuid()),
    };

    private static readonly BackupChainAddress _chain = new(_info.RepositoryId, _info.ChainId);

    private readonly ManualTimeProvider _time = new(_now);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- Interruptions ---

    // Whichever call is the one that fails, whether it was carried out or not, the chain is as it was or closed, and closing it again settles it.
    [TestMethod]
    [DataRow(nameof(FakeBackupOperation.OpenReader), 0, false, false)]
    [DataRow(nameof(FakeBackupOperation.OpenRead), 0, false, false)]
    [DataRow(nameof(FakeBackupOperation.OpenWriter), 0, false, false)]
    [DataRow(nameof(FakeBackupOperation.OpenWriter), 0, true, false)]
    [DataRow(nameof(FakeBackupOperation.OpenRead), 1, false, false)]
    [DataRow(nameof(FakeBackupOperation.Commit), 0, false, false)]
    [DataRow(nameof(FakeBackupOperation.Commit), 0, true, true)]
    public async Task Close_ThatFailsAtAnyCall_LeavesTheChainAsItWasOrClosed_AndCanBeRepeated(
        string operation, int skip, bool isCarriedOut, bool isClosedThen)
    {
        var target = NewTarget();
        byte[] before = GetContent(target);

        target.Fail(new FakeBackupFailure(Enum.Parse<FakeBackupOperation>(operation), BackupTargetErrorKind.Unreachable) { Skip = skip, IsCarriedOut = isCarriedOut });
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => CloseAsync(target));

        byte[] between = GetContent(target);

        if (isClosedThen)
            ShouldBeClosedAt(target, _now);
        else
            between.ShouldBe(before);

        _time.Advance(TimeSpan.FromHours(1));
        (await CloseAsync(target)).ShouldBeTrue();

        if (isClosedThen)
            GetContent(target).ShouldBe(between);
        else
            ShouldBeClosedAt(target, _now.AddHours(1));
    }

    // The end of the process, before and after the commit.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Close_WhoseProcessEndsAtTheCommit_LeavesTheChainAsItWasOrClosed_AndCanBeRepeated(bool isAfterIt)
    {
        var target = NewTarget();
        byte[] before = GetContent(target);

        target.Calling = call =>
        {
            if (call.Operation == (isAfterIt ? FakeBackupOperation.GiveUp : FakeBackupOperation.Commit))
                target.CrashWriter(_chain);

            return Task.CompletedTask;
        };

        try
        {
            await CloseAsync(target);
        }
        catch (FakeBackupCrashException)
        {
        }

        target.Calling = null;

        if (isAfterIt)
            ShouldBeClosedAt(target, _now);
        else
            GetContent(target).ShouldBe(before);

        (await CloseAsync(target)).ShouldBeTrue();
        ShouldBeClosedAt(target, _now);
    }

    // The commit is carried out, and nobody hears of it: its answer is lost, it is still on its way, its lease ends, or the caller has given up waiting.
    [TestMethod]
    [DataRow("lost")]
    [DataRow("late")]
    [DataRow("lease")]
    [DataRow("cancelled")]
    public async Task Close_WhoseCommitIsCarriedOutWithoutAnAnswer_Fails_AndIsSettledByClosingAgain(string what)
    {
        var target = NewTarget();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var failure = new FakeBackupFailure(
            FakeBackupOperation.Commit, what is "lease" ? BackupTargetErrorKind.LeaseLost : BackupTargetErrorKind.Unreachable)
        {
            IsCarriedOut = what is not "late",
            IsLate = what is "late",
            WaitsForCancellation = what is "cancelled",
        };

        target.Fail(failure);
        var close = BackupChainClose.CloseAsync(target, _chain, _time, cancellation.Token);

        if (what is "cancelled")
        {
            await failure.CarriedOut.WaitAsync(TimeSpan.FromMinutes(1), Token);
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => close);
        }
        else
        {
            await ShouldFailAsync(failure.Kind, () => close);
        }

        if (what is not "late")
            ShouldBeClosedAt(target, _now);

        (await CloseAsync(target)).ShouldBeTrue();
        ShouldBeClosedAt(target, _now);
    }

    // Nothing is known of a chain while its target is away, so the answer is not that there is none.
    [TestMethod]
    public async Task Close_OnATargetThatIsMissing_Fails()
    {
        var target = NewTarget();
        target.IsMissing = true;

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => CloseAsync(target));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ListAsync(target));
    }

    // --- The time ---

    // Also of a run whose own time was not validated, and of one that chain.info is behind: the clock gave that time as well.
    [TestMethod]
    [DataRow(-1, false)]
    [DataRow(0, true)]
    [DataRow(1, true)]
    public async Task Close_RecordsTheTimeOfTheClock_UnlessTheNewestManifestIsLater(int secondsAfterTheSeal, bool isRecorded)
    {
        var target = NewTarget();
        SetManifest(target, 42, _now.AddDays(-1));
        SetManifest(target, 43, _now.AddSeconds(-secondsAfterTheSeal));

        (await CloseAsync(target)).ShouldBeTrue();
        GetInfo(target).Closing.ShouldBe(new BackupChainClosing(42, isRecorded ? _now : null));
    }

    // The times of a chain are rounded up to the second.
    [TestMethod]
    public async Task Close_InTheSecondInWhichTheLastRunWasSealed_RecordsTheTime()
    {
        var target = NewTarget();
        SetManifest(target, 42, _now.AddMilliseconds(300));
        _time.Advance(TimeSpan.FromMilliseconds(500));

        (await CloseAsync(target)).ShouldBeTrue();
        ShouldBeClosedAt(target, _now.AddSeconds(1));
    }

    [TestMethod]
    [DataRow("damaged")]
    [DataRow("newer")]
    [DataRow("gone")]
    public async Task Close_ChainWhoseNewestManifestCannotBeRead_ClosesIt_WithoutATime(string kind)
    {
        var target = NewTarget();
        string key = BackupChainLayout.GetManifestKey(42);
        SetManifest(target, 42, _now.AddDays(-1));

        if (kind is "damaged")
        {
            target.SetObject(_chain, key, "damaged"u8.ToArray());
        }
        else if (kind is "newer")
        {
            string title = $"{ManifestFormat.Title} {BackupLineFormat.Version}\n";
            string manifest = Encoding.ASCII.GetString(target.GetObjects(_chain)[key]);
            manifest.ShouldStartWith(title);
            target.SetObject(_chain, key, Encoding.ASCII.GetBytes($"{ManifestFormat.Title} {BackupLineFormat.Version + 1}\n{manifest[title.Length..]}"));
        }
        else
        {
            // Between the listing and the read.
            target.Calling = call =>
            {
                if (call is { Operation: FakeBackupOperation.OpenRead } && call.Key == key)
                    target.RemoveObject(_chain, key);

                return Task.CompletedTask;
            };
        }

        (await CloseAsync(target)).ShouldBeTrue();
        GetInfo(target).Closing.ShouldBe(new BackupChainClosing(42, null));
    }

    // Such as a key that may not list.
    [TestMethod]
    public async Task Close_ChainWhoseManifestsCannotBeListed_ClosesIt_WithoutATime()
    {
        var target = NewTarget();
        SetManifest(target, 42, _now.AddDays(-1));
        target.Fail(new FakeBackupFailure(FakeBackupOperation.List, BackupTargetErrorKind.AccessDenied));

        (await CloseAsync(target)).ShouldBeTrue();
        GetInfo(target).Closing.ShouldBe(new BackupChainClosing(42, null));
    }

    // What passes is not taken for an answer about the manifest: the next attempt records the time.
    [TestMethod]
    [DataRow(nameof(FakeBackupOperation.List))]
    [DataRow(nameof(FakeBackupOperation.OpenRead))]
    public async Task Close_WhoseTargetGoesBeforeTheManifestIsRead_Fails_AndCanBeRepeated(string operation)
    {
        var target = NewTarget();
        string key = BackupChainLayout.GetManifestKey(42);
        SetManifest(target, 42, _now.AddDays(-1));

        target.Fail(new FakeBackupFailure(Enum.Parse<FakeBackupOperation>(operation), BackupTargetErrorKind.Unreachable)
        {
            Key = operation is nameof(FakeBackupOperation.OpenRead) ? key : null,
        });

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => CloseAsync(target));
        GetInfo(target).Closing.ShouldBeNull();

        (await CloseAsync(target)).ShouldBeTrue();
        ShouldBeClosedAt(target, _now);
    }

    // --- Changes in between ---

    // Also what a target answers with a conflict whose provider sent the commit again after it had been carried out.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Close_ChainThatIsClosedByAnother_IsDone_AndKeepsTheOtherClose(bool isBeforeTheLease)
    {
        var target = NewTarget();
        byte[] closed = (_info with { Closing = new BackupChainClosing(41, _now.AddDays(-1)) }).GetContent(Guid.NewGuid());

        At(target, isBeforeTheLease ? FakeBackupOperation.OpenWriter : FakeBackupOperation.Commit, () => SetContent(target, closed));

        (await CloseAsync(target)).ShouldBeTrue();
        GetContent(target).ShouldBe(closed);
    }

    [TestMethod]
    public async Task Close_ChainThatIsChangedUnderTheCommit_IsAConflict_AndKeepsTheChange()
    {
        var target = NewTarget();
        byte[] changed = (_info with { Bytes = 9 }).GetContent(Guid.NewGuid());

        At(target, FakeBackupOperation.Commit, () => SetContent(target, changed));

        await ShouldFailAsync(BackupTargetErrorKind.Conflict, () => CloseAsync(target));
        GetContent(target).ShouldBe(changed);
    }

    // What a reader sees can be of a writer that ended before it was durable, which only the opening of the next writer makes it.
    [TestMethod]
    public async Task Close_ChainThatIsClosed_OpensAWriterBeforeItSaysSo_AndCommitsNothing()
    {
        var target = NewTarget();
        (await CloseAsync(target)).ShouldBeTrue();
        byte[] closed = GetContent(target);
        var calls = new List<FakeBackupOperation>();

        target.Calling = call =>
        {
            calls.Add(call.Operation);
            return Task.CompletedTask;
        };

        (await CloseAsync(target)).ShouldBeTrue();
        calls.ShouldContain(FakeBackupOperation.OpenWriter);
        calls.ShouldNotContain(FakeBackupOperation.Commit);
        GetContent(target).ShouldBe(closed);

        target.Fail(new FakeBackupFailure(FakeBackupOperation.OpenWriter, BackupTargetErrorKind.Unreachable));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => CloseAsync(target));
    }

    // What was seen before the lease was taken does not count: the close goes on from what is there under it.
    [TestMethod]
    public async Task Close_ChainThatIsChangedBeforeTheLease_ClosesWhatIsThereThen()
    {
        var target = NewTarget();
        var changed = _info with { AsOf = new ChangeSetReference(43, Guid.NewGuid()), Bytes = 9 };

        At(target, FakeBackupOperation.OpenWriter, () => SetContent(target, changed.GetContent(Guid.NewGuid())));

        (await CloseAsync(target)).ShouldBeTrue();
        var info = GetInfo(target);
        (info.Closing, info.Bytes).ShouldBe((new BackupChainClosing(43, _now), 9));
    }

    [TestMethod]
    [DataRow(nameof(FakeBackupOperation.OpenWriter))]
    [DataRow(nameof(FakeBackupOperation.Commit))]
    public async Task Close_ChainThatGoesInBetween_FindsNone_AndDoesNotBringItBack(string operation)
    {
        var target = NewTarget();
        At(target, Enum.Parse<FakeBackupOperation>(operation), () => target.RemoveObject(_chain, BackupChainLayout.ChainInfoFileKey));

        (await CloseAsync(target)).ShouldBeFalse();
        target.GetObjects(_chain).ShouldBeEmpty();
    }

    // Not even an empty one, which a writer that may create the chain would hold then.
    [TestMethod]
    public async Task Close_ChainThatGoesBeforeTheLease_OpensNoWriter()
    {
        var target = NewTarget();
        var calls = new List<FakeBackupOperation>();

        At(target, FakeBackupOperation.OpenWriter, () =>
        {
            target.RemoveObject(_chain, BackupChainLayout.ChainInfoFileKey);

            target.Calling = call =>
            {
                calls.Add(call.Operation);
                return Task.CompletedTask;
            };
        });

        (await CloseAsync(target)).ShouldBeFalse();
        calls.ShouldBeEmpty();
    }

    // Between the opening of the writer and the reading under its lease.
    [TestMethod]
    public async Task Close_ChainThatGoesUnderTheLease_FindsNone()
    {
        var target = NewTarget();
        int reads = 0;

        target.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.OpenRead && ++reads is 2)
                target.RemoveObject(_chain, BackupChainLayout.ChainInfoFileKey);

            return Task.CompletedTask;
        };

        (await CloseAsync(target)).ShouldBeFalse();
    }

    // --- The wait for the lease ---

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task CloseWaitingForLease_OfAWriterThatEnded_WaitsForItsLease_AndCloses(bool isS3, bool watchesLease)
    {
        await using BackupTargetTestHost host = isS3
            ? new S3BackupTargetTestHost(new FakeS3Service())
            : new FakeBackupTargetTestHost(new FakeBackupTarget(Random.Shared.Next(), _time)
            {
                LeasePeriod = TimeSpan.FromMinutes(1), WatchesLease = watchesLease,
            }, _time);

        var time = host is S3BackupTargetTestHost s3 ? s3.Time : _time;
        var period = isS3 ? S3Lease.Period : TimeSpan.FromMinutes(1);
        var target = host.GetTarget();
        var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.CreateIfMissing, Token);

        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, NewContent(), BackupCondition.MustNotExist, Token);
        await host.InterruptAsync(_chain, writer);

        var close = BackupChainClose.CloseWaitingForLeaseAsync(target, _chain, time.ManualTimers, Token);

        // The one timer is that of the wait, since the writer that ended renews nothing any more.
        await RepoOwnerTestHarness.WaitUntilAsync(() => time.ManualTimersSet is 1);
        time.Advance(period);
        close.IsCompleted.ShouldBeFalse();
        time.ManualTimersSet.ShouldBe(1);

        // The margin that is added to the period. The clock then stands still, so that the lease of the writer that closes the chain does not end meanwhile.
        time.Advance(TimeSpan.FromSeconds(1));
        (await close.WaitAsync(RepoOwnerTestHarness.Timeout, Token)).ShouldBeTrue();

        await using var reader = await target.OpenReaderAsync(_chain, Token);
        (await BackupChainInfoReader.TryReadAsync(reader, _chain, Token)).ShouldNotBeNull().File.Closing.ShouldNotBeNull();
    }

    [TestMethod]
    public async Task CloseWaitingForLease_OfAWriterThatGoesOn_FailsAfterOneWait()
    {
        var target = NewTarget(TimeSpan.FromMinutes(1));
        await using var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);
        var getOpens = CountOpens(target);

        var close = BackupChainClose.CloseWaitingForLeaseAsync(target, _chain, _time.ManualTimers, Token);

        await RepoOwnerTestHarness.WaitUntilAsync(() => _time.ManualTimersSet > 0);
        close.IsCompleted.ShouldBeFalse();
        getOpens().ShouldBe(1);
        _time.Advance(TimeSpan.FromMinutes(2));

        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, () => close.WaitAsync(RepoOwnerTestHarness.Timeout, Token));
        getOpens().ShouldBe(2);
        GetInfo(target).Closing.ShouldBeNull();
    }

    // Such as a lock file, of which it is known at once that somebody holds it.
    [TestMethod]
    public async Task CloseWaitingForLease_OnATargetWhoseLeaseHasNoPeriod_FailsAtOnce()
    {
        var target = NewTarget();
        await using var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);
        var getOpens = CountOpens(target);

        await ShouldFailAsync(
            BackupTargetErrorKind.LeaseHeld,
            () => BackupChainClose.CloseWaitingForLeaseAsync(target, _chain, _time.ManualTimers, Token).WaitAsync(RepoOwnerTestHarness.Timeout, Token));

        getOpens().ShouldBe(1);
    }

    [TestMethod]
    public async Task CloseWaitingForLease_ThatIsCancelledMeanwhile_IsCancelled()
    {
        var target = NewTarget(TimeSpan.FromMinutes(1));
        await using var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var close = BackupChainClose.CloseWaitingForLeaseAsync(target, _chain, _time.ManualTimers, cancellation.Token);

        await RepoOwnerTestHarness.WaitUntilAsync(() => _time.ManualTimersSet > 0);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => close.WaitAsync(RepoOwnerTestHarness.Timeout, Token));
        GetInfo(target).Closing.ShouldBeNull();
    }

    // --- The listing ---

    [TestMethod]
    public async Task List_ChainThatGoesBetweenTheListingAndItsReading_IsLeftOut()
    {
        var target = NewTarget();
        At(target, FakeBackupOperation.OpenReader, () => target.RemoveObject(_chain, BackupChainLayout.ChainInfoFileKey));

        (await ListAsync(target)).ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(nameof(FakeBackupOperation.OpenReader))]
    [DataRow(nameof(FakeBackupOperation.OpenRead))]
    [DataRow(nameof(FakeBackupOperation.Read))]
    public async Task List_ChainThatTheTargetFailsFor_IsGivenWithTheFailure_AndTheOthersAreRead(string operation)
    {
        var target = NewTarget();
        var other = new BackupChainInfoFile(Guid.NewGuid(), Guid.NewGuid(), BackupTargetContent.AllFiles, new BackupPolicy(TimeSpan.FromDays(1), "target"));
        target.SetObject(new(other.RepositoryId, other.ChainId), BackupChainLayout.ChainInfoFileKey, other.GetContent(Guid.NewGuid()));
        target.Fail(new FakeBackupFailure(Enum.Parse<FakeBackupOperation>(operation), BackupTargetErrorKind.Refused));

        var chains = await ListAsync(target);

        chains.Count.ShouldBe(2);
        chains.Single(c => c.Failure is not null).Failure.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.Refused);
        chains.Single(c => c.Failure is null).IsClosed.ShouldBeFalse();
    }

    [TestMethod]
    public async Task List_ThatTheTargetCannotMake_Fails()
    {
        var target = NewTarget();
        target.Fail(new FakeBackupFailure(FakeBackupOperation.ListChains, BackupTargetErrorKind.Unreachable));

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ListAsync(target));
    }

    [TestMethod]
    public async Task Calls_RefuseMissingArguments()
    {
        var target = NewTarget();
        var chain = new BackupChainInfo(_info);

        Should.Throw<ArgumentNullException>(() => FileRepoBackup.ListChainsAsync(null!)).ParamName.ShouldBe("target");
        (await Should.ThrowAsync<ArgumentNullException>(() => FileRepoBackup.CloseChainAsync(null!, chain, Token))).ParamName.ShouldBe("target");
        (await Should.ThrowAsync<ArgumentNullException>(() => FileRepoBackup.CloseChainAsync(target, null!, Token))).ParamName.ShouldBe("chain");
    }

    private static BackupContent NewContent() => BackupContent.FromBytes(_info.GetContent(Guid.NewGuid()));

    private static byte[] GetContent(FakeBackupTarget target) => target.GetObjects(_chain)[BackupChainLayout.ChainInfoFileKey];

    private static void SetContent(FakeBackupTarget target, byte[] content) => target.SetObject(_chain, BackupChainLayout.ChainInfoFileKey, content);

    private static BackupChainInfoFile GetInfo(FakeBackupTarget target) => BackupChainInfoFile.Parse(GetContent(target)).File.ShouldNotBeNull();

    private static void ShouldBeClosedAt(FakeBackupTarget target, DateTime time)
    {
        GetInfo(target).Closing.ShouldBe(new BackupChainClosing(42, time));
    }

    private static void SetManifest(FakeBackupTarget target, long run, DateTime sealedAt)
    {
        var header = new ManifestHeader(_chain.ChainId, new(run, Guid.NewGuid()), run, null, new BackupRunTimes(sealedAt, sealedAt, sealedAt, null));
        target.SetObject(_chain, BackupChainLayout.GetManifestKey(run), RestoreTestHarness.Write(header, []));
    }

    // Does something once, when a call of a kind is about to be made.
    private static void At(FakeBackupTarget target, FakeBackupOperation operation, Action action)
    {
        target.Calling = call =>
        {
            if (call.Operation == operation)
            {
                target.Calling = null;
                action();
            }

            return Task.CompletedTask;
        };
    }

    private static Func<int> CountOpens(FakeBackupTarget target)
    {
        int opens = 0;

        target.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.OpenWriter)
                Interlocked.Increment(ref opens);

            return Task.CompletedTask;
        };

        return () => Volatile.Read(ref opens);
    }

    private static async Task<BackupTargetException> ShouldFailAsync(BackupTargetErrorKind kind, Func<Task> action)
    {
        var exception = await Should.ThrowAsync<BackupTargetException>(action);
        exception.Kind.ShouldBe(kind, exception.Message);

        return exception;
    }

    // A target with the chain, which is open and held by nobody.
    private FakeBackupTarget NewTarget(TimeSpan leasePeriod = default)
    {
        var target = new FakeBackupTarget(Random.Shared.Next(), _time) { LeasePeriod = leasePeriod };
        TestContext.WriteLine($"Seed: {target.Seed}");
        SetContent(target, _info.GetContent(Guid.NewGuid()));

        return target;
    }

    private Task<bool> CloseAsync(FakeBackupTarget target) => BackupChainClose.CloseAsync(target, _chain, _time, Token);

    private async Task<List<BackupChainInfo>> ListAsync(BackupTarget target)
    {
        var chains = new List<BackupChainInfo>();

        await foreach (var chain in FileRepoBackup.ListChainsAsync(target, cancellationToken: Token))
            chains.Add(chain);

        return chains;
    }
}
