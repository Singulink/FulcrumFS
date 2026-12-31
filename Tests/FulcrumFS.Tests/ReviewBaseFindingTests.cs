using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// What the review of the base of a chain found: the Finding tests failed before what they are about was changed.
[PrefixTestClass]
public sealed class ReviewBaseFindingTests
{
    private const string InfoKey = BackupChainLayout.ChainInfoFileKey;

    public required TestContext TestContext { get; set; }

    // A pass waited for no run until now, and WaitForTargetsAsync says that it never does. A base waits for the run that is inside its steps, so a callback of
    // that run which waits for the targets waits for itself, and nothing but the caller's token ends it.
    [TestMethod]
    public async Task Finding_WaitForTargets_FromACallbackOfARun_DoesNotWaitForeverForABaseThatWaitsForTheRun()
    {
        await using var s = await Repository.CreateAsync();
        await s.H.CommittedAsync(adds: 1);
        await s.H.LostAsync();
        var isInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;

        s.Target.Calling = async call =>
        {
            if (call.Operation is FakeBackupOperation.Put)
                await isInside.Task.WaitAsync(RepoOwnerTestHarness.Timeout);
        };

        (await s.H.Run.RunAsync()).SealedRun.ShouldBe(1);
        s.H.Time.Advance(TimeSpan.FromMinutes(31));

        s.Resolver.Inside = async (_, _) =>
        {
            isInside.TrySetResult();
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            try
            {
                await s.H.Owner.WaitForTargetsAsync(null, null, patience.Token);
            }
            catch (InvalidOperationException)
            {
                // A refusal is an answer.
            }
            catch (OperationCanceledException ex)
            {
                failure = ex;
            }
        };

        await s.H.Run.RunAsync();
        isInside.Task.IsCompleted.ShouldBeTrue("the resolver was never asked");
        failure.ShouldBeNull("the wait of the resolver was only ended by its own token");
    }

