using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// The backup policy at a session start (the plan's 5.5, step 7, and section 4): that it is loaded from disk, that a repository whose policy cannot be read is
// refused, what becomes of a policy lock that is not had in time, and the leftovers of targets that the policy does not name.
[PrefixTestClass]
public sealed class RepoOwnerPolicyLoadTests
{
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task SessionStart_LoadsThePolicyThatAnotherInstanceLeft_WithoutBackupServices()
    {
        var h = new RepoOwnerTestHarness();
        await using var first = await h.OpenNewOwnerAsync();
        first.BackupPolicy.ShouldBeNull();
        RepoOwnerTestHarness.FailHealthCheck(first);

        await using (var second = h.NewOwner(backupServices: new RecordingProvider().ToServices()))
            await second.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, TestContext.CancellationToken);

        await first.EnsureLockAsync(TestContext.CancellationToken);
        (first.HasBackupPolicy, first.BackupPolicy).ShouldBe((true, NewPolicy("local")));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("no directory")]
    [DataRow("malformed")]
    [DataRow("too large")]
    [DataRow("newer")]
    [DataRow("requires")]
    public async Task Open_WhosePolicyCannotBeRead_IsRefusedAtOnce_BeforeTheSessionAndTheJournalAreTouched(string problem)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        string path = h.Layout.Backup.PolicyFile.PathExport;

        switch (problem)
        {
            case "missing":
                File.Delete(path);
                break;
            case "no directory":
                Directory.Delete(h.Layout.Backup.Directory.PathExport, recursive: true);
                break;
            case "malformed":
                File.WriteAllText(path, File.ReadAllText(path).Replace("retention=", "retention=x"));
                break;
            case "too large":
                File.AppendAllText(path, new string('#', BackupKeyReader.MaxFileLength));
                break;
            case "newer":
                File.WriteAllText(path, "version=2\n");
                break;
            default:
                File.AppendAllText(path, "requires=something-new\n");
                break;
        }

        string before = RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory);

        // Thrown at once, and not after the access wait: trying again does not mend it.
        await using (var owner = h.NewOwner())
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var error = await Should.ThrowAsync<Exception>(() => owner.OpenAsync(create: false, TestContext.CancellationToken));
            watch.Elapsed.ShouldBeLessThan(RepoOwnerTestHarness.Timeout / 2);

            error.ShouldBeOfType(problem is "newer" or "requires" ? typeof(NotSupportedException) : typeof(InvalidDataException));
            error.Message.ShouldContain(h.Layout.Backup.PolicyFile.PathDisplay);
            owner.IsLockHeld.ShouldBeFalse();
        }

        RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory).ShouldBe(before);
    }

    [TestMethod]
    public async Task SessionStart_GoesByThePolicyThatItReadsOnceItsSessionIdIsWritten()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = h.NewOwner();

        // What an instance that had lost the lock without knowing it could still write before this session's ID was there.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.SessionIdWriting)
                h.AttachPolicyOnDisk(NewPolicy("local", "third"));
        };

        await owner.OpenAsync(create: false, TestContext.CancellationToken);
        owner.BackupPolicy.ShouldBe(NewPolicy("local", "third"));

        // One that cannot be read by then fails the start, which the next operation makes again.
        RepoOwnerTestHarness.FailHealthCheck(owner);

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.SessionIdWritten)
                File.Delete(h.Layout.Backup.PolicyFile.PathExport);
        };

        await Should.ThrowAsync<InvalidDataException>(() => owner.EnsureLockAsync(TestContext.CancellationToken).AsTask());
        owner.IsLockHeld.ShouldBeFalse();

        owner.StepHook = null;
        h.AttachPolicyOnDisk();
        await owner.EnsureLockAsync(TestContext.CancellationToken);
        owner.BackupPolicy.ShouldBe(RepoOwnerTestHarness.Policy);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Take_WhoseVolumeGoesAwayBeforeThePolicyIsRead_IsMadeAgain(int reading)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = h.NewOwner();
        string infoFile = h.Layout.InfoFilePath.PathExport;
        string backup = h.Layout.Backup.Directory.PathExport;
        string away = h.Root.PathExport;
        int readings = 0;
        int takes = 0;

        // The info file has been read, and neither it nor the policy is there any more when the policy is. The volume is back for the next take. The first
        // reading is the one before the session ID is written, and the second the one after.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyFileReading && ++readings == reading)
            {
                File.Move(infoFile, Path.Combine(away, "info"));
                Directory.Move(backup, Path.Combine(away, "backup"));
            }

            if (step is RepoOwnerStep.TakeStarted && ++takes is 2)
            {
                File.Move(Path.Combine(away, "info"), infoFile);
                Directory.Move(Path.Combine(away, "backup"), backup);
            }
        };

        // Within the wait of one operation, and not as a repository whose policy is missing for good.
        await owner.EnsureLockAsync(TestContext.CancellationToken);
        (takes, owner.BackupPolicy).ShouldBe((2, RepoOwnerTestHarness.Policy));
    }

    [TestMethod]
    [DataRow("policy lock")]
    [DataRow("read")]
    [DataRow("ownership check")]
    public async Task SessionStart_ThatFailsAtThePolicy_KeepsWhatTheNextOneFindsOfTheTransactionsInMemory(string failing)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = h.NewOwner(accessWait: _shortWait);
        (await owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).Status.ShouldBe(RepoLockStatus.Held);

        await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        RepoOwnerTestHarness.FailHealthCheck(owner);

        using (failing is "policy lock" ? await owner.PolicyLock.EnterReadGuardAsync(TestContext.CancellationToken) : (IDisposable?)null)
        {
            bool isIdWritten = false;

            owner.StepHook = step =>
            {
                isIdWritten |= step is RepoOwnerStep.SessionIdWritten;

                if (isIdWritten && ((failing is "read" && step is RepoOwnerStep.PolicyFileReading) ||
                    (failing is "ownership check" && step is RepoOwnerStep.Probing)))
                {
                    throw new IOException("The volume has gone.");
                }
            };

            await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync(cancellationToken: TestContext.CancellationToken));
            owner.StepHook = null;
        }

        (await owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).Status.ShouldBe(RepoLockStatus.Held);

        var start = owner.LastSessionStart.ShouldNotBeNull();
        (start.Number, start.Journal.Abandoned, start.Journal.Lost).ShouldBe((2, 2, 1));
    }

    [TestMethod]
    public async Task PolicyFileWithoutTheFlag_IsNotLookedAt()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.Layout.Backup.Directory.Create();
        File.WriteAllText(h.Layout.Backup.PolicyFile.PathExport, "not a policy");
        WriteTargetFiles(h.Layout, "local");

        await using var owner = await h.OpenNewOwnerAsync(create: false);

        // Nor are the files of targets: without a policy a session start does not go near the directory.
        owner.HasBackupPolicy.ShouldBeFalse();
        File.ReadAllText(h.Layout.Backup.PolicyFile.PathExport).ShouldBe("not a policy");
        TargetFiles(h.Layout).ShouldBe(["local"]);
    }

    [TestMethod]
    public async Task SessionStart_ThatCannotHaveThePolicyLockInTime_FailsTheTake_WhichIsMadeAgain()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        await using var owner = h.NewOwner(accessWait: _shortWait);

        using (await owner.PolicyLock.EnterReadGuardAsync(TestContext.CancellationToken))
        {
            (await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync(cancellationToken: TestContext.CancellationToken)))
                .Message.ShouldContain("kept the backup policy from being loaded");

            (owner.IsLockHeld, owner.IsTakeInProgress, owner.HasBackupPolicy, owner.SessionCount).ShouldBe((false, false, false, 0));

            // An operation waits for its own bound, and the take is made again by the next one.
            await Should.ThrowAsync<TimeoutException>(() => owner.EnsureLockAsync(TestContext.CancellationToken).AsTask());
        }

        (await owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).Status.ShouldBe(RepoLockStatus.Held);
        owner.HasBackupPolicy.ShouldBeTrue();
    }

    [TestMethod]
    public async Task SessionStart_WithoutAPolicyBeforeOrAfter_DoesNotGoNearThePolicyLock()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        await using var owner = h.NewOwner();

        using (await owner.PolicyLock.EnterReadGuardAsync(TestContext.CancellationToken))
            await owner.TakeOnceAsync(cancellationToken: TestContext.CancellationToken).WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);

        owner.IsLockHeld.ShouldBeTrue();
    }

    [TestMethod]
    public async Task SessionStart_RemovesTheFilesOfTargetsThatThePolicyDoesNotName_AfterAnOwnershipCheck()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk(NewPolicy("local", "offsite"));

        string[] kept = ["Not a target", "local", "local.base", "local.tmp", "offsite.base.tmp"];
        WriteTargetFiles(h.Layout, [.. kept, "gone", "gone.base", "gone.tmp", "gone.base.tmp"]);
        await using var owner = h.NewOwner();

        // The check made for it is the first one of the start, before that of the journal's part. It fails: nothing is removed, and the take fails.
        int probes = 0;

        owner.StepHook = step =>
        {
            step.ShouldNotBe(RepoOwnerStep.JournalSessionStarted);

            if (step is RepoOwnerStep.Probing && ++probes is 1)
                throw new IOException("The volume has gone.");
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync(cancellationToken: TestContext.CancellationToken));
        (owner.IsLockHeld, TargetFiles(h.Layout).Count).ShouldBe((false, 9));

        owner.StepHook = null;
        await owner.EnsureLockAsync(TestContext.CancellationToken);
        TargetFiles(h.Layout).ShouldBe(kept);
    }

    [TestMethod]
    public async Task SessionStart_RemovesTheCursorAndTheBaseFileOfAnotherContentKindThanThePolicyGivesTheTarget()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        var policy = new BackupPolicy(
            Month, new BackupPolicyTarget("local"), new BackupPolicyTarget("offsite") { Content = BackupTargetContent.DeletedFilesOnly })
        {
            TimeValidation = BackupTimeValidation.SystemClock,
        };

        h.AttachPolicyOnDisk(policy);
        WriteCursorAndBase(h.Layout, "local", BackupTargetContent.AllFiles);
        WriteCursorAndBase(h.Layout, "offsite", BackupTargetContent.DeletedFilesOnly);

        await (await h.OpenNewOwnerAsync(create: false)).DisposeAsync();
        TargetFiles(h.Layout).ShouldBe(["local", "local.base", "offsite", "offsite.base"]);

        // A change of the kinds that was interrupted once the policy was written. Nothing reads the temporary files, whatever is in them.
        WriteCursorAndBase(h.Layout, "local", BackupTargetContent.DeletedFilesOnly);
        WriteCursorAndBase(h.Layout, "offsite", BackupTargetContent.AllFiles);
        File.Copy(h.Layout.Backup.GetCursorFile("local").PathExport, h.Layout.Backup.GetCursorFile("local").PathExport + ".tmp");

        await (await h.OpenNewOwnerAsync(create: false)).DisposeAsync();
        TargetFiles(h.Layout).ShouldBe(["local.tmp"]);

        // Each file is looked at by itself.
        WriteCursorAndBase(h.Layout, "local", BackupTargetContent.DeletedFilesOnly);
        BackupKeyFile.Write(
            h.Layout.Backup.GetBaseFile("local"), new BackupBaseFile(Guid.NewGuid(), BackupTargetContent.AllFiles, BackupTestSupport.Reference).GetContent());

        await (await h.OpenNewOwnerAsync(create: false)).DisposeAsync();
        TargetFiles(h.Layout).ShouldBe(["local.base"]);
    }

    [TestMethod]
    [DataRow("version=1\n")]
    [DataRow("version=1\nchain=c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8\ncontent=some-files\nas-of=0000000042 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73\n")]
    [DataRow("version=2\ncontent=deleted-files-only\n")]
    public async Task SessionStart_KeepsACursorOfATargetOfThePolicyThatCannotBeRead(string content)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk(NewPolicy("local"));
        h.Layout.Backup.TargetsDirectory.Create();
        File.WriteAllText(h.Layout.Backup.GetCursorFile("local").PathExport, content);

        await using var owner = await h.OpenNewOwnerAsync(create: false);
        File.ReadAllText(h.Layout.Backup.GetCursorFile("local").PathExport).ShouldBe(content);
    }

    [TestMethod]
    public async Task SessionStart_ToleratesALeftoverThatCannotBeDeleted_AndTheNextOneRemovesIt()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        h.AttachPolicyOnDisk();
        WriteTargetFiles(h.Layout, "gone");

        using (new FileStream(h.Layout.Backup.GetCursorFile("gone").PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await using var owner = await h.OpenNewOwnerAsync(create: false);
            owner.IsLockHeld.ShouldBeTrue();
            TargetFiles(h.Layout).ShouldBe(["gone"]);
        }

        await using var next = await h.OpenNewOwnerAsync(create: false);
        TargetFiles(h.Layout).ShouldBeEmpty();
    }
}
