using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.PolicyCallTestSupport;

namespace FulcrumFS;

// The independent review of the removal of a target, the new chain and the detach (slice P9). The runs are real, and the work on the targets is scripted. Each
// test in PolicyLifecycleReviewFindings shows a finding, which is closed since.
[PrefixTestClass]
public sealed class PolicyLifecycleReviewTests
{
    private static readonly TimeSpan _delay = TimeSpan.FromDays(7);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    public static IEnumerable<object[]> DetachSteps =>
        from step in new[]
        {
            RepoOwnerStep.PolicyInfoFileWriting, RepoOwnerStep.PolicyInfoFileReady, RepoOwnerStep.DetachBegun, RepoOwnerStep.DetachCut,
            RepoOwnerStep.DetachCarryWritten, RepoOwnerStep.DetachWaitingFileMoved, RepoOwnerStep.DetachCarryMoved, RepoOwnerStep.DetachInputDeleted,
            RepoOwnerStep.DetachSequenceFileReady, RepoOwnerStep.DetachChangeSetsRemoved, RepoOwnerStep.DetachBackupRemoved, RepoOwnerStep.DetachEnded,
        }
        select new object[] { step.ToString() };

    // Another instance takes the repository at a step of the detach, finishes it if it has begun, attaches the policy again, and reports and backs up what comes.
    // The first then goes on as if nothing had happened, until a check tells it. It must take nothing from the other.
    [TestMethod]
    [DynamicData(nameof(DetachSteps))]
    public async Task Detach_ThatIsTakenOverAtAStep_AndGoesOn_TakesNothingFromTheNextPolicy(string takenOverAt)
    {
        var step = Enum.Parse<RepoOwnerStep>(takenOverAt);
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.After(_delay), "local", "offsite");
        var kept = s.Repo.CreateExistingFile();
        var reported = s.Repo.CreateExistingFile();
        var unreported = s.Repo.CreateExistingFile();
        await s.Run.CommittedAsync(deletes: reported);
        long last = (await s.CallAsync()).SealedRun.ShouldNotBeNull();
        await s.SettleAsync();
        await s.Run.CommittedAsync(deletes: unreported);

        var first = s.Owner;
        var later = s.Repo.CreateExistingFile();
        long sealedByOther = 0;
        string? before = null;
        Exception? failure = null;

