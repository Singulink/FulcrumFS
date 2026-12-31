using System.Security.AccessControl;
using System.Security.Principal;
using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// What an independent review of the listing, the closing and the read-only open of chains (slice T5) found missing, and what it found sound that had no test. A
// test whose name begins with "Finding" is of a finding that is not settled: it is ignored, and says what it waits for.
[PrefixTestClass]
public sealed class BackupChainReviewTests
{
    private static readonly DateTime _now = new(2026, 11, 13, 2, 0, 0, DateTimeKind.Utc);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- The time of a close ---

    // The chain itself says that it was written to at a later time than the clock gives, so the clock is wrong. With this time the chain has been closed for its
    // retention at once when the clock is right again, and the first trim deletes it whole. The library does not count such a time of a run either.
    [TestMethod]
    [DataRow("sealed-before")]
    [DataRow("trimmed-through")]
    [DataRow("manifest")]
    public async Task Close_WithAClockThatWasSetBack_DoesNotRecordATimeBeforeWhatTheChainKnows(string known)
    {
        var policy = new BackupPolicy(TimeSpan.FromDays(90), "target") { TimeValidation = BackupTimeValidation.SystemClock };
        var asOf = new ChangeSetReference(42, Guid.NewGuid());

        var info = new BackupChainInfoFile(Guid.NewGuid(), Guid.NewGuid(), BackupTargetContent.AllFiles, policy)
        {
            FirstRestorableRun = 3,
            AsOf = asOf,
            SealedBefore = known is "sealed-before" ? new BackupRunBound(42, _now) : null,
            TrimmedThrough = known is "trimmed-through" ? new BackupRunBound(41, _now) : null,
        };

        var chain = new BackupChainAddress(info.RepositoryId, info.ChainId);
        var target = new FakeBackupTarget(1);
        target.SetObject(chain, BackupChainLayout.ChainInfoFileKey, info.GetContent(Guid.NewGuid()));

        if (known is "manifest")
        {
            var times = new BackupRunTimes(_now.AddMinutes(-2), _now.AddMinutes(-1), _now, BackupTimeValidation.SystemClock);
            var header = new ManifestHeader(chain.ChainId, asOf, 42, new ChangeSetReference(41, Guid.NewGuid()), times);
            target.SetObject(chain, BackupChainLayout.GetManifestKey(42), RestoreTestHarness.Write(header, []));
        }

        // The clock of a machine whose battery is empty.
        var clock = new ManualTimeProvider(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        (await BackupChainClose.CloseAsync(target, chain, clock, Token)).ShouldBeTrue();

        var closing = BackupChainInfoFile.Parse(target.GetObjects(chain)[BackupChainLayout.ChainInfoFileKey]).File!.Closing.ShouldNotBeNull();

        // Without a time the first trim that has one records it, which is safe.
        closing.ShouldBe(new BackupChainClosing(42, null));
    }

    // The clock is still back when the chain is closed, and the last runs were sealed under it: the newest manifest agrees with the clock, and an older one shows
    // that both are wrong. This is what a clock comes to that was set back and that nobody has noticed.
    [TestMethod]
    [Ignore("Waits for the trim (phase 5), which compares the time of a close with the validated times of all runs. The close does not: move this there.")]
    public async Task Finding_Close_WithAClockThatWasSetBackBeforeTheLastRun_DoesNotRecordATimeBeforeWhatTheChainKnows()
    {
        var target = NewSystemClockChain(out var chain, 43);
        var wrong = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SetRunFile(target, chain, BackupChainLayout.GetManifestKey(42), 42, _now);
        SetRunFile(target, chain, BackupChainLayout.GetManifestKey(43), 43, wrong);

        (await BackupChainClose.CloseAsync(target, chain, new ManualTimeProvider(wrong.AddMinutes(15)), Token)).ShouldBeTrue();

        var closing = BackupChainInfoFile.Parse(target.GetObjects(chain)[BackupChainLayout.ChainInfoFileKey]).File!.Closing.ShouldNotBeNull();
        closing.Time.ShouldBeNull();
    }

    // "A manifest that cannot be read does not keep the chain from being closed." A service answers so for good, such as for an object that was moved to an archive
    // (Refused) or that the key may not read. Before the manifest was looked at, such a chain could be closed.
    [TestMethod]
    [DataRow(nameof(BackupTargetErrorKind.AccessDenied))]
    [DataRow(nameof(BackupTargetErrorKind.Refused))]
    [DataRow(nameof(BackupTargetErrorKind.Mismatch))]
    [DataRow(nameof(BackupTargetErrorKind.Unsupported))]
    public async Task Close_ChainWhoseNewestManifestTheTargetDoesNotGive_ClosesIt_WithoutATime(string kind)
    {
        var target = NewSystemClockChain(out var chain, 42);
        string key = BackupChainLayout.GetManifestKey(42);
        SetRunFile(target, chain, key, 42, _now);
        target.Fail(new FakeBackupFailure(FakeBackupOperation.OpenRead, Enum.Parse<BackupTargetErrorKind>(kind)) { Key = key, Times = int.MaxValue });

        (await BackupChainClose.CloseAsync(target, chain, new ManualTimeProvider(_now.AddHours(1)), Token)).ShouldBeTrue();
        BackupChainInfoFile.Parse(target.GetObjects(chain)[BackupChainLayout.ChainInfoFileKey]).File!.Closing.ShouldBe(new BackupChainClosing(42, null));
    }

    private static FakeBackupTarget NewSystemClockChain(out BackupChainAddress chain, long run)
    {
        var policy = new BackupPolicy(TimeSpan.FromDays(90), "target") { TimeValidation = BackupTimeValidation.SystemClock };

        var info = new BackupChainInfoFile(Guid.NewGuid(), Guid.NewGuid(), BackupTargetContent.AllFiles, policy)
        {
            FirstRestorableRun = 3,
            AsOf = new ChangeSetReference(run, Guid.NewGuid()),
        };

        chain = new BackupChainAddress(info.RepositoryId, info.ChainId);
        var target = new FakeBackupTarget(1);
        target.SetObject(chain, BackupChainLayout.ChainInfoFileKey, info.GetContent(Guid.NewGuid()));

        return target;
    }

    private static void SetRunFile(FakeBackupTarget target, BackupChainAddress chain, string key, long run, DateTime sealedAt)
    {
        var times = new BackupRunTimes(sealedAt.AddMinutes(-2), sealedAt.AddMinutes(-1), sealedAt, BackupTimeValidation.SystemClock);
        target.SetObject(chain, key, RestoreTestHarness.Write(new ManifestHeader(chain.ChainId, new(run, Guid.NewGuid()), run, null, times), []));
    }

    // --- An apply that did not end ---

    // The apply copies every group and puts the markers of the indeterminate ones only then. If it ends in between, the copies stay, and in a chain that is
    // closed then they stay for as long as the chain does. The plan in the chain names them.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Enumerate_AfterAnApplyThatDidNotEnd_DoesNotGiveAnUnresolvedFileAsSettled(bool isClosed)
    {
        RepoOwnerTestHarness.RequireWindows("A file can be held open so that nothing else can read it");

        await using var h = await CreateAsync(isFileSystem: true);
        h.MaxBatchGroups = 1;
        h.AccessWait = TimeSpan.FromMilliseconds(100);
        await h.MakeBaseAsync();

        var unresolved = BackupTestSupport.MakeFile(1, 1);
        var blocked = BackupTestSupport.MakeFile(2, 2);
        h.SetGroup(unresolved, RepoGroupPlace.Files, "$main.txt=perhaps");
        h.SetGroup(blocked, RepoGroupPlace.Files, "$main.txt=blocked");
        h.Seal(ChangeSetLine.Indeterminate(unresolved), ChangeSetLine.Added(blocked));

        await h.OpenOwnerAsync();
        string source = Directory.GetFiles(h.Layout.GetGroupDirectory(blocked).PathExport).Single();

        using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
            (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);

        var chain = await h.ReadChainAsync();
        BackupsOf(chain).ShouldContain("0000000002.plan");
        BackupsOf(chain).ShouldNotContain("0000000002.manifest");

        var info = await ListOneAsync(h.Target);

        if (isClosed)
        {
            await FileRepoBackup.CloseChainAsync(h.Target, info, Token);
            info = await ListOneAsync(h.Target);
            info.IsClosed.ShouldBeTrue();
        }

        await using var repo = FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)h.Target, info);
        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token);

        entries[unresolved].IsIndeterminate.ShouldBeTrue();
    }

    // --- An enumeration that the chain, or the target, goes away under ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Enumerate_WhoseChainOrTargetGoesMeanwhile_DoesNotEndAsIfItWasComplete(bool isTargetGone)
    {
        await using var chain = new FileSystemBackupTestChain();
        await FillAsync(chain, 5);
        await using var repo = await OpenAsync(chain);

        int count = 0;
        string moved = Path.TrimEndingDirectorySeparator(chain.Host.Directory.PathExport) + "-moved";

        async Task EnumerateAsync()
        {
            await foreach (var entry in repo.EnumerateFilesAsync(Token))
            {
                if (++count > 1)
                    continue;

                if (isTargetGone)
                {
                    Directory.Move(chain.Host.Directory.PathExport, moved);
                }
                else
                {
                    // What a trim makes of a closed chain that has aged out.
                    await ChangeInfoAsync(chain, i => i with { Closing = new BackupChainClosing(null, _now), IsBeingDeleted = true });
                    await using var writer = await chain.OpenWriterAsync();
                    await writer.DeleteChainAsync(Token);
                }
            }
        }

        var failure = await Record(EnumerateAsync);

        if (isTargetGone)
            Directory.Move(moved, chain.Host.Directory.PathExport);

        TestContext.WriteLine($"Given: {count} of 5. {failure?.Message}");
        failure.ShouldNotBeNull($"{count} of 5 files were given, and nothing says that the others are missing.");
    }

    // The same on a repository, whose enumeration is older than this slice: the walk takes a directory that is not there for one that was removed.
    [TestMethod]
    public async Task Enumerate_ReadOnlyRepositoryThatGoesMeanwhile_DoesNotEndAsIfItWasComplete()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        for (int i = 0; i < 5; i++)
            RepoOwnerTestHarness.CreateGroup(h.Layout, FileId.CreateSecure().Guid);

        string directory = Path.TrimEndingDirectorySeparator(h.BaseDirectory.PathExport);
        await using var repo = FileRepo.OpenReadOnly(h.BaseDirectory);
        int count = 0;

        var failure = await Record(async () =>
        {
            await foreach (var entry in repo.EnumerateFilesAsync(Token))
            {
                if (++count is 1)
                    Directory.Move(directory, directory + "-moved");
            }
        });

        Directory.Move(directory + "-moved", directory);
        failure.ShouldNotBeNull($"{count} of 5 files were given, and nothing says that the others are missing.");
    }

    // A repository that was set back, as from the image of its machine, seals another change set under a number whose apply had begun. The plan of the first is
    // discarded, and what was copied under it is held by the chain already, so the new plan does not name it. Its file is neither in the last complete backup of
    // the chain nor in anything that says so: the new change set can name it as unresolved, before its own apply has ended, or not at all.
    [TestMethod]
    [Ignore("Waits for the apply (BackupChainApply.Copy.cs), which is to put markers for the files of a plan that it can read before it replaces the plan.")]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Finding_Enumerate_FileThatWasCopiedUnderADiscardedPlan_IsNotGivenAsSettled(bool isNamedAgain)
    {
        RepoOwnerTestHarness.RequireWindows("A file can be held open so that nothing else can read it");

        await using var h = await CreateAsync(isFileSystem: true);
        h.AccessWait = TimeSpan.FromMilliseconds(100);
        await h.MakeBaseAsync();

        var file = BackupTestSupport.MakeFile(1, 1);
        var blocked = BackupTestSupport.MakeFile(2, 2);

        // What the first apply left.
        var first = new ManifestHeader(h.Address.ChainId, new(2, Guid.NewGuid()), 2, Reference(1), Times(2));

        await using (var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, Token))
        {
            await BackupApplyTestHarness.CommitAsync(writer, BackupChainLayout.GetPlanKey(2), RestoreTestHarness.Write(first, [ManifestLine.Added(2, file, 7)]));
            await FileSystemBackupTestChain.PutAsync(writer, ($"{BackupChainLayout.GetGroupKey(file)}/$main.txt", "perhaps"));
        }

        (await EnumerateAsync())[file].IsIndeterminate.ShouldBeTrue();

        h.SetGroup(blocked, RepoGroupPlace.Files, "$main.txt=blocked");
        var lines = new List<ChangeSetLine> { ChangeSetLine.Added(blocked) };

        if (isNamedAgain)
        {
            h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=perhaps");
            lines.Add(ChangeSetLine.Indeterminate(file));
        }

        h.Seal(lines);
        await h.OpenOwnerAsync();
        string source = Directory.GetFiles(h.Layout.GetGroupDirectory(blocked).PathExport).Single();

        using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
            (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);

        (await EnumerateAsync())[file].IsIndeterminate.ShouldBeTrue();

        async Task<Dictionary<Guid, RepoFileEntry>> EnumerateAsync()
        {
            await using var repo = FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)h.Target, await ListOneAsync(h.Target));
            return await FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token);
        }
    }

    // The newest run of a chain is that of its newest manifest or the one it is as of, whichever is higher, since a trim deletes manifests (the plan's 10.2). A
    // plan at or below it is a leftover whatever it holds, and nothing reads it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Enumerate_ChainWithAPlanOfTheRunThatItIsAsOf_AndNoManifestOfIt_IgnoresThePlan(bool isDamaged)
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = (await FillAsync(chain, 1)).Single();
        await ChangeInfoAsync(chain, i => i with { FirstRestorableRun = 2, AsOf = Reference(5), TrimmedThrough = new BackupRunBound(5, _now) });

        var header = new ManifestHeader(chain.Address.ChainId, Reference(5), 5, null, Times(5));
        byte[] plan = RestoreTestHarness.Write(header, [ManifestLine.Added(5, file.Guid, 4)]);

        await using (var writer = await chain.OpenWriterAsync())
            await BackupApplyTestHarness.CommitAsync(writer, BackupChainLayout.GetPlanKey(5), isDamaged ? plan[..^10] : plan);

        await using var repo = await OpenAsync(chain);
        (await FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token))[file.Guid].IsIndeterminate.ShouldBeFalse();
    }

    // The files directory goes and is back once the enumeration has found so many directories missing: after one, before it looks for the files directory, or only
    // after others that it would have taken for removed. It ends with an error or with every file.
    [TestMethod]
    [DataRow(1, false)]
    [DataRow(1, true)]
    [DataRow(3, false)]
    [DataRow(3, true)]
    public async Task Enumerate_WhoseFilesDirectoryIsBackAfterSomeWereMissing_FailsOrGivesEveryFile(int missingBefore, bool isRepository)
    {
        const int total = 20;
        await using var chain = new FileSystemBackupTestChain();
        var h = new RepoOwnerTestHarness();

        if (isRepository)
            await h.CreateRepositoryAsync();
        else
            await FillAsync(chain, 0);

        var layout = isRepository ? h.Layout : new RepoLayout(chain.Directory);

        for (int i = 0; i < total; i++)
            RepoOwnerTestHarness.CreateGroup(layout, FileId.CreateSecure().Guid);

        await using var repo = isRepository ? FileRepo.OpenReadOnly(h.BaseDirectory) : await OpenAsync(chain);
        var away = layout.BaseDirectory.CombineDirectory("files-away");
        int count = 0;
        int missing = 0;

        repo.MissingDirectoryHook = () =>
        {
            if (++missing == missingBefore)
                away.MoveTo(layout.FilesDirectory);
        };

        var failure = await Record(async () =>
        {
            await foreach (var entry in repo.EnumerateFilesAsync(Token))
            {
                if (++count is 1)
                    layout.FilesDirectory.MoveTo(away);
            }
        });

        if (missingBefore is 1)
            (failure, count, missing).ShouldBe((null, total, 1));
        else
            (failure is DirectoryNotFoundException, count, missing).ShouldBe((true, 1, 1));
    }

    // The volume goes for some milliseconds and is back before the end, where it is looked for: what was to be listed meanwhile is missing. How long the walk needs
    // is not known, so the time is made longer and longer, until the walk ends within it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Enumerate_WhoseFilesDirectoryGoesForAMoment_DoesNotEndAsIfItWasComplete(bool isRepository)
    {
        const int total = 300;
        await using var chain = new FileSystemBackupTestChain();
        var h = new RepoOwnerTestHarness();

        if (isRepository)
            await h.CreateRepositoryAsync();
        else
            await FillAsync(chain, 0);

        var layout = isRepository ? h.Layout : new RepoLayout(chain.Directory);

        for (int i = 0; i < total; i++)
            RepoOwnerTestHarness.CreateGroup(layout, FileId.CreateSecure().Guid);

        string directory = Path.TrimEndingDirectorySeparator(layout.FilesDirectory.PathExport);
        await using var repo = isRepository ? FileRepo.OpenReadOnly(h.BaseDirectory) : await OpenAsync(chain);

        for (int microseconds = 200; microseconds < 200_000; microseconds = microseconds * 5 / 4)
        {
            int count = 0;
            Task back = Task.CompletedTask;

            var failure = await Record(async () =>
            {
                await foreach (var entry in repo.EnumerateFilesAsync(Token))
                {
                    if (++count is not 1)
                        continue;

                    Directory.Move(directory, directory + "-away");
                    var gone = System.Diagnostics.Stopwatch.StartNew();

                    back = Task.Factory.StartNew(
                        () =>
                        {
                            while (gone.Elapsed.TotalMicroseconds < microseconds)
                                Thread.SpinWait(10);

                            Directory.Move(directory + "-away", directory);
                        },
                        Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
            });

            await back;
            (failure is null && count < total).ShouldBeFalse($"{count} of {total} files were given after {microseconds} µs, and nothing says so.");

            // The end came first.
            if (failure is not null && count is 1)
                break;
        }
    }

    // The directory of the markers is there in every chain, as that of the files is, and a removal of the chain that began after the check deletes both.
    [TestMethod]
    public async Task Enumerate_ChainWithoutItsDirectoryOfMarkers_DoesNotGiveEveryFileAsSettled()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = (await FillAsync(chain, 1)).Single();

        await using (var writer = await chain.OpenWriterAsync())
            await FileSystemBackupTestChain.PutAsync(writer, (BackupChainLayout.GetIndeterminateKey(file.Guid), string.Empty));

        await using var repo = await OpenAsync(chain);
        (await FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token))[file.Guid].IsIndeterminate.ShouldBeTrue();

        Directory.Delete(chain.Directory.CombineDirectory(BackupChainLayout.IndeterminateDirectoryKey).PathExport, recursive: true);
        (await Record(() => FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token))).ShouldNotBeNull();
    }

    // --- The listing ---

    // "A chain whose description cannot be read does not end the listing."
    [TestMethod]
    public async Task List_ChainThatCannotBeLookedAt_IsGivenWithTheFailure_AndTheOthersAreRead()
    {
        RepoOwnerTestHarness.RequireWindows("Access to a directory is denied by a rule");

        if (!OperatingSystem.IsWindows())
            return;

        await using var chain = new FileSystemBackupTestChain();
        await FillAsync(chain, 1);

        var other = new BackupChainAddress(chain.Address.RepositoryId, Guid.NewGuid());
        await CreateChainAsync(chain.Target, NewInfo(other));

        var directory = new DirectoryInfo(chain.Directory.PathExport);

        var rule = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.Read, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Deny);

        var security = directory.GetAccessControl();
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);

        try
        {
            var chains = await ListAsync(chain.Target);
            chains.Select(c => c.Address).ShouldBe([chain.Address, other], ignoreOrder: true);
            chains.Single(c => c.Address == chain.Address).Failure.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.AccessDenied);
        }
        finally
        {
            security.RemoveAccessRule(rule);
            directory.SetAccessControl(security);
        }
    }

    // The look at a chain takes as long as its chain.info is being replaced, as somebody has left it here, and the target goes meanwhile. That is no failure of the
    // one chain.
    [TestMethod]
    public async Task List_TargetThatGoesDuringTheLookAtAChain_Fails()
    {
        RepoOwnerTestHarness.RequireWindows("A file that somebody else has open cannot be opened without sharing it");

        await using var chain = new FileSystemBackupTestChain(accessWait: RepoOwnerTestHarness.Timeout);
        await FillAsync(chain, 1);
        File.Delete(chain.GetFile(BackupChainLayout.ChainInfoFileKey).PathExport);
        string replacing = chain.GetFile($"{BackupChainLayout.TempDirectoryKey}/replacing").PathExport;
        await File.WriteAllTextAsync(replacing, $"{BackupChainLayout.ChainInfoFileKey}\n", Token);

        string directory = Path.TrimEndingDirectorySeparator(chain.Host.Directory.PathExport);
        var listing = Task.Run(() => ListAsync(chain.Target), Token);

        // The look has begun once the listing has that file open, which it opens again and again. The directory cannot be moved while it does.
        await RepoOwnerTestHarness.WaitUntilAsync(
            () => Enumerable.Range(0, 1000).Any(_ => !Try(() => File.Open(replacing, FileMode.Open, FileAccess.Read, FileShare.None).Dispose())));
        await RepoOwnerTestHarness.WaitUntilAsync(() => Try(() => Directory.Move(directory, directory + "-moved")));

        try
        {
            await FileSystemBackupTestChain.ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => listing.WaitAsync(RepoOwnerTestHarness.Timeout, Token));
        }
        finally
        {
            Directory.Move(directory + "-moved", directory);
        }

        static bool Try(Action action)
        {
            try
            {
                action();
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    // The same on an S3-style target, whose listing asks for each chain.info: a key that has no right to one chain.
    [TestMethod]
    [Ignore("Waits for the fix round of the S3-style backup target.")]
    public async Task Finding_List_ChainThatAServiceDeniesTheLookAt_IsGivenWithTheFailure_AndTheOthersAreRead()
    {
        var service = new FakeS3Service();
        await using var host = new S3BackupTargetTestHost(service);
        var target = host.GetTarget();
        BackupChainAddress[] chains = [new(Guid.NewGuid(), Guid.NewGuid()), new(Guid.NewGuid(), Guid.NewGuid())];

        foreach (var chain in chains)
            await CreateChainAsync(target, NewInfo(chain));

        service.Fault = r => r.Key.EndsWith($"{chains[0]}/{BackupChainLayout.ChainInfoFileKey}", StringComparison.Ordinal) ? FakeS3Fault.Answer(403, "AccessDenied") : null;
        (await ListAsync(target)).Select(c => c.Address).ShouldBe(chains, ignoreOrder: true);
    }

    // The worker of a repository's target takes "no such chain" for closed, and the chain is not reported as left open. A bucket that is not there, as after a
    // mistake in the configuration, says the same.
    [TestMethod]
    [Ignore("Waits for the fix round of the S3-style backup target.")]
    public async Task Finding_WorkerClose_OnABucketThatIsNotThere_IsNotDone()
    {
        await using var h = await CreateAsync();
        await h.OpenOwnerAsync();

        var service = new FakeS3Service();
        await using var host = new S3BackupTargetTestHost(service);
        service.Fault = _ => FakeS3Fault.Answer(404, "NoSuchBucket");

        var work = new BackupTargetWork(h.Owner, h.Repo.Time);
        var request = new BackupTargetRequest(TargetId, Guid.NewGuid());

        (await Record(() => work.CloseChainAsync(host.GetTarget(), request, Guid.NewGuid(), Token))).ShouldNotBeNull();
        service.Fault = null;
    }

    // --- What is sound ---

    // What the listing gave is only used to find the chain, however old it is.
    [TestMethod]
    public async Task Close_WithAnOldDescription_OfAnotherTarget_OrOfAChainThatWasMadeAgain_GoesByWhatIsThere()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var empty = new FileSystemBackupTestChain();
        await FillAsync(chain, 1);
        var old = await ListOneAsync(chain.Target);

        // The same chain ID in another repository is another chain.
        var twin = new BackupChainAddress(Guid.NewGuid(), chain.Address.ChainId);
        await CreateChainAsync(chain.Target, NewInfo(twin));

        (await FileSystemBackupTestChain.ShouldFailAsync(
            BackupTargetErrorKind.NotFound, () => FileRepoBackup.CloseChainAsync(empty.Target, old, Token))).Message.ShouldContain(old.ChainId.ToString());

        Directory.GetFileSystemEntries(empty.Host.Directory.PathExport).ShouldBeEmpty();

        await using (var writer = await chain.OpenWriterAsync())
            await writer.DeleteChainAsync(Token);

        await FileSystemBackupTestChain.ShouldFailAsync(BackupTargetErrorKind.NotFound, () => FileRepoBackup.CloseChainAsync(chain.Target, old, Token));

        await CreateChainAsync(chain.Target, NewInfo(chain.Address) with { FirstRestorableRun = 7, AsOf = Reference(9), Bytes = 77 });
        await FileRepoBackup.CloseChainAsync(chain.Target, old, Token);

        var chains = (await ListAsync(chain.Target)).ToDictionary(c => c.Address);
        (chains[chain.Address].IsClosed, chains[chain.Address].AsOfRun, chains[chain.Address].Bytes).ShouldBe((true, 9, 77));
        chains[twin].IsClosed.ShouldBeFalse();
    }

    // What a close costs on an S3-style target for the time: the pages of one listing, and one manifest, of which no more than its beginning is read.
    [TestMethod]
    public async Task Close_OnAServiceWithManyManifests_ListsThemOnce_AndReadsTheNewestOnly()
    {
        const int count = 2500;
        var service = new FakeS3Service();
        await using var host = new S3BackupTargetTestHost(service);
        var target = host.GetTarget();
        var info = NewInfo(new(Guid.NewGuid(), Guid.NewGuid()));
        info = info.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(90), "target") { TimeValidation = BackupTimeValidation.SystemClock });
        await CreateChainAsync(target, info);

        string prefix = service.Keys.Single(k => k.EndsWith(BackupChainLayout.ChainInfoFileKey, StringComparison.Ordinal))[..^BackupChainLayout.ChainInfoFileKey.Length];
        var times = new BackupRunTimes(_now, _now, _now, BackupTimeValidation.SystemClock);

        for (int run = 1; run <= count; run++)
        {
            var header = new ManifestHeader(info.ChainId, new(run, Guid.NewGuid()), run, null, times);
            service.SetObject(prefix + BackupChainLayout.GetManifestKey(run), RestoreTestHarness.Write(header, []));
        }

        int before = service.Requests.Length;
        (await BackupChainClose.CloseAsync(target, new(info.RepositoryId, info.ChainId), new ManualTimeProvider(_now.AddHours(1)), Token)).ShouldBeTrue();
        var requests = service.Requests[before..];

        requests.Count(r => r.Operation is FakeS3Operation.List).ShouldBe(count / host.PageLength);
        requests.Where(r => r.Operation is FakeS3Operation.Get && r.Key.Contains("/backups/", StringComparison.Ordinal)).ShouldHaveSingleItem().Key
            .ShouldEndWith(BackupChainLayout.GetManifestKey(count));
        (await ListOneAsync(target)).ClosedAt.ShouldBe(new DateTimeOffset(_now.AddHours(1)));
    }

    // A bucket that is gone says NotFound, as a manifest that is gone does, and the close goes on without a time. That does no harm: its commit needs the bucket too.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Close_WhoseBucketGoesBeforeTheManifestIsRead_Fails_AndLeavesTheChainOpen(bool isBeforeTheListing)
    {
        var service = new FakeS3Service();
        await using var host = new S3BackupTargetTestHost(service);
        var target = host.GetTarget();
        var info = NewInfo(new(Guid.NewGuid(), Guid.NewGuid()));
        info = info.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(90), "target") { TimeValidation = BackupTimeValidation.SystemClock });
        await CreateChainAsync(target, info);

        string infoKey = service.Keys.Single(k => k.EndsWith(BackupChainLayout.ChainInfoFileKey, StringComparison.Ordinal));
        string manifestKey = infoKey[..^BackupChainLayout.ChainInfoFileKey.Length] + BackupChainLayout.GetManifestKey(1);
        var times = new BackupRunTimes(_now, _now, _now, BackupTimeValidation.SystemClock);
        service.SetObject(manifestKey, RestoreTestHarness.Write(new ManifestHeader(info.ChainId, new(1, Guid.NewGuid()), 1, null, times), []));
        byte[] before = service.GetContent(infoKey).ShouldNotBeNull();
        bool isGone = false;

        service.Fault = r =>
        {
            isGone |= isBeforeTheListing ? r.Operation is FakeS3Operation.List : r.Operation is FakeS3Operation.Get && r.Key == manifestKey;
            return isGone ? FakeS3Fault.Answer(404, "NoSuchBucket") : null;
        };

        var clock = new ManualTimeProvider(_now.AddHours(1));
        var chain = new BackupChainAddress(info.RepositoryId, info.ChainId);
        await FileSystemBackupTestChain.ShouldFailAsync(BackupTargetErrorKind.NotFound, () => BackupChainClose.CloseAsync(target, chain, clock, Token));

        isGone.ShouldBeTrue();
        service.Fault = null;
        service.GetContent(infoKey).ShouldBe(before);
    }

    // What a later version has written into chain.info outlives the close.
    [TestMethod]
    public async Task Close_KeepsTheLinesThatItDoesNotKnow()
    {
        await using var chain = new FileSystemBackupTestChain();
        await FillAsync(chain, 1);
        string path = chain.GetFile(BackupChainLayout.ChainInfoFileKey).PathExport;
        string content = await File.ReadAllTextAsync(path, Token);
        content = content.Replace("crc32c=", "later-key=its value\ncrc32c=", StringComparison.Ordinal);
        await File.WriteAllBytesAsync(path, BackupTestSupport.WithChecksum(content), Token);

        await FileRepoBackup.CloseChainAsync(chain.Target, await ListOneAsync(chain.Target), Token);

        string text = await File.ReadAllTextAsync(path, Token);
        text.ShouldContain("later-key=its value");
        text.ShouldContain("closed=true");
    }

    // The apply is over its check when the chain is closed, as by another node that took the lease over: it ends there, and the close stays.
    [TestMethod]
    [DataRow(nameof(FakeBackupOperation.Put))]
    [DataRow(nameof(FakeBackupOperation.Commit))]
    public async Task Apply_WhoseChainIsClosedUnderIt_DoesNotWriteOverTheClose_AndIsStoppedNext(string operation)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        var file = BackupTestSupport.MakeFile(1, 1);
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
        h.Seal(ChangeSetLine.Added(file));
        await h.OpenOwnerAsync();

        byte[] closed = ((await h.ReadInfoAsync()) with { Closing = new BackupChainClosing(1, _now) }).GetContent(Guid.NewGuid());

        h.Fake.Calling = call =>
        {
            if (call.Operation == Enum.Parse<FakeBackupOperation>(operation))
            {
                h.Fake.Calling = null;
                h.Fake.SetObject(h.Address, BackupChainLayout.ChainInfoFileKey, closed);
            }

            return Task.CompletedTask;
        };

        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        h.Fake.GetObjects(h.Address)[BackupChainLayout.ChainInfoFileKey].ShouldBe(closed);

        (await h.ShouldStopAsync()).Message.ShouldContain("is closed");
        h.Fake.GetObjects(h.Address)[BackupChainLayout.ChainInfoFileKey].ShouldBe(closed);
        h.ReadCursor().AsOf.ShouldBe(Reference(1));
    }

    private static async Task<Exception?> Record(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static BackupChainInfoFile NewInfo(BackupChainAddress chain)
    {
        return new(chain.ChainId, chain.RepositoryId, BackupTargetContent.AllFiles, new BackupPolicy(TimeSpan.FromDays(90), "target"));
    }

    private async Task CreateChainAsync(BackupTarget target, BackupChainInfoFile info)
    {
        await using var writer = await target.OpenWriterAsync(new(info.RepositoryId, info.ChainId), BackupChainOpenMode.CreateIfMissing, Token);
        var content = BackupContent.FromBytes(info.GetContent(Guid.NewGuid()));
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, content, BackupCondition.MustNotExist, Token);
    }

    // The chain with files in shards of their own.
    private async Task<FileId[]> FillAsync(FileSystemBackupTestChain chain, int count)
    {
        await CreateChainAsync(chain.Target, NewInfo(chain.Address));
        FileId[] files = [.. Enumerable.Range(1, count).Select(_ => FileId.CreateSecure())];

        await using var writer = await chain.OpenWriterAsync();
        await FileSystemBackupTestChain.PutAsync(
            writer, [.. files.Select(f => ($"{BackupChainLayout.GetGroupKey(f.Guid)}/{FileRepoPaths.MainFileName}.txt", "text"))]);

        return files;
    }

    private async Task ChangeInfoAsync(FileSystemBackupTestChain chain, Func<BackupChainInfoFile, BackupChainInfoFile> change)
    {
        await using var writer = await chain.OpenWriterAsync();
        var (file, tag) = (await BackupChainInfoReader.TryReadAsync(writer, chain.Address, Token)).ShouldNotBeNull();
        var content = BackupContent.FromBytes(change(file).GetContent(Guid.NewGuid()));
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, content, BackupCondition.MustMatch(tag), Token);
    }

    private async Task<FileRepo> OpenAsync(FileSystemBackupTestChain chain)
    {
        return FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)chain.Target, await ListOneAsync(chain.Target));
    }

    private async Task<BackupChainInfo> ListOneAsync(BackupTarget target) => (await ListAsync(target)).ShouldHaveSingleItem();

    private async Task<List<BackupChainInfo>> ListAsync(BackupTarget target)
    {
        var chains = new List<BackupChainInfo>();

        await foreach (var chain in FileRepoBackup.ListChainsAsync(target, cancellationToken: Token))
            chains.Add(chain);

        return chains;
    }
}
