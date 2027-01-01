using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// Cases that the review of the check of a live repository and of the suggested span looked at.
[PrefixTestClass]
public sealed class RestoreSliceReviewTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // The run has reported a lost file and could not rename it, because something held it for a moment. The chain has everything, and nothing is left that would
    // make a later run cut, so the advice in the message, one more run, has to help.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Newest_LostFileWhoseRenameFailedOnce_IsRestoredAfterAnotherRun(bool isReopened)
    {
        await using var h = await CreateAsync();
        var (_, _, file) = await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        await h.ReopenAsync();
        await h.Repo.EnsureInitializedAsync(Token);

        h.Repo.Housekeeping.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.LostFileRenamingToReported)
                throw new IOException("Something holds the file.");
        };

        await h.RunAsync();
        h.Repo.Housekeeping.StepHook = null;

        if (isReopened)
            await h.ReopenAsync();

        for (int i = 0; i < 3; i++)
        {
            (await h.Repo.RunHousekeepingAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
            await h.WaitAsync();
        }

        (await h.RestoreAsync()).Files.ShouldBe([h.First, file], ignoreOrder: true);
    }

    // Something keeps a reported lost file from being renamed, and in the next instance from being read. That is no reason for a run with nothing new to report to
    // leave a target behind that lacks an earlier run.
    [TestMethod]
    public async Task Run_LostFileThatCannotBeReadAgain_DoesNotKeepATargetBehind()
    {
        await using var h = await CreateAsync();
        await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        await h.ReopenAsync();
        h.Failing = "local";
        FailAt(RepoHousekeepingStep.LostFileRenamingToReported);
        (await h.Repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBe(2);
        await h.Repo.WaitForTargetsAsync(cancellationToken: Token);

        await h.ReopenAsync();
        h.Failing = null;
        FailAt(RepoHousekeepingStep.LostFileTesting);

        for (int i = 0; i < 3; i++)
        {
            var result = await h.Repo.RunHousekeepingAsync(Token);
            await h.WaitAsync();
            TestContext.WriteLine($"{result.Outcome}, as of {(await h.ChainAsync()).AsOfRun}");
        }

        (await h.ChainAsync()).AsOfRun.ShouldBe(2);

        void FailAt(RepoHousekeepingStep where)
        {
            h.Repo.Housekeeping.StepHook = (step, _) =>
            {
                if (step == where)
                    throw new IOException("Something holds the file.");
            };
        }
    }

    // The run that starts the base has reported the deletion, and something keeps it from deleting the waiting file. The base does not get to its end, and another
    // instance goes on with it after a run that cannot open the waiting file.
    [TestMethod]
    [Ignore("A limit of the base: the deleted file stays in the new chain as a live one. It costs space and loses nothing.")]
    public async Task Newest_DeletionStillWaitingWhenABaseIsResumed_IsNotBack()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is held open without sharing its deletion cannot be deleted");
        await using var h = await CreateAsync();
        var deleted = await h.AddAsync();
        await h.RunAsync();
        await h.Repo.RemoveBackupPolicyAsync(Token);
        await h.DeleteAsync(deleted);
        await h.Repo.RunHousekeepingAsync(Token);
        await h.Repo.SetBackupPolicyAsync(BackupPolicyTestSupport.NewPolicy("local"), cancellationToken: Token);

        string waiting = Directory.EnumerateFiles(h.Repo.Owner.Layout.Journal.Directory.PathExport, "*.del", SearchOption.AllDirectories).ShouldHaveSingleItem();

        await using (new FileStream(waiting, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            h.Repo.Housekeeping.StepHook = (step, _) =>
            {
                if (step is RepoHousekeepingStep.ReportCommitted)
                    h.Failing = "local";
            };

            (await h.Repo.RunHousekeepingAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
            await h.WaitAsync();
        }

        File.Exists(waiting).ShouldBeTrue();
        await h.ReopenAsync();
        h.Failing = null;

        h.Repo.Housekeeping.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.WaitingFileOpening)
                throw new IOException("Something holds the file.");
        };

        await h.Repo.RunHousekeepingAsync(Token);
        await h.WaitAsync();
        h.Repo.Housekeeping.StepHook = null;
        await h.Repo.RunHousekeepingAsync(Token);
        await h.WaitAsync();

        var chain = (await h.ChainsAsync()).Single(c => !c.IsClosed);
        TestContext.WriteLine($"as of {chain.AsOfRun}");
        (await h.RestoreAsync(chain)).ShouldBe([h.First]);
    }

    // No database can reference a file whose transaction is not staged, and a run leaves the touch of its variant where it is for as long as that is so.
    [TestMethod]
    public async Task Newest_VariantOfAFileWhoseTransactionIsNotStaged_IsRestored()
    {
        await using var h = await CreateAsync();
        await using var adding = await h.Repo.BeginTransactionAsync();
        var file = await FileRepoTransactionTestHarness.AddAsync(adding, cancellationToken: Token);
        await h.Repo.AddVariantAsync(file, "thumb", RepoVariantsTestHarness.Data("one"), cancellationToken: Token);
        (await h.Repo.RunHousekeepingAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        await h.WaitAsync();
        (await h.RestoreAsync()).Files.ShouldBe([h.First]);
    }

    // The guide's drill gives a restore both runs of the suggestion. The newest record is damaged and the plan beside it takes its place.
    [TestMethod]
    [DataRow(nameof(BackupTestApplyStep.ManifestCommitted))]
    [DataRow(nameof(BackupTestApplyStep.PlanDeleted))]
    [DataRow(nameof(BackupTestApplyStep.Completed))]
    public async Task Suggest_NewestRecordIsDamaged_BothRunsAreAcceptedByARestore(string step)
    {
        await using var h = new RestoreWriterTestHarness(new FakeBackupTargetTestHost(new FakeBackupTarget(0), null), hasChecksums: true);
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "A y");
        await h.Chain.ApplyAsync(3, "A z", Enum.Parse<BackupTestApplyStep>(step));
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(3), [1, 2, 3]);

        var span = await FileRepoBackup.SuggestSpanAsync(h.Target, h.Chain.Description, Hour(100), TimeSpan.Zero, Token);
        await h.RestoreAsync(span.FirstRun, RestoreEnd.AtRun(span.LastRun), RestoreIdentity.Copy);
    }

    // Random chains with merged, damaged and unvalidated records, one of them perhaps ahead of chain.info. No run before the suggested one can have read later than
    // the point, and a restore accepts the suggestion whether or not it can read what the call could not.
    [TestMethod]
    public void Find_RandomChains_LeavesOutNoRunThatCanHaveReadLater_AndIsAcceptedByTheCheck()
    {
        int given = 0, refused = 0, damagedChains = 0;

        for (int seed = 0; seed < 20_000; seed++)
        {
            var random = new Random(seed);
            int runs = random.Next(2, 10);
            var headers = new List<ManifestHeader>();
            long next = 1;

            while (next <= runs)
            {
                long last = next is 1 ? 1 : Math.Min(runs, next + (random.Next(4) is 0 ? random.Next(1, 3) : 0));
                BackupTimeValidation? validatedBy = random.Next(3) is 0 ? null : BackupTimeValidation.SystemClock;

                // A clock that was not validated can say anything.
                double readTo = validatedBy is null ? random.Next(0, runs * 2) + 1 : last;
                headers.Add(Header(next, last, Times(readTo, validatedBy)));
                next = last + 1;
            }

            var damaged = headers.Where(_ => random.Next(5) is 0).Select(h => h.LastRun).ToList();
            var usable = headers.Where(h => !damaged.Contains(h.LastRun)).ToList();
            long asOf = random.Next(4) is 0 && headers.Count > 1 ? headers[^2].LastRun : runs;
            var chain = Chain(asOf);
            double point = random.Next(0, (runs * 2) + 2) / 2.0;
            var suggestion = RestoreSpanFinder.Find(chain, usable, Hour(point), TimeSpan.Zero, damaged);

            if (damaged.Count > 0)
                damagedChains++;

            if (suggestion.Span is not { } span)
            {
                refused++;
                suggestion.Problem.ShouldBe(RestoreSpanProblem.BeforeFirstRestorableRun, $"seed {seed}");
                continue;
            }

            given++;

            foreach (var header in headers.Where(h => h.LastRun > 1))
            {
                for (long run = header.FirstRun; run <= header.LastRun; run++)
                {
                    if (run < span.FirstRun)
                        ((double)run).ShouldBeLessThanOrEqualTo(point, $"seed {seed}: run {run} of {span}");
                }
            }

            foreach (var read in new[] { usable, headers })
            {
                long newest = read.Aggregate(asOf, (r, h) => Math.Max(r, h.LastRun));
                RestoreSpanCheck.Check(chain, read, span.FirstRun, newest).ShouldBe(RestoreSpanProblem.None, $"seed {seed}: {span} through {newest}");
            }
        }

        TestContext.WriteLine($"{given} given, {refused} refused, {damagedChains} with damage");
        given.ShouldBeGreaterThan(1000);
    }

    // A restore to the newest run at any moment of a history with interrupted runs, lost sessions and a policy that is away for a while. What it accepts has to
    // be everything. For a longer pass, raise the number of seeds.
    [TestMethod]
    [DataRow(1, 2)]
    public async Task Newest_AtAnyMomentOfARandomHistory_GivesEverythingOrIsRefused(int firstSeed, int seeds)
    {
        int accepted = 0, refused = 0;

        for (int seed = firstSeed; seed < firstSeed + seeds; seed++)
        {
            await using var world = new RestoreProcedureWorld(seed, isFileSystem: false, Token);
            await world.StartAsync();

            for (int step = 0; step < 40; step++)
            {
                try
                {
                    await world.WorkWithFaultsAsync();
                    var (a, r) = await world.TryRestoreNewestAsync();
                    (accepted, refused) = (accepted + a, refused + r);
                }
                catch (Exception ex)
                {
                    throw new ShouldAssertException($"seed {seed}, step {step}, {string.Join(" ", world.Log)}: {ex}", ex);
                }
            }
        }

        TestContext.WriteLine($"{accepted} accepted, {refused} refused");
        accepted.ShouldBeGreaterThan(0);
        refused.ShouldBeGreaterThan(0);
    }

    // The trim has committed chain.info before the call reads it, and deletes the record of the trimmed run after the call has listed it. The chain is whole.
    [TestMethod]
    public async Task Suggest_RecordThatATrimDeletesAfterTheListing_IsNoGap()
    {
        var target = new FakeBackupTarget(0);
        var chain = new BackupTestChain(target);
        await chain.BaseAsync(1, ["x"]);

        for (int run = 2; run <= 5; run++)
            await chain.ApplyAsync(run, $"A {run}");

        await chain.TrimAsync(2);
        await chain.TrimAsync(3, isInterrupted: true);
        bool isListed = false, isDeleted = false;

        target.Calling = async call =>
        {
            if (call.Operation is FakeBackupOperation.List)
            {
                isListed = true;
            }
            else if (isListed && !isDeleted)
            {
                isDeleted = true;
                await chain.LoseAsync(BackupChainLayout.GetManifestKey(3));
            }
        };

        var span = await FileRepoBackup.SuggestSpanAsync(target, chain.Description, Hour(100), TimeSpan.Zero, Token);
        isDeleted.ShouldBeTrue();
        (span.Refusal, span.FirstRun, span.LastRun).ShouldBe((null, 6, 5));
        span.Gaps.ShouldBeEmpty();
    }

    // The samples of the guide, which are only compiled.
    internal static async Task GuideSamplesAsync(
        FileRepoOptions options, BackupTarget target, IAbsoluteDirectoryPath newDirectory, BackupPolicy policy, CancellationToken cancellationToken)
    {
        options.Housekeeping = HousekeepingSchedule.Manual;
        await using var repo = new FileRepo(options);

        var run = await repo.RunHousekeepingAsync(cancellationToken);
        var status = (await repo.WaitForTargetsAsync(targetId: "backup-disk", cancellationToken: cancellationToken)).Single();
        Console.WriteLine($"{run.Outcome}, target: {status.State} {status.Failure}");

        var chains = await FileRepoBackup.ListChainsAsync(target, repo.RepositoryId, cancellationToken).ToListAsync(cancellationToken);

        BackupChainInfo chain = chains
            .Where(c => c.Failure is null && !c.IsClosed && c.Content is BackupTargetContent.AllFiles && c.AsOfRun is not null)
            .MaxBy(c => c.AsOfRun) ?? throw new InvalidOperationException("The target has no chain to restore from.");

        var databaseRestorePoint = new DateTimeOffset(2026, 12, 30, 14, 0, 0, TimeSpan.FromHours(-5));

        var span = await FileRepoBackup.SuggestSpanAsync(target, chain, databaseRestorePoint, margin: TimeSpan.FromHours(1), cancellationToken);

        if (span.Refusal is { } refusal)
            throw new InvalidOperationException($"This chain cannot serve the point: {refusal}.");

        var result = await FileRepoBackup.RestoreAsync(
            target, chain, span.FirstRun, RestoreEnd.Newest(repo), RestoreIdentity.Replace, newDirectory, cancellationToken);

        Console.WriteLine(result.RestoredFiles);

        await repo.SetBackupPolicyAsync(policy, cancellationToken: cancellationToken);
        await repo.RunHousekeepingAsync(cancellationToken);
        await FileRepoBackup.CloseChainAsync(target, chain, cancellationToken);
    }

    // What cannot be put right by a run does not ask for one.
    [TestMethod]
    public async Task Newest_ChainThatNoRunCanBringUpToDate_DoesNotAskForARun()
    {
        await using var h = await CreateAsync();
        var chain = await h.ChainAsync();
        await h.Repo.RemoveBackupPolicyAsync(Token);

        string message = (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(chain, h.Repo))).Message;
        TestContext.WriteLine(message);
        message.ShouldNotContain("make a housekeeping run");
        message.ShouldContain("RestoreEnd.AtRun");

        // Nor does the chain of another repository, which the run of this one never gets to.
        await using var other = await CreateAsync();
        message = (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(chain, other.Repo))).Message;
        message.ShouldNotContain("make a housekeeping run");
        message.ShouldContain("belongs to another repository");
    }

    private async Task<RestoreLiveRepositoryTests.Harness> CreateAsync()
    {
        var h = new RestoreLiveRepositoryTests.Harness(false, ["local"], Token);
        await h.StartAsync();
        return h;
    }
}