        void TakeOver()
        {
            RepoOwnerTestHarness.FailHealthCheck(first);
            s.OpenOwner();
            s.Owner.EnsureLockAsync().AsTask().GetAwaiter().GetResult();
            s.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, default).GetAwaiter().GetResult();
            s.Run.CommittedAsync(deletes: later).GetAwaiter().GetResult();
            sealedByOther = s.CallAsync().GetAwaiter().GetResult().SealedRun.ShouldNotBeNull();
            s.SettleAsync().GetAwaiter().GetResult();
            before = s.Snapshot();
        }

        first.StepHook = at =>
        {
            if (at == step)
            {
                first.StepHook = null;

                try
                {
                    Task.Run(TakeOver).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }
        };

        var call = first.RemoveBackupPolicyAsync(Token);

        try
        {
            await call;
        }
        catch (IOException)
        {
        }

        failure.ShouldBeNull($"{failure}");
        before.ShouldNotBeNull();

        s.Snapshot().ShouldBe(before);
        sealedByOther.ShouldBeGreaterThan(last);
        s.Owner.BackupPolicy.ShouldBe(NewPolicy("local", "offsite"));
        s.Run.WhereIs(kept).ShouldBe("files");
        (await s.CallAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
    }

    // The same for a target that is removed and for a new chain: the other instance has begun new chains for all targets.
    [TestMethod]
    [DataRow("removal", nameof(RepoOwnerStep.PolicyFileReady))]
    [DataRow("removal", nameof(RepoOwnerStep.PolicyFileWritten))]
    [DataRow("removal", nameof(RepoOwnerStep.TargetsRemoved))]
    [DataRow("removal", nameof(RepoOwnerStep.TargetFilesRemoved))]
    [DataRow("new chain", nameof(RepoOwnerStep.PolicyChangeEntered))]
    [DataRow("new chain", nameof(RepoOwnerStep.TargetBaseFileDropped))]
    [DataRow("new chain", nameof(RepoOwnerStep.TargetCursorDropped))]
    public async Task ChangeOfATarget_ThatIsTakenOverAtAStep_AndGoesOn_TakesNothingFromTheNextOwner(string what, string takenOverAt)
    {
        var step = Enum.Parse<RepoOwnerStep>(takenOverAt);
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.Manual, "local", "offsite");
        var first = s.Owner;
        string? before = null;
        Guid? chain = null;
        Exception? failure = null;

        void TakeOver()
        {
            RepoOwnerTestHarness.FailHealthCheck(first);
            s.OpenOwner();
            s.Owner.EnsureLockAsync().AsTask().GetAwaiter().GetResult();

            if (s.Owner.BackupPolicy!.Targets.Count is 1)
                s.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, default).GetAwaiter().GetResult();
            else
                s.Owner.StartNewBackupChainAsync("offsite", default).GetAwaiter().GetResult();

            s.CallAsync().GetAwaiter().GetResult();
            s.SettleAsync().GetAwaiter().GetResult();
            chain = CursorChain(s.Layout, "offsite").ShouldNotBeNull();
            before = s.Snapshot();
        }

        first.StepHook = at =>
        {
            if (at == step)
            {
                first.StepHook = null;

                try
                {
                    Task.Run(TakeOver).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }
        };

        try
        {
            if (what is "removal")
                await first.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.RemoveTargets, Token);
            else
                await first.StartNewBackupChainAsync("offsite", Token);
        }
        catch (IOException)
        {
        }

        failure.ShouldBeNull($"{failure}");
        before.ShouldNotBeNull();
        s.Snapshot().ShouldBe(before);

        // And what the first still closes is never the chain that is in use.
        s.Work.Closings.ShouldNotContain(c => c.ChainId == chain);
    }

    // Calls about the policy and runs, made at the same time by many callers of one instance. Whatever their order is, each of them ends, the numbers of the runs only
    // go up, no file that was not deleted is touched, and at the end every deleted file goes.
    [TestMethod]
    public async Task ConcurrentCallsAndInterruptions_NeverGiveANumberTwice_AndLeaveNothing()
    {
        int histories = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_LIFECYCLE_HISTORIES"), out int count) ? count : 12;
        int firstSeed = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_LIFECYCLE_SEED"), out int given) ? given : Environment.TickCount & 0xFFFFFF;
        int seals = 0, detaches = 0, interrupted = 0;

        for (int seed = firstSeed; seed < firstSeed + histories; seed++)
        {
            var random = new Random(seed);
            var log = new List<string>();

            try
            {
                await MakeHistoryAsync(random, log);
            }
            catch (Exception ex)
            {
                throw new AssertFailedException($"The history {seed}: {ex}{Environment.NewLine}{string.Join(Environment.NewLine, log)}");
            }
        }

        TestContext.WriteLine($"{histories} histories from {firstSeed}: {seals} seals, {detaches} detaches, {interrupted} interruptions");

        async Task MakeHistoryAsync(Random random, List<string> log)
        {
            await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.After(_delay), "local", "offsite");
            var kept = new List<Guid>();
            var deleted = new List<Guid>();
            long last = 1;

            for (int i = 0; i < 30; i++)
            {
                switch (random.Next(9))
                {
                    case 0 or 1:
                        kept.Add(s.Repo.CreateExistingFile());
                        var file = s.Repo.CreateExistingFile();
                        await s.Owner.EnsureLockAsync(Token);
                        await s.Run.CommittedAsync(deletes: file);
                        deleted.Add(file);
                        log.Add($"deleted {file}");
                        break;

                    case 2 or 3:
                        NoteRun(await s.Run.Run.RunAsync(Token).WaitAsync(RepoOwnerTestHarness.Timeout, Token));
                        break;

                    case 4:
                        await s.Owner.DisposeAsync();
                        s.OpenOwner();
                        await s.Owner.EnsureLockAsync(Token);
                        log.Add("restarted");
                        break;

                    case 5:
                        var steps = DetachSteps.Select(d => Enum.Parse<RepoOwnerStep>((string)d[0])).ToList();
                        var at = steps[random.Next(steps.Count)];
                        log.Add($"interrupted at {at}");
                        InterruptAt(s.Owner, at);
                        await TryAsync(() => s.Owner.RemoveBackupPolicyAsync(Token));
                        s.Owner.StepHook = null;
                        interrupted++;
                        break;

                    case 6:
                        log.Add("attach");
                        await TryAsync(() => s.Owner.SetBackupPolicyAsync(NewPolicy(random.Next(2) is 0 ? ["local"] : ["local", "offsite"]),
                            BackupPolicyChanges.RemoveTargets, Token));
                        break;

                    case 7:
                        // All at once.
                        log.Add("together");
                        var targets = NewPolicy(random.Next(2) is 0 ? ["local"] : ["local", "offsite"]);
                        var calls = new List<Func<Task>>
                        {
                            () => s.Owner.RemoveBackupPolicyAsync(Token),
                            () => s.Owner.SetBackupPolicyAsync(targets, BackupPolicyChanges.RemoveTargets, Token),
                            () => s.Owner.StartNewBackupChainAsync("local", Token),
                            async () => NoteRun(await s.Run.Run.RunAsync(Token)),
                        };

                        await Task.WhenAll(calls.OrderBy(_ => random.Next()).Select(c => Task.Run(() => TryAsync(c)))).WaitAsync(RepoOwnerTestHarness.Timeout, Token);
                        break;

                    default:
                        s.Repo.Time.Advance(TimeSpan.FromHours(random.Next(1, 30)));
                        break;
                }

                foreach (var file in kept)
                    s.Run.WhereIs(file).ShouldBe("files");
            }

            log.Add("end");
            await s.Owner.EnsureLockAsync(Token);
            await s.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.RemoveTargets, Token);
            await s.Run.CommittedAsync(deletes: s.Repo.CreateExistingFile());
            NoteRun(await s.CallAsync());
            (await s.Owner.RemoveBackupPolicyAsync(Token)).Changed.ShouldBeTrue();
            detaches++;
            s.Layout.Backup.ChangesDirectory.Exists.ShouldBeFalse();
            new SealedChangeSets(s.Layout).InSequenceFile.ShouldNotBeNull().Run.ShouldBe(last);

            await s.CallAsync();
            s.Repo.Time.Advance(_delay + TimeSpan.FromHours(1));
            await s.CallAsync();
            deleted.Select(s.Run.WhereIs).ShouldAllBe(w => w == "gone");
            kept.Select(s.Run.WhereIs).ShouldAllBe(w => w == "files");
            Directory.EnumerateFiles(s.Layout.RetainedDirectory.PathExport, "*", SearchOption.AllDirectories).ShouldBeEmpty();

            void NoteRun(FileRepoRunResult result)
            {
                log.Add($"run: {result.Outcome}, {result.SealedRun}, {result.Failure?.Message}");

                if (result.SealedRun is { } run)
                {
                    run.ShouldBeGreaterThan(last);
                    last = run;
                    seals++;
                }
            }
        }

        static async Task TryAsync(Func<Task> call)
        {
            try
            {
                await call();
            }
            catch (Exception ex) when (ex is InterruptedException or InvalidOperationException or IOException)
            {
            }
        }
    }
}

