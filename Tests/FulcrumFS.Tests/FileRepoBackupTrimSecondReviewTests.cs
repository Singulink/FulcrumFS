using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// The second look at the public trim: the run of a backup that did not finish, and the reason of a record that cannot be used.
[PrefixTestClass]
public sealed class FileRepoBackupTrimSecondReviewTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // The run after the one that the chain is as of is reported exactly if it would have expired had its apply come to its end, and nothing else is another than then.
    [TestMethod]
    public void RunThatDidNotFinish_IsReported_ExactlyWhereItWouldHaveExpired()
    {
        int reported = 0;
        int silent = 0;

        for (int seed = 0; seed < 50_000; seed++)
        {
            string at = $"seed {seed}";
            var random = new Random(seed);
            long last = random.Next(2, 6);
            bool goesBySystemClock = random.Next(3) is 0;

            var policy = new BackupPolicy(TimeSpan.FromHours(random.Next(24, 72)), "local")
            {
                TimeValidation = goesBySystemClock ? BackupTimeValidation.SystemClock : BackupTimeValidation.ReferenceSource,
            };

            // Most are in order, and some are wrong by much.
            var manifests = new List<(long Run, ManifestHeader? Header)>();

            for (long run = 1; run <= last; run++)
            {
                double hour = random.Next(8) is 0 ? random.Next(0, 200) : run * 10;
                BackupTimeValidation? validatedBy = random.Next(4) switch { 0 => null, 1 => BackupTimeValidation.SystemClock, _ => BackupTimeValidation.ReferenceSource };
                var header = new ManifestHeader(
                    ChainId, new ChangeSetReference(run, Guid.NewGuid()), run, null, new BackupRunTimes(Hour(hour), Hour(hour + 0.1), Hour(hour + 0.2), validatedBy));

                manifests.Add((run, random.Next(15) is 0 ? null : header));
            }

            var unfinished = Chain(last - 1).WithPolicyValues(policy);

            if (random.Next(3) is 0)
                unfinished = unfinished with { SealedBefore = new BackupRunBound(random.Next(1, (int)last + 1), Hour(random.Next(10, 80))) };

            if (random.Next(3) is 0)
                unfinished = unfinished with { Closing = new BackupChainClosing(last - 1, random.Next(2) is 0 ? null : Hour(random.Next(40, 80))) };

            var now = Hour(random.Next(20, 260));
            var (end, expired) = Trim(unfinished);
            var (finishedEnd, finishedExpired) = Trim(unfinished with { AsOf = new ChangeSetReference(last, Guid.NewGuid()) });

            bool wouldHaveExpired = finishedExpired == last;
            end.UnfinishedRun.ShouldBe(wouldHaveExpired ? last : null, at);
            finishedEnd.UnfinishedRun.ShouldBeNull(at);
            expired.ShouldBe(wouldHaveExpired ? last - 1 : finishedExpired, at);

            (end.IsChainExpired, end.TimeThatKeepsChain, end.NewCloseTime, end.IsTimeBeforeNewestRun).ShouldBe(
                (finishedEnd.IsChainExpired, finishedEnd.TimeThatKeepsChain, finishedEnd.NewCloseTime, finishedEnd.IsTimeBeforeNewestRun), at);

            _ = wouldHaveExpired ? reported++ : silent++;

            (BackupTrimEnd End, long Expired) Trim(BackupChainInfoFile chain)
            {
                var decision = new BackupTrimDecision(chain, now, chain.TimeValidation, BackupTrimLimits.None);
                long through = 0;

                foreach (var (run, header) in manifests)
                    through = (header is null ? decision.AddDamaged(run) : decision.Add(header, null))?.Run ?? through;

                var result = decision.Complete();
                return (result, result.Expired?.Run ?? through);
            }
        }

        TestContext.WriteLine($"{reported} reported, {silent} not");
        reported.ShouldBeGreaterThan(1000);
        silent.ShouldBeGreaterThan(1000);
    }

    // A live repository: nothing is reported of a backup that has just failed, it is once it is old, and the next backup puts it right, as the documentation says.
    [TestMethod]
    public async Task RunThatDidNotFinish_IsPutRightByTheNextBackup()
    {
        var owners = new RepoOwnerTestHarness();
        var target = new FakeBackupTarget(0);
        var provider = BackupTargetProvider.Create((_, _) => new(target));
        await using var repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero), o => o.UseBackupServices(provider));
        await repo.EnsureCreatedAsync(Token);
        await repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: Token);
        var validation = new ReferenceTimeValidation(owners.Time);
        await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        var file = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        await WaitAsync((await repo.RunHousekeepingAsync(Token)).SealedRun!.Value, BackupTargetState.UpToDate);
        await WaitAsync(await DeleteAndRunAsync(null), BackupTargetState.UpToDate);

        var failure = new FakeBackupFailure(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = BackupChainLayout.ChainInfoFileKey, Times = int.MaxValue };
        target.Fail(failure);
        long run = await DeleteAndRunAsync(file);
        await WaitAsync(run, BackupTargetState.Failed);
        target.Stop(failure);

        (await TrimAsync()).RunHeldByUnfinishedBackup.ShouldBeNull();
        owners.Time.Advance(TimeSpan.FromDays(40));
        var result = await TrimAsync();
        (result.IsComplete, result.RunHeldByUnfinishedBackup).ShouldBe((false, run));
        (await HasGroupAsync()).ShouldBeTrue();

        await WaitAsync(await DeleteAndRunAsync(null), BackupTargetState.UpToDate);
        result = await TrimAsync();
        (result.IsComplete, result.RunHeldByUnfinishedBackup, result.DeletedFiles).ShouldBe((true, null, 1));
        (await HasGroupAsync()).ShouldBeFalse();

        // Without a file to delete it adds one, so that there is something to report.
        async Task<long> DeleteAndRunAsync(FileId? deleted)
        {
            await FileRepoTransactionTestHarness.CommittedFileAsync(repo);

            if (deleted is { } id)
            {
                await using var transaction = await repo.BeginTransactionAsync();
                await transaction.DeleteAsync(id);
                await transaction.CommitWithoutDatabaseAsync();
            }

            return (await repo.RunHousekeepingAsync(Token)).SealedRun!.Value;
        }

        async Task WaitAsync(long number, BackupTargetState state)
        {
            await repo.WaitForTargetsAsync(number, "local", Token);

            await RepoOwnerTestHarness.WaitUntilAsync(
                () => repo.Owner.BackupTargets.GetStatuses().Single().State == state && !repo.Owner.BackupTargets.IsReclaiming);
        }

        async Task<BackupChainTrimResult> TrimAsync()
        {
            var chain = await FileRepoBackup.ListChainsAsync(target, null, Token).SingleAsync(Token);

            for (var end = DateTime.UtcNow + RepoOwnerTestHarness.Timeout; ; await Task.Delay(10, Token))
            {
                try
                {
                    return await FileRepoBackup.TrimCoreAsync(target, chain.Address, null, validation, TimeProvider.System, Token);
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld && DateTime.UtcNow < end)
                {
                }
            }
        }

        async Task<bool> HasGroupAsync()
        {
            var chain = await FileRepoBackup.ListChainsAsync(target, null, Token).SingleAsync(Token);
            return BackupApplyTestHarness.GroupsOf(await BackupApplyTestHarness.ReadChainAsync(target, chain.Address)).ContainsKey(file.Guid);
        }
    }

    // A connection that fails for a moment, and content that is damaged on its way at the second attempt: the record is in order, and the reason says that it is damaged,
    // for which the documentation says that the record can be moved away.
    [TestMethod]
    public async Task RecordThatIsInOrder_CanBeSaidToBeDamaged_ForOneCall()
    {
        var now = BackupTime.RoundDown(DateTime.UtcNow);
        await using var h = new BackupTrimTestHarness(BackupTrimTestHarness.NewHost("fake"));
        h.Chain.Times = run => new(now.AddDays(-200), now.AddDays(-200), now.AddDays(-200).AddHours(run), BackupTimeValidation.ReferenceSource);
        await h.Chain.BaseAsync(1, ["keep", "x"]);
        await h.Chain.ApplyAsync(2, "D x");
        string key = BackupChainLayout.GetManifestKey(2);
        var target = (FakeBackupTarget)h.Host.GetTarget();
        target.Fail(new FakeBackupFailure(FakeBackupOperation.OpenRead, BackupTargetErrorKind.Unreachable) { Key = key });
        target.Fail(new FakeBackupFailure(FakeBackupOperation.OpenRead, BackupTargetErrorKind.Mismatch) { Key = key });

        var result = await FileRepoBackup.TrimChainAsync(target, h.Chain.Description, null, Token);
        result.UnreadableRuns.ShouldHaveSingleItem().Failure.ShouldBeOfType<InvalidDataException>();

        // Only the next call shows it.
        result = await FileRepoBackup.TrimChainAsync(target, h.Chain.Description, null, Token);
        result.IsComplete.ShouldBeTrue();
        (await h.ShowAsync()).ShouldBe(("keep", string.Empty));
    }
}
