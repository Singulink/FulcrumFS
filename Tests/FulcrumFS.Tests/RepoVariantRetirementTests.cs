using static FulcrumFS.RepoVariantsTestHarness;

namespace FulcrumFS;

// The retirement of variants on a format version 3 repository: the touch under the file's lock before the delete markers, the variant unreadable from
// its marker on, no promotion (decision 30), and the tidy straight after the commit point in place of cleanup hints and a delete mode (decision 66).
[PrefixTestClass]
public sealed class RepoVariantRetirementTests
{
    [TestMethod]
    public async Task Retire_RemovesTheVariantAtOnce_AndLeavesItsTouchForTheNextRun()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");
        await h.RunAsync();

        (await h.RetireAsync(file, "Thumb")).ShouldBe(["thumb"]);

        h.Entries(file).ShouldBe(["$main.txt"]);
        h.ReadVariant(file, "thumb").ShouldBeNull();
        h.Touches().ShouldBe([TouchName(file, "thumb")]);

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.GroupsTidied, touched.LeftoversRemoved, touched.TouchesRemoved).ShouldBe((1, 0, 1));
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Retire_IsIdempotent_AndReturnsWhatItRetired_InOrder()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "b", Data("b"));
        await h.AddAsync(file, "a", Alias());
        await h.RunAsync();

        (await h.RetireAsync(file, "B", "missing", "a", "b")).ShouldBe(["a", "b"]);
        h.Touches().ShouldBe([TouchName(file, "a"), TouchName(file, "b")]);

        await h.RunAsync();

        (await h.RetireAsync(file, "a", "b")).ShouldBeEmpty();
        (await h.RetireAsync(file)).ShouldBeEmpty();

        // Nothing was retired, so nothing was touched.
        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldBe(["$main.txt"]);
    }

    [TestMethod]
    public async Task Dispose_OfTheOwner_WaitsForTheLockedStepOfARetirement_AndAnOperationAfterItChangesNothing()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");
        await h.RunAsync();

        Task? dispose = null;
        bool? isDisposedAtTheTouch = null;

        var gate = h.HoldAt(RepoVariantStep.RetirementFileLocked);
        h.At(RepoVariantStep.RetirementTouched, () => isDisposedAtTheTouch = dispose!.IsCompleted);

        var retire = Task.Run(() => h.RetireAsync(file, "thumb"));
        gate.WaitUntilReached();

        // The dispose gives the repository lock up only once the step has returned: nothing is written by path after the lock is free.
        dispose = h.Owner.DisposeAsync().AsTask();

        await Task.Delay(100);
        dispose.IsCompleted.ShouldBeFalse();

        gate.Open();

        (await retire.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(["thumb"]);
        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout);

        isDisposedAtTheTouch.ShouldBe(false);
        h.Entries(file).ShouldBe(["$main.txt"]);

        await Should.ThrowAsync<ObjectDisposedException>(() => h.RetireAsync(file, "thumb"));
    }

    [TestMethod]
    public async Task Operation_WhileTheFilesDirectoryCannotBeReached_Fails_AndDoesNotTakeTheFileForOneThatIsGone()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");

        // What a volume that has stopped answering looks like: every group lists as missing.
        var files = h.Layout.FilesDirectory;
        var away = files.ParentDirectory!.CombineDirectory("files-away", PathOptions.None);

        Directory.Move(files.PathExport, away.PathExport);

        (await Should.ThrowAsync<IOException>(() => h.RetireAsync(file, "thumb"))).Message.ShouldContain("cannot be reached");
        (await Should.ThrowAsync<IOException>(() => h.AddAsync(file, "small", Alias()))).Message.ShouldContain("cannot be reached");

        Directory.Move(away.PathExport, files.PathExport);

        (await h.RetireAsync(file, "thumb")).ShouldBe(["thumb"]);
    }

    [TestMethod]
    public async Task Retire_OfAVariantThatAnAliasNames_KeepsItsDataFileForTheAlias_UntilTheAliasIsRetired()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", DataWith("big", ("small", Alias())));
        await h.RunAsync();

        (await h.RetireAsync(file, "big")).ShouldBe(["big"]);

        // No promotion: the alias keeps naming the data file, which is now its backing file and nothing else's.
        h.Entries(file).ShouldBe(["$main.txt", "big.del", "big.txt", "small.big.txt.alias"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small")).ShouldBe((null, "big"));

        // The ID is not free while its data file is there, and the exception names the variant whose retirement frees it.
        var ex = await Should.ThrowAsync<RepoVariantPendingCleanupException>(() => h.AddAsync(file, "big"));
        ex.Message.ShouldContain("'small'");

        // A run leaves both, and has nothing that it could not remove.
        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.LeftoversRemoved, touched.LeftoversLeft, touched.GroupsLeftForNextRun, touched.TouchesRemoved).ShouldBe((0, 0, 0, 1));
        h.Entries(file).ShouldBe(["$main.txt", "big.del", "big.txt", "small.big.txt.alias"]);
        h.Touches().ShouldBeEmpty();

        // Retiring the alias leaves nothing of either.
        (await h.RetireAsync(file, "small")).ShouldBe(["small"]);

        h.Entries(file).ShouldBe(["$main.txt"]);
        await h.AddAsync(file, "big", Data("again"));
        h.ReadVariant(file, "big").ShouldBe("again");
    }

    [TestMethod]
    public async Task Retire_OfAnAlias_RemovesOnlyTheAlias()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", DataWith("big", ("small", Alias())));

        (await h.RetireAsync(file, "small")).ShouldBe(["small"]);

        h.Entries(file).ShouldBe(["$main.txt", "big.txt"]);
        h.ReadVariant(file, "big").ShouldBe("big");
    }

    [TestMethod]
    public async Task Retire_OfVariantsThatAreBroken_RemovesWhatIsLeftOfThem()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "dangling.gone.txt.alias");
        h.WriteEntry(file, "malformed.x.alias");
        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.$main.txt.alias");

        (await h.RetireAsync(file, "dangling", "malformed", "twice")).ShouldBe(["dangling", "malformed", "twice"]);

        h.Entries(file).ShouldBe(["$main.txt"]);
    }

    [TestMethod]
    public async Task Retire_OnAFileThatIsNotThere_IsDeleted_OrIsInTheRetainedDirectory_RetiresNothing()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var (deleted, retained) = (h.CreateFile(), h.CreateFile());

        await h.AddAsync(deleted, "thumb");
        await h.AddAsync(retained, "thumb");
        await h.RunAsync();

        h.MarkDeleted(deleted);
        h.MoveToRetained(retained);

        foreach (var file in new[] { FileId.CreateSequential(), deleted, retained })
            (await h.RetireAsync(file, "thumb")).ShouldBeEmpty();

        h.Touches().ShouldBeEmpty();
        h.Entries(deleted).ShouldContain("thumb.txt");
    }

    [TestMethod]
    public async Task Retire_OfAnIdThatATouchCannotCarry_IsRefusedBeforeAnything()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");
        await h.RunAsync();

        await Should.ThrowAsync<ArgumentException>(() => h.RetireAsync(file, "thumb", new string('a', TouchMarker.MaxVariantIdLength + 1)));
        await Should.ThrowAsync<ArgumentException>(() => h.RetireAsync(file, "not valid"));

        h.ReadVariant(file, "thumb").ShouldBe("thumb");
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Retire_WhoseLeftoverIsHeldOpen_LeavesItForTheRun_WhichWritesTheTouchOfTheGroup_UntilALaterRunRemovesIt()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");
        await h.RunAsync();

        var held = h.HoldLeftover(file, "thumb.txt");

        (await h.RetireAsync(file, "thumb")).ShouldBe(["thumb"]);
        h.ReadVariant(file, "thumb").ShouldBeNull();
        h.Entries(file).ShouldBe(["$main.txt", "thumb.del", "thumb.txt"]);

        // The run cannot remove the data file, nor so the delete marker: the group gets the touch of the group before its listed touch goes.
        var first = (await h.RunAsync()).TouchedGroups;

        (first.LeftoversRemoved, first.LeftoversLeft, first.GroupsLeftForNextRun, first.TouchesRemoved).ShouldBe((0, 1, 1, 1));
        h.Touches().ShouldBe([TouchName(file)]);

        // The next run lists the touch of the group, and keeps it while the leftover is held.
        var second = (await h.RunAsync()).TouchedGroups;

        (second.TouchesListed, second.LeftoversLeft, second.GroupsLeftForNextRun, second.TouchesRemoved).ShouldBe((1, 1, 1, 0));
        h.Touches().ShouldBe([TouchName(file)]);

        held.Dispose();

        var third = (await h.RunAsync()).TouchedGroups;

        (third.LeftoversRemoved, third.LeftoversLeft, third.GroupsLeftForNextRun, third.TouchesRemoved).ShouldBe((2, 0, 0, 1));
        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldBe(["$main.txt"]);
    }

    [TestMethod]
    public async Task Retire_WhileAnAddOfTheVariantRunsItsPipeline_WaitsForTheAdd()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        var gate = h.HoldAt(RepoVariantStep.AddPipelinesCompleted);
        var add = Task.Run(() => h.AddAsync(file, "thumb"));

        gate.WaitUntilReached();

        var retire = h.RetireAsync(file, "thumb");

        await Task.Delay(50);
        retire.IsCompleted.ShouldBeFalse();

        gate.Open();

        await add.WaitAsync(RepoOwnerTestHarness.Timeout);
        (await retire.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(["thumb"]);

        h.Entries(file).ShouldBe(["$main.txt"]);
        h.Touches().ShouldBe([TouchName(file, "thumb")]);
    }

    [TestMethod]
    public async Task Retire_OfTheDataFileThatAnAddsAliasWillName_DuringItsPipeline_KeepsTheDataFileForTheNewAlias()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        // "small" is an alias of "big". An add of an alias from "small" locks "small", and names big.txt, whose variant it does not lock.
        await h.AddAsync(file, "big", DataWith("big", ("small", Alias())));
        await h.RunAsync();

        h.At(RepoVariantStep.AddPipelinesCompleted, () => h.RetireAsync(file, "big").GetAwaiter().GetResult().ShouldBe(["big"]));

        await h.AddAsync(file, "copy", Alias(), source: "small");

        h.Entries(file).ShouldBe(["$main.txt", "big.del", "big.txt", "copy.big.txt.alias", "small.big.txt.alias"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "copy")).ShouldBe((null, "big"));

        // The data file stays until every alias that names it has been retired.
        await h.RetireAsync(file, "small");
        h.Entries(file).ShouldBe(["$main.txt", "big.del", "big.txt", "copy.big.txt.alias"]);

        await h.RetireAsync(file, "copy");
        h.Entries(file).ShouldBe(["$main.txt"]);
    }
}
