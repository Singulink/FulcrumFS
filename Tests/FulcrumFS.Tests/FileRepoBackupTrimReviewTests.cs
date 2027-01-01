using System.Text;
using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// What the review of the public trim looked at beside FileRepoBackupTrimTests: whether the result says everything that it kept back and counts what is really gone,
// what it does beside others that work on the chain, and a call that ends in the middle.
[PrefixTestClass]
public sealed class FileRepoBackupTrimReviewTests
{
    private static readonly DateTime _now = BackupTime.RoundDown(DateTime.UtcNow);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- Whether the result says what was kept back ---

    // A backup that ended between its manifest and chain.info. Its run never expires in an open chain, whatever its age, and the result has to say so.
    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task RunOfABackupThatDidNotFinish_IsNotPassedOverInSilence(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await h.Chain.ApplyAsync(5, "D z", BackupTestApplyStep.ManifestCommitted);

        var result = await TrimAsync(h, null);
        result.TrimmedRuns.ShouldBe(4);
        (await h.ShowAsync()).ShouldBe(("keep z", "5"));
        result.IsComplete.ShouldBeFalse("z was deleted longer ago than the retention and is still there");
    }

    // The record is in order, and the process may not read it. The reason tells it from one that is damaged and can be moved away.
    [TestMethod]
    public async Task RecordThatMayNotBeRead_IsNamed_AndIsInOrderAgainAfterwards()
    {
        await using var h = NewHarness("fake");
        await ArrangeAsync(h);
        var target = (FakeBackupTarget)h.Host.GetTarget();

        var failure = new FakeBackupFailure(FakeBackupOperation.OpenRead, BackupTargetErrorKind.AccessDenied)
        {
            Key = BackupChainLayout.GetManifestKey(2), Times = int.MaxValue,
        };

        target.Fail(failure);

        for (int call = 0; call < 2; call++)
        {
            var result = await TrimAsync(h, null);
            var record = result.UnreadableRuns.ShouldHaveSingleItem();
            (result.IsComplete, record.Run, result.TrimmedRuns).ShouldBe((false, 2, call is 0 ? 1 : 0));
            record.Failure.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.AccessDenied);
        }