// Each test shows a finding of the review of slice P9. The comments say what was found, and the tests what holds now.
[PrefixTestClass]
public sealed class PolicyLifecycleReviewFindings
{
    private static readonly TimeSpan _delay = TimeSpan.FromDays(7);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // A reclaim destroys nothing on the word of a change set whose number is not that of its name, or that is of another history than the cursors, and only ever takes
    // groups from the retained directory. A detach believes each that is whole, and its deletions are carried out on the files directory.
    [TestMethod]
    [DataRow("another number")]
    [DataRow("another history")]
    public async Task Detach_WithAChangeSetThatIsNotTheRepositorysOwn_DestroysNoFileThatIsInUse(string what)
    {
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.After(_delay), "local");
        var inUse = s.Repo.CreateExistingFile();
        var now = s.Run.UtcNow;
        var other = new ChangeSetReference(what is "another number" ? 7 : 2, Guid.NewGuid());
        var previous = new ChangeSetReference(1, Guid.NewGuid());

        using (var stream = File.Create(s.Layout.Backup.GetChangeSetFile(2).PathExport))
        using (var writer = new ChangeSetWriter(stream, new ChangeSetHeader(other, previous, new BackupRunTimes(now, now, now, null))))
        {
            writer.Write(ChangeSetLine.Deleted(inUse));
            writer.Complete();
        }