    // The first attempt wrote its last chain.info and no cursor. The chain can be restored from, and the next attempt copies into it before it puts a marker.
    [TestMethod]
    public async Task Finding_BaseThatIsMadeAgainInAChainThatCanBeRestored_DoesNotShowAnUnresolvedFileAsSettled()
    {
        await using var s = await Repository.CreateAsync();
        await s.H.CommittedAsync(adds: 1);
        s.Target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Skip = 2, IsCarriedOut = true });
        (await s.RunAndWaitAsync()).State.ShouldBe(BackupTargetState.Failed);
        var info = ParseInfo(s.ReadChain()[InfoKey]);
        (info.AsOf!.Value.Run, info.FirstRestorableRun, s.HasCursor).ShouldBe((1, 2, false));

        // Staged for as long as it takes, and never committed.
        var tx = await s.H.AttemptingAsync();

        // The second attempt ends where it is to put the first marker.
        s.Target.Calling = call => call.Operation is FakeBackupOperation.Put && call.Key!.StartsWith("indeterminate/", StringComparison.Ordinal)
            ? throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The connection is gone.")
            : Task.CompletedTask;

        (await s.RunAndWaitAsync()).State.ShouldBe(BackupTargetState.Failed);
        var chain = s.ReadChain();
        info = ParseInfo(chain[InfoKey]);
        RestoreSpanCheck.Check(info, [ManifestOf(chain, 1).Header], 2, 1).ShouldBe(RestoreSpanProblem.None);

        var results = await s.EvaluateAsync(chain, new RestoreSpan(2, 1));
        results.Where(r => r.FileGuid == tx.File).ShouldAllBe(r => r.Outcome != RestoreOutcome.Live);
    }

    // A waiting file that was carried out and could not be deleted stays on disk, and the journal reading after the walk takes its deletions for ones that no run
    // has reported. The change set of the base has them, so no later one says that the file is deleted.
    [TestMethod]
    public async Task Finding_FileWhoseDeletionTheRunOfTheBaseReported_IsNotCopied_WhenItsWaitingFileCouldNotBeDeleted()
    {
        // The deleted group has to be there for the second chain to copy it by mistake, as it is while another target still lacks the deletion.
        await using var s = await Repository.CreateAsync(isReclaimed: false);
        var kept = await s.H.CommittedAsync(adds: 1);
        var deleted = await s.H.CommittedAsync(adds: 1);
        await s.H.LostAsync(0, deleted.File);
        s.H.Time.Advance(TimeSpan.FromMinutes(31));
        s.Resolver.Answer = f => f == deleted.File ? IndeterminateResolution.Delete : IndeterminateResolution.Keep;
        bool isHeld = false;

        s.H.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.WaitingFileDeleting)
            {
                isHeld = true;
                throw new IOException("Something holds the waiting file.");
            }
        };

        // One to make the lost file, which the same run resolves or the next one.
        for (int i = 0; i < 4 && !isHeld; i++)
            await s.RunAndWaitAsync(expectUpToDate: !isHeld);

        isHeld.ShouldBeTrue("the resolution was never carried out");
        s.H.WhereIs(deleted.File).ShouldBe("retained");

        // A chain that begins after that run, with the waiting file still there.
        await s.StartNewChainAsync();
        await s.RunAndWaitAsync(expectUpToDate: true);
        await s.RunAndWaitAsync(expectUpToDate: true);
        GroupsOf(s.ReadChain()).Keys.ShouldBe([kept.File]);
    }

    // The same for a lost file whose transaction has committed late: the run that read it as that commit has reported the deletion, and could not delete the file.
    [TestMethod]
    public async Task Finding_FileWhoseDeletionTheRunOfTheBaseReported_IsNotCopied_WhenTheLostFileOfItsLateCommitCouldNotBeDeleted()
    {
        // The deleted group has to be there for the second chain to copy it by mistake, as it is while another target still lacks the deletion.
        await using var s = await Repository.CreateAsync(isReclaimed: false);
        var kept = await s.H.CommittedAsync(adds: 1);
        var deleted = await s.H.CommittedAsync(adds: 1);
        var lost = await s.H.LostAsync(0, deleted.File);
        await s.RunAndWaitAsync(expectUpToDate: true);
        s.H.LostFiles().Count.ShouldBe(1);
        await s.H.CommitLateAsync(lost);
        bool isHeld = false;

        s.H.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.LostFileDeleting)
            {
                isHeld = true;
                throw new IOException("Something holds the lost file.");
            }
        };

        await s.RunAndWaitAsync(expectUpToDate: true);
        isHeld.ShouldBeTrue();
        s.H.LostFiles().Count.ShouldBe(1);
        s.H.WhereIs(deleted.File).ShouldBe("retained");

        await s.StartNewChainAsync();
        await s.RunAndWaitAsync(expectUpToDate: true);
        await s.RunAndWaitAsync(expectUpToDate: true);
        var chain = s.ReadChain();
        GroupsOf(chain).Keys.ShouldBe([kept.File]);
        MarkersOf(chain).ShouldBeEmpty();
    }

    // The primary was set back to an image of its volume that was taken while the base was under way: the base file is that of the image, and the chain has what
    // an attempt after the image copied. A variant of the same name and length would be taken for the one that the repository has, and no touch says otherwise, so
    // the target stops: the last write of chain.info is none that the base file knows of.
    [TestMethod]
    public async Task Finding_VariantThatAnAttemptInAnotherHistoryCopied_IsNotTakenForThatOfTheRepository()
    {
        await using var h = await BackupApplyTestHarness.CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "thumb.png=A");
        h.SealBase();
        h.ClearBase(new FakeBackupTarget(1), hasBegun: true);
        var info = new BackupChainInfoFile(h.Address.ChainId, h.Address.RepositoryId, BackupTargetContent.AllFiles, Policy);
        h.Fake.SetObject(h.Address, InfoKey, info.GetContent(Guid.NewGuid()));
        h.Fake.SetObject(h.Address, $"{BackupChainLayout.GetGroupKey(file)}/$main.txt", "main"u8.ToArray());
        h.Fake.SetObject(h.Address, $"{BackupChainLayout.GetGroupKey(file)}/thumb.png", "B"u8.ToArray());
        await h.OpenOwnerAsync();
        string before = await h.DescribeChainAsync();
        (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>().Message.ShouldContain("another history");

        (await h.DescribeChainAsync()).ShouldBe(before);
        (h.HasCursor, h.HasBase).ShouldBe((false, true));
    }

    // The plan's 10.3: a base "asks the target about no group by itself". The second reading of the journal does, once for each deletion that a run which failed
    // before its seal had carried out: one request after another for each of a million files.
    [TestMethod]
    public async Task Finding_DeletionsThatAFailedRunMoved_AreNotAskedForOneByOne()
    {
        await using var s = await Repository.CreateAsync();
        var files = await s.H.CommittedAsync(adds: 30);
        await s.H.CommittedAsync(adds: 1);
        bool isDone = false;
        int lists = 0;

        s.Target.Calling = async call =>
        {
            lists += call.Operation is FakeBackupOperation.List && call.Key!.StartsWith("files/", StringComparison.Ordinal) ? 1 : 0;

            if (isDone || call is not { Operation: FakeBackupOperation.List, Key: "backups/" } || s.HasCursor)
                return;

            isDone = true;
            await s.H.CommittedAsync(0, [.. files.Added]);
            s.H.Run.StepHook = (step, _) =>
            {
                if (step is RepoHousekeepingStep.ReportCompleted)
                    throw new IOException("The run fails before its seal.");
            };

            (await s.H.Run.RunAsync()).SealedRun.ShouldBeNull();
            s.H.Run.StepHook = null;
        };

        await s.RunAndWaitAsync(expectUpToDate: true);
        GroupsOf(s.ReadChain()).Count.ShouldBe(31);

        // One for the walk and one for the bytes, and at most one more for all of these.
        lists.ShouldBeLessThanOrEqualTo(3);
    }

    // An earlier attempt has copied the groups that a failed run moves out of the way of the next one. They are asked for in the order of the listing that goes
    // with them, which is not that of their deletions, so what the chain has of them is seen, and none is copied again.
    [TestMethod]
    public async Task DeletionsThatAFailedRunMoved_WhoseGroupsAreInTheChain_AreNotCopiedAgain()
    {
        await using var s = await Repository.CreateAsync();
        var files = await s.H.CommittedAsync(adds: 30);
        s.Target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Skip = 1 });
        (await s.RunAndWaitAsync()).State.ShouldBe(BackupTargetState.Failed);
        GroupsOf(s.ReadChain()).Count.ShouldBe(30);
        bool isDone = false;
        int puts = 0;

        s.Target.Calling = async call =>
        {
            puts += call.Operation is FakeBackupOperation.Put && !s.HasCursor ? 1 : 0;

            if (isDone || call is not { Operation: FakeBackupOperation.List, Key: "backups/" } || s.HasCursor)
                return;

            isDone = true;
            await s.H.CommittedAsync(0, [.. files.Added.OrderByDescending(BackupChainLayout.GetGroupKey, StringComparer.Ordinal)]);
            s.H.Run.StepHook = (step, _) =>
            {
                if (step is RepoHousekeepingStep.ReportCompleted)
                    throw new IOException("The run fails before its seal.");
            };

            (await s.H.Run.RunAsync()).SealedRun.ShouldBeNull();
            s.H.Run.StepHook = null;
            files.Added.ShouldAllBe(f => s.H.WhereIs(f) == "retained");
        };

        await s.RunAndWaitAsync(expectUpToDate: true);
        isDone.ShouldBeTrue();
        puts.ShouldBe(0);
    }

    // The change set was moved into place and the flush of its directory failed, so the run did not count it as sealed. It is there, the next run seals above it,
    // and a pass applies it.
    [TestMethod]
    public async Task Finding_ChangeSetThatIsThereAlthoughItsSealFailed_IsBelowTheFirstRestorableRun()
    {
        await using var s = await Repository.CreateAsync();
        await s.H.CommittedAsync(adds: 1);
        RepoHousekeepingTestHarness.Tx? added = null;
        BackupChainInfoFile? complete = null;

        s.Target.Calling = async call =>
        {
            if (added is null && call is { Operation: FakeBackupOperation.List, Key: "files/" })
            {
                added = await s.H.CommittedAsync(adds: 1);
                s.H.Run.StepHook = (step, _) =>
                {
                    if (step is RepoHousekeepingStep.ChangeSetMoved)
                        throw new IOException("The directory cannot be flushed.");
                };

                (await s.H.Run.RunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.NotSealed);
                s.H.Run.StepHook = null;
                s.H.Layout.Backup.GetChangeSetFile(2).Exists.ShouldBeTrue();
            }

            if (complete is null && s.ReadChain().TryGetValue(InfoKey, out string? text) && ParseInfo(text) is { AsOf: not null } info)
                complete = info;
        };

        await s.RunAndWaitAsync();
        complete ??= ParseInfo(s.ReadChain()[InfoKey]);
        complete.FirstRestorableRun.ShouldBe(3);
    }

    // --- What holds ---

    // A deletion that a run decides from a lost file and not from a D line of a segment: the transaction has committed late, or the resolver has said so. The run
    // moves the group before the walk and fails before its seal, so nothing but the second reading of the journal knows that the chain lacks a file which the
    // database referenced at the run of the base.
    [TestMethod]
    [DataRow("committed late")]
    [DataRow("resolved")]
    public async Task DeletionOfALostTransaction_ThatAFailedRunMovedOutOfTheWay_IsInTheChain(string how)
    {
        await using var s = await Repository.CreateAsync();
        await s.H.CommittedAsync(adds: 1);
        var deleted = await s.H.CommittedAsync(adds: 1);
        var lost = await s.H.LostAsync(0, deleted.File);
        s.Resolver.Answer = _ => IndeterminateResolution.Delete;
        bool isDone = false;

        s.Target.Calling = async call =>
        {
            if (isDone || call is not { Operation: FakeBackupOperation.List, Key: "backups/" })
                return;

            isDone = true;

            if (how is "resolved")
                s.H.Time.Advance(TimeSpan.FromMinutes(31));
            else
                await s.H.CommitLateAsync(lost);

            s.H.Run.StepHook = (step, _) =>
            {
                if (step is RepoHousekeepingStep.ReportCompleted)
                    throw new IOException("The run fails before its seal.");
            };

            (await s.H.Run.RunAsync()).SealedRun.ShouldBeNull();
            s.H.Run.StepHook = null;
            s.H.WhereIs(deleted.File).ShouldBe("retained");
        };

        await s.RunAndWaitAsync(expectUpToDate: true);
        var chain = s.ReadChain();
        ParseInfo(chain[InfoKey]).FirstRestorableRun.ShouldBe(2);
        var results = await s.EvaluateAsync(chain, new RestoreSpan(2, 1));
        results.ShouldContain(r => r.FileGuid == deleted.File && r.IsInChain && r.Outcome != RestoreOutcome.LeftOut);

        // The next run reports it.
        await s.RunAndWaitAsync(expectUpToDate: true);
        chain = s.ReadChain();
        MarkersOf(chain).ShouldBeEmpty();
        (await s.EvaluateAsync(chain, new RestoreSpan(3, 2))).ShouldContain(r => r.FileGuid == deleted.File && r.Outcome == RestoreOutcome.LeftOut);
    }

    // A file that was indeterminate at the run of the base, by a transaction that is lost, and that another transaction has deleted since. A run moves its group
    // before the walk and fails before its seal, so the group is copied after the walk, and its marker has to come with it.
    [TestMethod]
    public async Task UnresolvedFile_ThatAFailedRunMovedOutOfTheWay_IsMarkedInTheChain()
    {
        await using var s = await Repository.CreateAsync();
        await s.H.CommittedAsync(adds: 1);
        var file = (await s.H.CommittedAsync(adds: 1)).File;
        s.H.WriteLost(JournalTransactionId.Create(), s.H.UtcNow, isReported: true, JournalLine.Delete(file));
        bool isDone = false;
        var before = new List<string>();

        s.Target.Calling = async call =>
        {
            if (call.Operation is FakeBackupOperation.Put && call.Key!.Contains(file.ToString(), StringComparison.Ordinal))
                before.Add(call.Key.Split('/')[0]);

            if (isDone || call is not { Operation: FakeBackupOperation.List, Key: "backups/" })
                return;

            isDone = true;
            await s.H.CommittedAsync(0, file);

            s.H.Run.StepHook = (step, _) =>
            {
                if (step is RepoHousekeepingStep.ReportCompleted)
                    throw new IOException("The run fails before its seal.");
            };

            (await s.H.Run.RunAsync()).SealedRun.ShouldBeNull();
            s.H.Run.StepHook = null;
            s.H.WhereIs(file).ShouldBe("retained");
        };

        await s.RunAndWaitAsync(expectUpToDate: true);
        isDone.ShouldBeTrue();
        before.ShouldBe(["indeterminate", "files"]);
        var results = await s.EvaluateAsync(s.ReadChain(), new RestoreSpan(2, 1));
        results.Single(r => r.FileGuid == file).Outcome.ShouldBe(RestoreOutcome.Indeterminate);
    }

    // --- The reading of the journal ---

    // The session ends while the journal is read. What was read is not used: the session start that waits for the entry can change every file of the journal.
    [TestMethod]
    public async Task JournalReading_WhoseSessionEnds_GivesNothing()
    {
        await using var s = await Repository.CreateAsync();
        await s.H.CommittedAsync(adds: 1);
        s.H.Owner.BaseJournalReadingHook = () => RepoOwnerTestHarness.FailHealthCheck(s.H.Owner);
        await Should.ThrowAsync<OperationCanceledException>(async () => await BackupBaseJournal.ReadAsync(s.H.Owner, TestContext.CancellationToken));
    }

    // What a base cannot read it does not take for nothing: the pass fails, and the chain is not as of any run.
    [TestMethod]
    [DataRow("damaged segment")]
    [DataRow("no lost directory")]
    public async Task JournalThatCannotBeRead_FailsThePass_AndTheBaseIsNotComplete(string what)
    {
        await using var s = await Repository.CreateAsync();
        await s.H.CommittedAsync(adds: 1);
        string lost = s.H.Directory.LostDirectory.PathExport;
        string segment = JournalFileName.Segment(1_000_000).GetFile(s.H.Directory.Directory).PathExport;

        s.H.Owner.BaseJournalReadingHook = () =>
        {
            switch (what)
            {
                case "damaged segment":
                    File.WriteAllText(segment, "garbage\ngarbage\n");
                    break;
                case "no lost directory" when Directory.Exists(lost):
                    Directory.Delete(lost);
                    break;
            }
        };

        var status = await s.RunAndWaitAsync();
        status.State.ShouldBe(BackupTargetState.Failed);

        if (what is "damaged segment")
            status.Failure.ShouldBeOfType<InvalidDataException>();
        else
            status.Failure.ShouldBeAssignableTo<IOException>();

        s.HasCursor.ShouldBeFalse();
        var chain = s.ReadChain();
        ParseInfo(chain[InfoKey]).AsOf.ShouldBeNull();
        GroupsOf(chain).ShouldBeEmpty();
    }

    // The base on the targets that ship, ended at each call that a writer gets, before it, after it, and with the end of the process. Whenever the chain says that
    // it can be restored from it has every group and marker, and the next pass comes to the same end as a base that nothing interrupted.
    [TestMethod]
    [DataRow("file system")]
    [DataRow("S3")]
    public async Task RealTarget_BaseThatEndsAtAnyCall_IsGoneOnWithToTheSameEnd(string kind)
    {
        await using BackupTargetTestHost host = kind is "S3"
            ? new S3BackupTargetTestHost(new FakeS3Service())
            : new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout };

        await using var h = await BackupApplyTestHarness.CreateAsync();
        var live = Arrange(h);
        h.MaxBatchGroups = 2;
        int calls = 0;
        int completeWithoutCursor = 0;
        int cases = 0;

        var target = new EndingTarget(host);
        await StartAsync();
        await h.ShouldSucceedAsync(1);
        calls = target.Calls;
        string expected = await h.DescribeChainAsync();
        MarkersOf(await h.ReadChainAsync()).ShouldBe([live[3]]);
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe(live, ignoreOrder: true);

        foreach (var how in Enum.GetValues<End>())
        {
            for (int end = 1; end <= calls; end++)
            {
                string at = $"{how} at the call {end} of {calls}";
                await h.ClearChainAsync();
                await StartAsync();
                (target.EndAt, target.How) = (end, how);
                await h.PassAsync(1);
                (target.EndAt, target.How) = (0, default);
                cases++;

                var chain = await h.ReadChainAsync();

                if (chain.TryGetValue(InfoKey, out string? text) && ParseInfo(text) is { AsOf: not null })
                {
                    completeWithoutCursor += h.HasCursor ? 0 : 1;
                    GroupsOf(chain).Keys.ShouldBe(live, ignoreOrder: true, at);
                    var results = await BackupChainRestoreTests.EvaluateAsync(h, chain, new RestoreSpan(2, 1));
                    results.ShouldAllBe(r => r.IsInChain && r.Outcome == (r.FileGuid == live[3] ? RestoreOutcome.Indeterminate : RestoreOutcome.Live), at);
                }

                await h.OpenOwnerAsync();

                // The lease of a process that ended is had by the pass that sees it unchanged after its period, and not by the first one.
                for (int i = 0; how is End.Process && i < 2 && (await h.PassAsync(1)).State is BackupTargetState.Failed; i++)
                    (host as S3BackupTargetTestHost)?.Time.Advance(TimeSpan.FromMinutes(2));

                await h.ShouldSucceedAsync(1, at);
                (await h.DescribeChainAsync()).ShouldBe(expected, at);
            }
        }

        completeWithoutCursor.ShouldBeGreaterThan(0);
        TestContext.WriteLine($"{kind}: {cases} ends, {completeWithoutCursor} of them with a complete chain and no cursor.");

        async Task StartAsync()
        {
            target.Calls = 0;
            h.ClearBase(target, hasBegun: true);
            await h.OpenOwnerAsync();
        }
    }

    private static Guid[] Arrange(BackupApplyTestHarness h)
    {
        string alias = RepoGroupEntryName.Alias("same", 0, "thumb", 0, ".png");
        Guid[] live =
        [
            h.AddToBase(0x0101, "$main.txt=one", "thumb.png=1", alias),
            h.AddToBase(0x0102, "$main.txt=two", "thumb.png=1", RepoGroupEntryName.DeleteMarker("thumb", 0), alias),
            h.AddToBase(0x0202, "$main.txt=" + new string('x', 200_000)),
            h.AddToBase(0x0303, "$main.txt=perhaps"),
        ];

        h.SetGroup(BackupTestSupport.MakeFile(0x0304, 1), RepoGroupPlace.Files, "$main.txt=stuck", "$deleted");
        h.SetGroup(BackupTestSupport.MakeFile(0x0305, 1), RepoGroupPlace.Retained, "$main.txt=gone");

        var lost = new JournalLostFileName(JournalTransactionId.Create(), RepoOwnerTestHarness.StartTime.UtcDateTime, isReported: true);
        File.WriteAllBytes(lost.GetFile(h.Layout.Journal.LostDirectory).PathExport, RepoHousekeepingTestHarness.RecordContent([JournalLine.Add(live[3])]));
        h.SealBase();

        return live;
    }

    private enum End
    {
        Before,
        After,
        Process,
    }

    // A target over one that ships, whose writer ends at a call.
    private sealed class EndingTarget(BackupTargetTestHost host) : BackupTarget
    {
        public int Calls { get; set; }

        public int EndAt { get; set; }

        public End How { get; set; }

        internal override bool TrimsItself => false;

        internal override IAsyncEnumerable<BackupChainAddress> ListChainsAsync(Guid? repositoryId, CancellationToken cancellationToken)
        {
            return host.GetTarget().ListChainsAsync(repositoryId, cancellationToken);
        }

        internal override ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken)
        {
            return host.GetTarget().OpenReaderAsync(chain, cancellationToken);
        }

        internal override async ValueTask<BackupChainWriter> OpenWriterAsync(
            BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
        {
            return new Writer(this, chain, await host.GetTarget().OpenWriterAsync(chain, mode, cancellationToken));
        }

        private sealed class Writer(EndingTarget target, BackupChainAddress chain, BackupChainWriter inner) : BackupChainWriter
        {
            public override CancellationToken LeaseLost => inner.LeaseLost;

            private async ValueTask<T> CallAsync<T>(Func<ValueTask<T>> call)
            {
                bool ends = ++target.Calls == target.EndAt;

                if (ends && target.How is End.Before)
                    throw Gone();

                if (ends && target.How is End.Process)
                {
                    await target.InterruptAsync(chain, inner);
                    throw Gone();
                }

                var result = await call();
                return ends ? throw Gone() : result;
            }

            private static BackupTargetException Gone() => new(BackupTargetErrorKind.Unreachable, "The connection is gone.");

            public override ValueTask<string> CommitAsync(
                string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
            {
                return CallAsync(() => inner.CommitAsync(key, content, condition, cancellationToken));
            }

            public override ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
            {
                return CallAsync(() => inner.TryGetInfoAsync(key, cancellationToken));
            }

            public override async IAsyncEnumerable<BackupObjectInfo> ListAsync(
                string prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await CallAsync(() => new ValueTask<bool>(true));

                await foreach (var info in inner.ListAsync(prefix, cancellationToken))
                    yield return info;
            }

            public override ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
            {
                return CallAsync(() => inner.OpenReadAsync(key, offset, cancellationToken));
            }

            public override async ValueTask PutAsync(string key, BackupContent content, CancellationToken cancellationToken)
            {
                await CallAsync(async () =>
                {
                    await inner.PutAsync(key, content, cancellationToken);
                    return true;
                });
            }

            public override async ValueTask FlushAsync(CancellationToken cancellationToken)
            {
                await CallAsync(async () =>
                {
                    await inner.FlushAsync(cancellationToken);
                    return true;
                });
            }

            public override ValueTask<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
            {
                return CallAsync(() => inner.DeleteAsync(keys, cancellationToken));
            }

            public override ValueTask DeleteChainAsync(CancellationToken cancellationToken) => inner.DeleteChainAsync(cancellationToken);

            public override ValueTask DisposeAsync() => inner.DisposeAsync();
        }

        private ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer) => host.InterruptAsync(chain, writer);
    }

    // A repository with real runs and one fake target.
    internal sealed class Repository : IAsyncDisposable
    {
        private RepoOwnerTestHarness Owners { get; } = new();

        public FakeBackupTarget Target { get; } = new(1) { Visibility = FakeBackupVisibility.AtOnce };

        public TestFileResolver Resolver { get; } = new();

        public RepoHousekeepingTestHarness H { get; private set; } = null!;

        public bool HasCursor => H.Layout.Backup.GetCursorFile(TargetId).Exists;

        private bool IsReclaimed { get; init; }

        // Unless a test says otherwise, the deleted groups that the target has are destroyed, as in an application.
        public static async Task<Repository> CreateAsync(bool isReclaimed = true)
        {
            var s = new Repository { IsReclaimed = isReclaimed };
            await s.Owners.CreateRepositoryAsync();
            s.Owners.AttachPolicyOnDisk(Policy);
            await s.OpenAsync();

            return s;
        }

        private async Task OpenAsync()
        {
            var services = new FileRepoBackupServices(BackupTargetProvider.Create((_, _) => new(Target)), null);
            H = RepoHousekeepingTestHarness.Over(Owners, Owners.NewOwner(resolver: Resolver, backupServices: services, backupChainCheck: IsReclaimed ? null : new BusyChains()));
            await H.Owner.OpenAsync(create: false);

            H.Journal.StepHook = (step, _) =>
            {
                if (step is JournalStep.StagedNoted)
                    H.Time.Advance(TimeSpan.FromSeconds(6));
            };
        }

        // As a policy change does that takes the target away and adds it again: the instance goes on, and so does what it remembers.
        public Task StartNewChainAsync()
        {
            H.Layout.Backup.GetCursorFile(TargetId).Delete();
            var file = new BackupPolicyFile(Policy);
            H.Owner.SetLoadedPolicy(null);
            H.Owner.SetLoadedPolicy(file);

            return Task.CompletedTask;
        }

        public async Task<BackupTargetStatus> RunAndWaitAsync(bool expectUpToDate = false)
        {
            await H.Run.RunAsync();

            // What a pass has brought can start a reclaim, whose look at the chain calls the target as well, and can start the next pass.
            await RepoOwnerTestHarness.WaitUntilAsync(() => IsQuiet() && !H.Owner.BackupTargets.IsReclaiming && IsQuiet(), RepoOwnerTestHarness.LongTimeout);

            if (expectUpToDate)
                Status.State.ShouldBe(BackupTargetState.UpToDate, $"{Status.Failure}");

            return Status;

            bool IsQuiet() => Status.State is not (BackupTargetState.BaseRunning or BackupTargetState.ApplyRunning);
        }

        private BackupTargetStatus Status => H.Owner.BackupTargets.GetStatuses().Single();

        public SortedDictionary<string, string> ReadChain()
        {
            var position = BackupTargetPosition.Read(H.Layout.Backup, Policy.Targets[0]);

            if ((position.Cursor?.ChainId ?? position.Base?.ChainId) is not { } chain)
                return [];

            var objects = Target.GetObjects(new(H.Owner.RepositoryId, chain));
            return new(objects.ToDictionary(o => o.Key, o => Encoding.UTF8.GetString(o.Value)), StringComparer.Ordinal);
        }

        public Task<List<RestoreFileResult>> EvaluateAsync(SortedDictionary<string, string> chain, RestoreSpan span)
        {
            return BackupChainRestoreTests.EvaluateAsync(
                ManifestOf(chain, 1).Header.ChainId, Owners.Root.CombineDirectory("review", PathOptions.None), chain, span);
        }

        public ValueTask DisposeAsync()
        {
            Target.Calling = null;
            return H.DisposeAsync();
        }
    }
}