        target.Stop(failure);
        ShouldBeComplete(await TrimAsync(h, null));
        (await h.ShowAsync()).ShouldBe(("keep z", string.Empty));
    }

    // As one that may not be read: nothing is wrong with it. A restore refuses the chain, and does not pass the record over as it does with a damaged one.
    [TestMethod]
    public async Task RecordOfANewerVersion_IsToldFromADamagedOne_AsByARestore()
    {
        await using var h = NewHarness("fake");
        await ArrangeAsync(h);
        string manifest = Encoding.UTF8.GetString(h.Chain.GetManifest(2));
        string newer = manifest.Replace(ManifestFormat.Title + " 1", ManifestFormat.Title + " 2", StringComparison.Ordinal);
        newer.ShouldNotBe(manifest);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), Encoding.UTF8.GetBytes(newer));

        await Should.ThrowAsync<NotSupportedException>(() => FileRepoBackup.RestoreAsync(
            h.Host.GetTarget(), h.Chain.Description, 2, RestoreEnd.AtRun(4), RestoreIdentity.Copy, h.WorkDirectory.CombineDirectory("restored"), Token));

        var record = (await TrimAsync(h, null)).UnreadableRuns.ShouldHaveSingleItem();
        record.Run.ShouldBe(2);
        record.Failure.ShouldBeOfType<NotSupportedException>().Message.ShouldContain("newer");
    }

    // Whatever cannot be deleted, and whatever an earlier trim has left: what the results say is gone is what is gone, and a trim is complete if nothing is left that
    // has expired.
    [TestMethod]
    public async Task Counters_AgreeWithWhatIsGone_WhateverCannotBeDeleted()
    {
        for (int seed = 0; seed < 80; seed++)
        {
            string at = $"seed {seed}";
            var random = new Random(seed);
            await using var h = NewHarness("fake");
            var target = (FakeBackupTarget)h.Host.GetTarget();
            string[] names = ["a", "b", "c", "d", "e"];
            h.Chain.Times = run => TimesAt(_now.AddDays(-200).AddHours(run));

            foreach (string name in names)
                h.Chain.SetGroup(name, ("$main.txt", $"content of {name}"), ("thumb.png", "a variant"), ("x.png", "1"));

            await h.Chain.BaseAsync(1, ["keep", .. names]);
            var deleted = new HashSet<string>();
            var deletedByThird = new HashSet<string>();

            for (int run = 2; run <= 6; run++)
            {
                string[] changes = [.. names.Where(_ => random.Next(3) is 0)];
                deleted.UnionWith(changes);

                if (run <= 3)
                    deletedByThird.UnionWith(changes);

                await h.Chain.ApplyAsync(run, string.Join(", ", changes.Select(n => $"D {n}")));
            }

            // A trim that ended after it had said that the chain is trimmed through the third run, and had deleted some of the groups.
            if (random.Next(2) is 0)
            {
                await h.Chain.SetInfoAsync(i => i with
                {
                    TrimmedThrough = new BackupRunBound(3, h.Chain.Times(3).ReadTo), Bytes = i.Bytes - deletedByThird.Sum(GetBytes),
                });

                foreach (string name in deletedByThird.Where(_ => random.Next(3) is 0))
                    await h.Chain.LoseGroupAsync(name);
            }

            string[] stuck =
            [
                .. names.SelectMany(n => new[] { "$main.txt", "thumb.png", "x.png" }.Select(e => h.Chain.KeyOf(n, e))).Where(_ => random.Next(6) is 0),
                .. Enumerable.Range(1, 6).Select(r => BackupChainLayout.GetManifestKey(r)).Where(_ => random.Next(6) is 0),
            ];

            var failures = stuck
                .Select(k => new FakeBackupFailure(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = k, Times = int.MaxValue }).ToList();

            failures.ForEach(target.Fail);

            for (int call = 0; call < 3; call++)
            {
                if (call is 2)
                    failures.ForEach(target.Stop);

                var before = await h.ReadAsync();
                var infoBefore = await h.ReadInfoAsync();
                var result = await TrimAsync(h, null);
                var after = await h.ReadAsync();
                var infoAfter = await h.ReadInfoAsync();

                result.DeletedFiles.ShouldBe(h.NamesOfGroups(before).Length - h.NamesOfGroups(after).Length, at);
                result.TrimmedBytes.ShouldBe(infoBefore.Bytes - infoAfter.Bytes, at);
                result.TrimmedRuns.ShouldBe(BackupTrimTestHarness.ManifestRuns(before).Count(r => r > (infoBefore.TrimmedThrough?.Run ?? 0)), at);

                long goneOfLeftovers = BackupTrimTestHarness.ManifestRuns(before).Except(BackupTrimTestHarness.ManifestRuns(after))
                    .Count(r => r <= (infoBefore.TrimmedThrough?.Run ?? 0));

                result.FinishedLeftovers.ShouldBe(goneOfLeftovers, at);

                bool isEverythingGone = BackupTrimTestHarness.ManifestRuns(after).Length is 0 && !h.NamesOfGroups(after).Intersect(deleted).Any();
                result.IsComplete.ShouldBe(isEverythingGone, at);
                (result.FailedDeletions > 0).ShouldBe(!isEverythingGone, at);
                (result.FirstDeletionFailure is not null).ShouldBe(!isEverythingGone, at);

                if (call is 2)
                {
                    isEverythingGone.ShouldBeTrue(at);

                    // Nothing was subtracted twice, and nothing was left out.
                    infoAfter.Bytes.ShouldBe(h.NamesOfGroups(after).Sum(GetBytes), at);
                }
            }

            long GetBytes(string name) => h.Chain.GetGroup(name).Sum(e => (long)Encoding.UTF8.GetByteCount(e.Text));
        }
    }

    // The time of the last runs was never validated, as where the repository had no time source that answered. They count from the first trim that has a time, which
    // the result shows in nothing: a deletion of 200 days ago is still there after a complete trim with a retention of 90 days.
    [TestMethod]
    public async Task RunsWithoutAValidatedTime_CountFromTheFirstTrim()
    {
        await using var h = NewHarness("fake");
        var sealedAt = _now.AddDays(-200);
        h.Chain.Times = run => TimesAt(sealedAt.AddHours(run), run < 3);
        await h.Chain.BaseAsync(1, ["keep", "x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");

        var result = await TrimAsync(h, null);
        ShouldBeComplete(result);
        result.TrimmedRuns.ShouldBe(2);
        (await h.ShowAsync()).ShouldBe(("keep y", "3"));
        (await h.ReadInfoAsync()).SealedBefore!.Value.Run.ShouldBe(3);
    }

    // --- The time ---

    // The caller has listed the chain before the repository wrote another policy to it.
    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task ChainThatWasListedBeforeItAskedForAReference_IsGoneByAsItIsNow(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        var listed = await FileRepoBackup.ListChainsAsync(h.Host.GetTarget(), null, Token).SingleAsync(Token);
        listed.TimeValidation.ShouldBe(BackupTimeValidation.SystemClock);
        await GoByReferenceAsync(h);
        string[] before = await h.Chain.GetSnapshotAsync();

        (await FileRepoBackup.TrimChainAsync(h.Host.GetTarget(), listed, null, Token)).TimeNotValidated!.Reason.ShouldBe(BackupTimeNotValidatedReason.NoTimeSource);
        (await h.Chain.GetSnapshotAsync()).ShouldBe(before);
    }

    // An answer that comes after the 10 seconds does not count, neither for that call nor for one during the time in which the source is not asked. And one that is
    // put right is asked again once that time is over, at the moment that the result says.
    [TestMethod]
    public async Task SourceThatAnswersTooLate_LetsNothingExpire_AndIsAskedAgainWhenTheResultSays()
    {
        await using var h = NewHarness("fake");
        await ArrangeAsync(h);
        await GoByReferenceAsync(h);
        string[] before = await h.Chain.GetSnapshotAsync();
        var clock = new ManualTimeProvider(_now);
        var validation = new ReferenceTimeValidation(clock, clock.ManualTimers);
        var source = new ScriptedTimeSource();
        var held = source.Hold();

        var trim = TrimOnceAsync();
        await source.Asked.WaitAsync(RepoOwnerTestHarness.Timeout, Token);
        clock.Advance(SourceTimeValidation.QuestionLimit);
        (await trim.WaitAsync(RepoOwnerTestHarness.Timeout, Token)).TimeNotValidated!.Reason.ShouldBe(BackupTimeNotValidatedReason.SourceNotReturned);
        held.SetResult(TimeSpan.Zero);
        source.Script = null;

        BackupTimeNotValidated problem;

        do
            problem = (await TrimOnceAsync()).TimeNotValidated.ShouldNotBeNull();
        while (problem.Reason is BackupTimeNotValidatedReason.SourceNotReturned && !Token.IsCancellationRequested);

        problem.Reason.ShouldBe(BackupTimeNotValidatedReason.SourceTimedOut);
        problem.NextTryAt.ShouldBe(clock.UtcNow + SourceTimeValidation.RetryDelay);
        problem.NextTryAt!.Value.Offset.ShouldBe(TimeSpan.Zero);

        // However often it is called until then.
        clock.Advance(problem.NextTryAt.Value - clock.UtcNow - TimeSpan.FromTicks(1));

        for (int i = 0; i < 20; i++)
            (await TrimOnceAsync()).TimeNotValidated!.NextTryAt.ShouldBe(problem.NextTryAt);

        source.Calls.ShouldBe(1);
        (await h.Chain.GetSnapshotAsync()).ShouldBe(before);

        clock.Advance(TimeSpan.FromTicks(1));
        ShouldBeComplete(await TrimOnceAsync());
        source.Calls.ShouldBe(2);

        Task<BackupChainTrimResult> TrimOnceAsync()
        {
            return FileRepoBackup.TrimCoreAsync(h.Host.GetTarget(), h.Chain.Address, source, validation, TimeProvider.System, Token);
        }
    }

    // The answer is that of the source and not that of a chain: one chain whose offset does not allow it does not hold back another that does.
    [TestMethod]
    public async Task ChainThatRefusesTheOffset_DoesNotHoldBackAnother()
    {
        await using var h = NewHarness("fake");
        await ArrangeAsync(h);
        await GoByReferenceAsync(h, TimeSpan.FromSeconds(1));
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromMinutes(2) };
        (await TrimAsync(h, source)).TimeNotValidated!.Reason.ShouldBe(BackupTimeNotValidatedReason.ClockTooFarOff);

        h.UseNewChain();
        await ArrangeAsync(h);
        await GoByReferenceAsync(h);
        ShouldBeComplete(await TrimAsync(h, source));
        source.Calls.ShouldBe(1);
    }

    // --- Calls that end in the middle ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallThatLosesTheLeaseOrIsCancelled_Fails_LeavesTheLease_AndTheNextGoesOn(bool isCancelled)
    {
        for (int at = 1; ; at++)
        {
            await using var h = NewHarness("fake");
            await ArrangeAsync(h);
            var target = (FakeBackupTarget)h.Host.GetTarget();
            using var cancellation = new CancellationTokenSource();
            int calls = 0;

            target.Calling = call =>
            {
                if (call.Operation is not (FakeBackupOperation.OpenWriter or FakeBackupOperation.GiveUp) && ++calls == at)
                {
                    if (isCancelled)
                        cancellation.Cancel();
                    else
                        target.TakeLeaseAway(h.Chain.Address);
                }

                return Task.CompletedTask;
            };

            try
            {
                var result = await FileRepoBackup.TrimChainAsync(target, h.Chain.Description, null, cancellation.Token);

                // Nothing noticed it: it came with the last call, or there were fewer.
                target.Calling = null;
                result.IsComplete.ShouldBeTrue($"call {at}");
                (await h.ShowAsync()).ShouldBe(("keep z", string.Empty), $"call {at}");

                if (calls < at)
                {
                    at.ShouldBeGreaterThan(10);
                    return;
                }
            }
            catch (OperationCanceledException) when (isCancelled)
            {
            }
            catch (BackupTargetException ex) when (!isCancelled)
            {
                ex.Kind.ShouldBe(BackupTargetErrorKind.LeaseLost, $"call {at}");
            }

            target.Calling = null;
            ShouldBeComplete(await TrimAsync(h, null));
            (await h.ShowAsync()).ShouldBe(("keep z", string.Empty), $"call {at}");
        }
    }

    // The removal is no result with failed deletions. It fails the call, and has begun for good.
    [TestMethod]
    public async Task RemovalThatCannotDeleteAFile_FailsTheCall_AndGoesOnLater()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var h = NewHarness("file system");
        await ArrangeAsync(h);
        await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(4, _now.AddDays(-100)) });
        var host = (FileSystemBackupTargetTestHost)h.Host;
        var target = new FileSystemBackupTarget(host.Directory) { AccessWait = TimeSpan.FromMilliseconds(100) };
        var file = host.Directory.CombineFile($"{h.Chain.Address}/{h.Chain.KeyOf("keep", "$main.txt")}", PathFormat.Universal, PathOptions.None);

        using (new FileStream(file.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            for (int call = 0; call < 2; call++)
            {
                var failure = await Should.ThrowAsync<BackupTargetException>(() => TrimAsync(h, null, target));
                failure.Message.ShouldContain("$main.txt");
            }

            (await h.ReadInfoAsync()).IsBeingDeleted.ShouldBeTrue();
        }

        var result = await TrimAsync(h, null);
        ShouldBeComplete(result);
        result.IsChainRemoved.ShouldBeTrue();
        (await h.ReadAsync()).ShouldBeEmpty();
    }

    // --- Beside others ---

    [TestMethod]
    [DataRow("fake", false)]
    [DataRow("fake", true)]
    [DataRow("file system", false)]
    [DataRow("file system", true)]
    public async Task CallsAtOnce_TrimOnce_AndTheOthersSayWhy(string kind, bool isClosed)
    {
        for (int round = 0; round < 10; round++)
        {
            await using var h = NewHarness(kind);
            await ArrangeAsync(h);

            if (isClosed)
                await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(4, _now.AddDays(-100)) });

            var calls = Enumerable.Range(0, 4).Select(_ => TrimAsync(h, null)).ToList();
            var results = new List<BackupChainTrimResult>();

            foreach (var call in calls)
            {
                try
                {
                    results.Add(await call);
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld || (isClosed && ex.Kind is BackupTargetErrorKind.NotFound))
                {
                }
            }

            results.ForEach(ShouldBeComplete);
            results.Count(r => r.IsChainRemoved).ShouldBe(isClosed ? 1 : 0);
            results.Sum(r => r.TrimmedRuns).ShouldBe(isClosed ? 0 : 4);
            results.Sum(r => r.DeletedFiles).ShouldBe(isClosed ? 0 : 2);
            (await h.ShowAsync()).ShouldBe(isClosed ? (string.Empty, string.Empty) : ("keep z", string.Empty));
        }
    }

    // A chain that a repository backs up to: the call is refused while a backup works on it or trims it between two, and the backups go on after it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChainOfALiveRepository_IsTrimmedBetweenItsBackups(bool isFileSystem)
    {
        var owners = new RepoOwnerTestHarness();
        await using var host = isFileSystem ? new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout } : null;
        var target = host?.GetTarget() ?? new FakeBackupTarget(0);
        var provider = BackupTargetProvider.Create((_, _) => new(target));
        await using var repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero), o => o.UseBackupServices(provider));
        await repo.EnsureCreatedAsync(Token);
        await repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: Token);
        var kept = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        var validation = new ReferenceTimeValidation(owners.Time);
        long trimmedRuns = 0;
        long deletedFiles = 0;

        for (int round = 0; round < 6; round++)
        {
            var file = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
            await RunAsync();

            await using (var transaction = await repo.BeginTransactionAsync())
            {
                await transaction.DeleteAsync(file);
                await transaction.CommitWithoutDatabaseAsync();
            }

            await RunAsync();
            owners.Time.Advance(TimeSpan.FromDays(40));

            // Once beside a backup, and once alone.
            await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
            var run = repo.RunHousekeepingAsync(Token);

            try
            {
                Count(await TrimOnceAsync());
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld)
            {
            }

            await WaitAsync((await run).SealedRun!.Value);
            Count(await TrimAloneAsync());
            BackupApplyTestHarness.GroupsOf(await BackupApplyTestHarness.ReadChainAsync(target, (await ChainAsync()).Address)).Keys.ShouldNotContain(file.Guid);
        }

        deletedFiles.ShouldBe(6);
        trimmedRuns.ShouldBeGreaterThan(6);

        var chain = await ChainAsync();
        var groups = BackupApplyTestHarness.GroupsOf(await BackupApplyTestHarness.ReadChainAsync(target, chain.Address));
        groups.Keys.ShouldContain(kept.Guid);
        groups.Count.ShouldBe(7);

        // The repository works on the chain once more to destroy what it had retained. Its directory can be deleted after that.
        await RepoOwnerTestHarness.WaitUntilAsync(() => !repo.Owner.BackupTargets.IsReclaiming);
        ShouldBeComplete(await TrimAloneAsync());

        void Count(BackupChainTrimResult result)
        {
            ShouldBeComplete(result);
            trimmedRuns += result.TrimmedRuns;
            deletedFiles += result.DeletedFiles;
        }

        async Task<BackupChainTrimResult> TrimOnceAsync()
        {
            return await FileRepoBackup.TrimCoreAsync(target, (await ChainAsync()).Address, null, validation, TimeProvider.System, Token);
        }

        // The worker of the target can hold the chain for a moment after it has said that the run is applied.
        async Task<BackupChainTrimResult> TrimAloneAsync()
        {
            for (var end = DateTime.UtcNow + RepoOwnerTestHarness.Timeout; ; await Task.Delay(10, Token))
            {
                try
                {
                    return await TrimOnceAsync();
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld && DateTime.UtcNow < end)
                {
                }
            }
        }

        async Task<BackupChainInfo> ChainAsync() => await FileRepoBackup.ListChainsAsync(target, null, Token).SingleAsync(Token);

        async Task RunAsync() => await WaitAsync((await repo.RunHousekeepingAsync(Token)).SealedRun!.Value);

        // A backup that finds the chain held is made again by the next run.
        async Task WaitAsync(long run)
        {
            var status = (await repo.WaitForTargetsAsync(run, "local", Token)).ShouldHaveSingleItem();

            for (int i = 0; i < 5 && status.AppliedThroughRun != run && status.State is BackupTargetState.Failed; i++)
            {
                owners.Time.Advance(TimeSpan.FromMinutes(20));
                await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
                run = (await repo.RunHousekeepingAsync(Token)).SealedRun!.Value;
                status = (await repo.WaitForTargetsAsync(run, "local", Token)).ShouldHaveSingleItem();
            }

            status.AppliedThroughRun.ShouldBe(run, $"{status.State} {status.Failure}");
        }
    }

    // --- The target with a lease that has a period, over a storage of the test ---

    [TestMethod]
    public async Task S3StyleTarget_IsTrimmed_AndItsClosedChainRemoved()
    {
        await using var h = NewHarness("s3");
        await ArrangeAsync(h);
        await GoByReferenceAsync(h);
        await h.Chain.SetInfoAsync(i => i with { TrimmedThrough = new BackupRunBound(2, h.Chain.Times(2).ReadTo), Bytes = i.Bytes - 12 });

        var result = await TrimAsync(h, null);
        (result.TimeNotValidated!.Reason, result.FinishedLeftovers, result.DeletedFiles).ShouldBe((BackupTimeNotValidatedReason.NoTimeSource, 2, 1));
        (await h.ShowAsync()).ShouldBe(("keep y z", "3 4"));

        result = await TrimAsync(h, new ScriptedTimeSource());
        ShouldBeComplete(result);
        (result.TrimmedRuns, result.DeletedFiles, result.TrimmedBytes).ShouldBe((2, 1, 12));
        (await h.ShowAsync()).ShouldBe(("keep z", string.Empty));

        await h.Chain.RefreshAsync();
        await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(4, _now.AddDays(-100)) });
        result = await TrimAsync(h, new ScriptedTimeSource());
        ShouldBeComplete(result);
        result.IsChainRemoved.ShouldBeTrue();
        (await Should.ThrowAsync<BackupTargetException>(() => TrimAsync(h, null))).Kind.ShouldBe(BackupTargetErrorKind.NotFound);
    }

    // --- Helpers ---

    private static BackupTrimTestHarness NewHarness(string kind) => new(BackupTrimTestHarness.NewHost(kind));

    private static BackupRunTimes TimesAt(DateTime sealedAt, bool isValidated = true) => new(
        sealedAt.AddMinutes(-2), sealedAt.AddMinutes(-1), sealedAt, isValidated ? BackupTimeValidation.ReferenceSource : null);

    private Task<BackupChainTrimResult> TrimAsync(BackupTrimTestHarness h, IReferenceTimeSource? source, BackupTarget? target = null)
    {
        return FileRepoBackup.TrimChainAsync(target ?? h.Host.GetTarget(), h.Chain.Description, source, Token);
    }

    // Four runs that have all expired, of which the second deleted x and the third y. The chain goes by the system clock.
    private static async Task ArrangeAsync(BackupTrimTestHarness h)
    {
        h.Chain.Times = run => TimesAt(_now.AddDays(-200).AddHours(run));
        await h.Chain.BaseAsync(1, ["keep", "x", "y", "z"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");
        await h.Chain.ApplyAsync(4);
    }

    private static Task GoByReferenceAsync(BackupTrimTestHarness h, TimeSpan? allowedOffset = null)
    {
        var policy = new BackupPolicy(TimeSpan.FromDays(90), "target") { AllowedClockOffset = allowedOffset ?? TimeSpan.FromMinutes(5) };
        return h.Chain.SetInfoAsync(i => i.WithPolicyValues(policy));
    }

    private static void ShouldBeComplete(BackupChainTrimResult result)
    {
        result.TimeNotValidated.ShouldBeNull();
        result.UnreadableRuns.ShouldBeEmpty();
        result.UnreadableLeftovers.ShouldBeEmpty();
        (result.RunHeldByUnfinishedBackup, result.FailedDeletions, result.FirstDeletionFailure).ShouldBe((null, 0, null));
        result.IsComplete.ShouldBeTrue();
    }
}