        await s.Owner.RemoveBackupPolicyAsync(Token);
        s.Repo.Time.Advance(_delay + TimeSpan.FromHours(1));
        await s.CallAsync();
        s.Run.WhereIs(inUse).ShouldBe("files");
    }

    // A change set that cannot be read for an I/O error, as from a bad sector or for a missing permission, is not damage to a detach. Each try cuts the journal before it
    // finds that out, so each leaves one more segment, and no run does anything else meanwhile.
    [TestMethod]
    public async Task Detach_ThatCannotReadAChangeSet_LeavesNoSegmentBehindAtEachTry()
    {
        RepoOwnerTestHarness.RequireWindows("An open file is denied");
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.After(_delay), "local");
        var file = s.Repo.CreateExistingFile();
        await s.Run.CommittedAsync(deletes: file);
        int before = s.Run.JournalFiles().Count;

        using (new FileStream(s.Layout.Backup.GetChangeSetFile(1).PathExport, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token));

            for (int i = 0; i < 10; i++)
                (await s.Run.Run.RunAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.Failed);
        }

        TestContext.WriteLine($"{before} files in the journal before, {s.Run.JournalFiles().Count} after");
        s.Run.JournalFiles().Count.ShouldBeLessThanOrEqualTo(before + 1);
    }

    // The chain of a cursor that cannot be read is known to nobody, and is not closed. The calls say that nothing was left open, and the documentation that null and an
    // empty list mean so.
    [TestMethod]
    [DataRow("new chain")]
    [DataRow("removal")]
    [DataRow("detach")]
    public async Task ChainOfACursorThatCannotBeRead_IsNotSaidToBeClosed(string what)
    {
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.Manual, "local", "offsite");
        await s.Owner.DisposeAsync();
        File.WriteAllText(s.Layout.Backup.GetCursorFile("offsite").PathExport, "nothing");
        s.OpenOwner();
        await s.Owner.EnsureLockAsync(Token);

        bool saysThatOneIsOpen = what switch
        {
            "new chain" => (await s.Owner.StartNewBackupChainAsync("offsite", Token)).Count > 0,
            "removal" => (await s.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.RemoveTargets, Token)).ChainsLeftOpen.Count > 0,
            _ => (await s.Owner.RemoveBackupPolicyAsync(Token)).ChainsLeftOpen.Count > 0,
        };

        bool isClosed = s.Work.Closings.Exists(c => c.TargetId is "offsite");
        (saysThatOneIsOpen || isClosed).ShouldBeTrue("the chain is open, and nothing says so");
    }

    // The call notes a run as due before it has closed the old chain, so the run can ask the target for its chains meanwhile. What it is told then names the old chain as
    // open, and is noted after the instance has closed it.
    [TestMethod]
    public async Task ChainThatTheInstanceHasClosedItself_IsNotNamedAsAnOpenOne()
    {
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.Manual, "local");
        var chain = CursorChain(s.Layout, "local").ShouldNotBeNull();
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isClosing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        s.Work.Closing = (_, _) =>
        {
            isClosing.TrySetResult();
            return closing.Task;
        };

        // The target has listed its chains, and its answer is on the way.
        s.Work.OpenChains = _ => [new(new BackupChainInfoFile(chain, s.Owner.RepositoryId, BackupTargetContent.AllFiles, NewPolicy("local")))];
        s.Work.HighestRun = async (_, _) =>
        {
            asked.TrySetResult();
            await answer.Task;
            return 1;
        };

        var call = s.Owner.StartNewBackupChainAsync("local", Token);
        await isClosing.Task.WaitAsync(RepoOwnerTestHarness.Timeout, Token);
        var run = s.Run.Run.RunAsync(Token);
        await asked.Task.WaitAsync(RepoOwnerTestHarness.Timeout, Token);
        closing.SetResult();
        (await call).ShouldBeEmpty();
        answer.SetResult();
        (await run).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        await s.SettleAsync();

        s.Owner.BackupTargets.GetStatuses().ShouldHaveSingleItem().OtherOpenChains.ShouldBeEmpty();
    }
}

