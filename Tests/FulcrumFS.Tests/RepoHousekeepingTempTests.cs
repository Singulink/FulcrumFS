using FulcrumFS.Journal;

namespace FulcrumFS;

// The step of a run that clears the working directory, and the run's settings.
[PrefixTestClass]
public sealed class RepoHousekeepingTempTests
{
    [TestMethod]
    public async Task Run_ClearsTheWorkingDirectory_AndLeavesReservedEntriesAlone()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var temp = h.Layout.TempDirectory;

        // What a session start moved out of the files directory and left, a working directory of an operation that is gone, and a stray file.
        var moved = temp.CombineDirectory($"{RepoHousekeepingTestHarness.NewFileId():D} 0123456789abcdef", PathOptions.None);
        moved.Create();
        File.WriteAllText(moved.CombineFile("main.txt", PathOptions.None).PathExport, "a group on its way out");

        var stray = temp.CombineFile("stray.tmp", PathOptions.None);
        File.WriteAllText(stray.PathExport, "left by a crash");

        // The working directory of an operation of this instance that is still running.
        using var reserved = h.Owner.Temp.Reserve(RepoHousekeepingTestHarness.NewFileId());
        reserved.Path.Create();
        var work = reserved.Path.CombineFile("work.bin", PathOptions.None);
        File.WriteAllText(work.PathExport, "a pipeline is writing this");