// A repository with a policy whose targets have the first change set, which stays.
internal sealed class ReviewScene : IAsyncDisposable
{
    private readonly DeletedFileRemoval _rule;
    private readonly List<RepoOwner> _owners = [];

    private readonly TimeSpan? _accessWait;

    private ReviewScene(DeletedFileRemoval rule, TimeSpan? accessWait) => (_rule, _accessWait) = (rule, accessWait);

    public RepoOwnerTestHarness Repo { get; } = new();

    public ScriptedBackupTargetWork Work { get; } = new();

    public RecordingProvider Provider { get; } = new();

    public RepoOwner Owner => _owners[^1];

    public RepoHousekeepingTestHarness Run { get; private set; } = null!;

    public RepoLayout Layout => Repo.Layout;

    public static Task<ReviewScene> CreateAsync(DeletedFileRemoval rule, params string[] targets) => CreateAsync(rule, null, targets);

    public static async Task<ReviewScene> CreateAsync(DeletedFileRemoval rule, TimeSpan? accessWait, params string[] targets)
    {
        var s = new ReviewScene(rule, accessWait);
        await s.Repo.CreateRepositoryAsync();
        s.Repo.AttachPolicyOnDisk(NewPolicy(targets));
        s.Layout.Backup.ChangesDirectory.Create();
        s.Layout.Backup.TargetsDirectory.Create();
        s.Work.KeepEverything();
        s.OpenOwner();
        await s.Owner.EnsureLockAsync();
        (await s.CallAsync()).SealedRun.ShouldBe(1);
        await s.SettleAsync();

        return s;
    }

    public void OpenOwner()
    {
        Work.NoteNewInstance();
        _owners.Add(Repo.NewOwner(accessWait: _accessWait, removalRule: _rule, backupServices: Provider.ToServices(), backupTargetWork: Work));
        Run = RepoHousekeepingTestHarness.Over(Repo, Owner);
    }

    public async Task<FileRepoRunResult> CallAsync()
    {
        var result = await Run.Run.RunAsync().WaitAsync(RepoOwnerTestHarness.Timeout);
        result.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"{result.NotSealed} {result.Failure}");

        return result;
    }

    public Task SettleAsync()
    {
        var owner = Owner;
        return RepoOwnerTestHarness.WaitUntilAsync(
            () => !owner.BackupTargets.IsReclaiming && owner.BackupTargets.GetStatuses().All(s => s.State is BackupTargetState.UpToDate) && !owner.BackupTargets.IsReclaiming);
    }

    // Every file of the repository with its content, but for that of the lock and the session, which the owner has open for itself, and for the temporary files: an
    // instance that has lost the repository can leave one, which nothing reads.
    public string Snapshot()
    {
        string root = Repo.BaseDirectory.PathExport;
        var lines = new List<string>();

        foreach (string path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string name = Path.GetRelativePath(root, path);

            if (name.EndsWith(".tmp", StringComparison.Ordinal))
                continue;

            if (Directory.Exists(path) || path == Layout.SessionFilePath.PathExport)
            {
                lines.Add(name);
                continue;
            }

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                lines.Add($"{name}: {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))}");
            }
            catch (IOException) when (!name.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                lines.Add(name + ": in use");
            }
        }

        return string.Join('\n', lines);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var owner in _owners)
            await owner.DisposeAsync();
    }
}