        // In every run, whatever its cut-off, and whether or not it has anything to consume.
        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (moved.Exists, stray.Exists, work.Exists).ShouldBe((false, false, true));
        (result.HasCut, result.TempEntriesLeft, h.Owner.Temp.ReservedCount).ShouldBe((false, 0, 1));
    }

    [TestMethod]
    public async Task Run_ReportsTheEntriesOfTheWorkingDirectoryItCouldNotDelete()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var held = h.Layout.TempDirectory.CombineFile("held.tmp", PathOptions.None);
        File.WriteAllText(held.PathExport, "something has this open");

        using (held.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read))
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).TempEntriesLeft.ShouldBe(1);

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).TempEntriesLeft.ShouldBe(0);
        held.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task WorkingDirectoryThatTakesLongToClear_IsClearedInStretches_WithOwnershipConfirmedBetweenThem()
    {
        var owners = new RepoOwnerTestHarness();
        await using var owner = await owners.OpenNewOwnerAsync();

        // Each look at the clock takes 300 ms, so each stretch of a second gets through a few entries of the twenty.
        var housekeeping = new RepoHousekeeping(owner, new SteppingTimeProvider(owners.Time, TimeSpan.FromMilliseconds(300)));
        var temp = owners.Layout.TempDirectory;
        int checksWhileClearing = 0;
        bool clearing = false;

        for (int i = 0; i < 20; i++)
            temp.CombineDirectory($"{RepoHousekeepingTestHarness.NewFileId():D} {i:x16}", PathOptions.None).Create();

        housekeeping.StepHook = (step, _) => clearing = step is RepoHousekeepingStep.CheckedAndFinished;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing && clearing)
                checksWhileClearing++;
        };

        var result = await housekeeping.RunStepsAsync(RepoRunCutOff.None);

        result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed);
        result.TempEntriesLeft.ShouldBe(0);
        temp.GetChildEntries().ShouldBeEmpty();

        // More than one stretch, and a check of ownership before each but the first, which the first step's confirmation still covered or did
        // not: the instance that clears the working directory is the owner as of a second ago at most.
        checksWhileClearing.ShouldBeGreaterThanOrEqualTo(4);
    }

    [TestMethod]
    public async Task WorkingDirectoryThatIsBeingCleared_IsLeftAlone_OnceTheInstanceIsNotTheOwner()
    {
        var owners = new RepoOwnerTestHarness();
        await using var owner = await owners.OpenNewOwnerAsync();

        var housekeeping = new RepoHousekeeping(owner, new SteppingTimeProvider(owners.Time, TimeSpan.FromMilliseconds(300)));
        var temp = owners.Layout.TempDirectory;
        int checks = 0;

        for (int i = 0; i < 20; i++)
            temp.CombineDirectory($"{RepoHousekeepingTestHarness.NewFileId():D} {i:x16}", PathOptions.None).Create();

        // The volume goes away while the directory is being cleared: the third check of the clearing fails.
        housekeeping.StepHook = (step, _) =>
        {
            if (step is not RepoHousekeepingStep.CheckedAndFinished)
                return;

            owner.StepHook = probing =>
            {
                if (probing is RepoOwnerStep.Probing && ++checks is 3)
                    throw new IOException("The volume has gone.");
            };
        };

        var result = await housekeeping.RunStepsAsync(RepoRunCutOff.None);

        // What is in the working directory by then may be the next owner's, whose entries only that owner has reserved.
        (result.Outcome, result.HasCut, owner.IsLockHeld).ShouldBe((RepoRunStepsOutcome.OwnershipLost, false, false));
        temp.GetChildEntries().Count().ShouldBeInRange(1, 19);
    }

    [TestMethod]
    public async Task WorkingDirectoryWhoseEntriesCannotBeDeleted_DoesNotKeepTheRunClearingForEver()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        var owners = new RepoOwnerTestHarness();
        await using var owner = await owners.OpenNewOwnerAsync();

        var housekeeping = new RepoHousekeeping(owner, new SteppingTimeProvider(owners.Time, TimeSpan.FromMilliseconds(300)));
        var temp = owners.Layout.TempDirectory;
        var held = new List<FileStream>();

        try
        {
            // More entries that cannot be deleted than one stretch gets through: each stretch meets the same ones first.
            for (int i = 0; i < 12; i++)
            {
                var file = temp.CombineFile($"held{i:d2}.tmp", PathOptions.None);
                File.WriteAllText(file.PathExport, "something has this open");
                held.Add(file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read));
            }

            var result = await housekeeping.RunStepsAsync(RepoRunCutOff.None).AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

            result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed);
            result.TempEntriesLeft.ShouldBe(12);
        }
        finally
        {
            held.ForEach(stream => stream.Dispose());
        }
    }

    [TestMethod]
    public void Options_OutOfRange_AreRefused()
    {
        new RepoHousekeepingOptions().Validate();
        new RepoHousekeepingOptions { OwnershipRecheckInterval = TimeSpan.Zero, FileLockWait = TimeSpan.Zero, CarriedLineBufferSize = 1 }.Validate();

        Should.Throw<ArgumentOutOfRangeException>(() => new RepoHousekeepingOptions { OwnershipRecheckInterval = TimeSpan.FromTicks(-1) }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new RepoHousekeepingOptions { FileLockWait = TimeSpan.FromSeconds(-2) }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new RepoHousekeepingOptions { FileLockWait = TimeSpan.FromDays(30) }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new RepoHousekeepingOptions { SealFileWait = TimeSpan.FromTicks(-1) }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new RepoHousekeepingOptions { CarriedLineBufferSize = 0 }.Validate());

        Should.Throw<ArgumentOutOfRangeException>(
            () => new RepoHousekeepingOptions { RecordBufferSize = JournalRecordLineReader.MinBufferSize - 1 }.Validate());
    }

    [TestMethod]
    public void Options_Defaults()
    {
        var options = new RepoHousekeepingOptions();

        // A run waits for a file's lock without a limit, and confirms ownership again once its last confirmation is a second old.
        options.OwnershipRecheckInterval.ShouldBe(TimeSpan.FromSeconds(1));
        options.FileLockWait.ShouldBe(Timeout.InfiniteTimeSpan);
        options.RecordBufferSize.ShouldBe(JournalRecordLineReader.DefaultBufferSize);
        options.CarriedLineBufferSize.ShouldBe(1024);
    }
}
