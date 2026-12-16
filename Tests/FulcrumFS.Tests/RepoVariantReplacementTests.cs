using static FulcrumFS.RepoVariantsTestHarness;

namespace FulcrumFS;

// The replacement of a variant on a format version 3 repository (the plan's 8.3, decision 174): every variant of its tree is stored at its next
// generation, whatever its slot holds, by the moves of an add, and a variant outside the tree is left as it is.
[PrefixTestClass]
public sealed class RepoVariantReplacementTests
{
    // What it stores

    [TestMethod]
    public async Task Replace_OfAVariantThatExists_StoresItsNextGeneration_RemovesTheOldOne_AndLeavesItsTouchForTheNextRun()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("first"));
        await h.RunAsync();

        var infos = await h.ReplaceAsync(file, "Thumb", Data("second"));

        infos.Select(i => (i.FileId, i.VariantId, i.Path.Name)).ShouldBe([(file, "thumb", "thumb@1.txt")]);
        h.Entries(file).ShouldBe(["$main.txt", "thumb@1.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("second");

        // The touch was written before the change, and a run is due for it, which finds nothing left to tidy.
        h.Touches().ShouldBe([TouchName(file, "thumb")]);
        (h.Owner.RunDue & RepoRunDue.LeftByOperation).ShouldBe(RepoRunDue.LeftByOperation);

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.TouchesListed, touched.GroupsTidied, touched.TouchesRemoved, touched.LeftoversRemoved).ShouldBe((1, 1, 1, 0));
        h.Touches().ShouldBeEmpty();
        h.ReadVariant(file, "thumb").ShouldBe("second");

        // Again: each replacement takes the generation after the last.
        await h.ReplaceAsync(file, "thumb", Data("third"));

        h.Entries(file).ShouldBe(["$main.txt", "thumb@2.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("third");
    }

    [TestMethod]
    public async Task Replace_OfAVariantThatNeverExisted_OrWasRetired_StoresItAsAnAddWould()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        // Nothing of it is there: generation 0.
        (await h.ReplaceAsync(file, "new", Data("new"))).ShouldHaveSingleItem().Path.Name.ShouldBe("new.txt");

        // Retired, and nothing of it is left: generation 0 again.
        await h.AddAsync(file, "gone", Data("first"));
        await h.RetireAsync(file, "gone");
        (await h.ReplaceAsync(file, "gone", Data("second"))).ShouldHaveSingleItem().Path.Name.ShouldBe("gone.txt");

        // Retired, with what its retirement left still there: the generation after the delete marker.
        await h.AddAsync(file, "thumb", Data("first"));

        using (h.HoldLeftover(file, "thumb.txt"))
        {
            await h.RetireAsync(file, "thumb");
            h.Entries(file).ShouldBe(["$main.txt", "gone.txt", "new.txt", "thumb.del", "thumb.txt"]);

            (await h.ReplaceAsync(file, "thumb", Data("second"))).ShouldHaveSingleItem().Path.Name.ShouldBe("thumb@1.txt");
            h.Entries(file).ShouldBe(["$main.txt", "gone.txt", "new.txt", "thumb.del", "thumb.txt", "thumb@1.txt"]);
        }

        (h.ReadVariant(file, "new"), h.ReadVariant(file, "gone"), h.ReadVariant(file, "thumb")).ShouldBe(("new", "second", "second"));

        (await h.RunAsync()).TouchedGroups.LeftoversRemoved.ShouldBe(2);
        h.Entries(file).ShouldBe(["$main.txt", "gone.txt", "new.txt", "thumb@1.txt"]);
    }

    [TestMethod]
    public async Task Replace_OfANestedTree_StoresEveryVariantOfIt_WhetherItExistsOrNot_AndLeavesTheVariantsOutsideIt()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", DataWith("big 1", ("small", Alias())));
        await h.RunAsync();

        // 'tiny' and 'tinier' never existed.
        var infos = await h.ReplaceAsync(file, "big", DataWith("big 2", ("small", Alias()), ("tiny", DataWith("tiny", ("tinier", Alias())))));

        infos.Select(i => (i.VariantId, i.Path.Name)).ShouldBe([("big", "big@1.txt"), ("small", "big@1.txt"), ("tiny", "tiny.txt"), ("tinier", "tiny.txt")]);
        h.Entries(file).ShouldBe(["$main.txt", "big@1.txt", "small@1.big@1.txt.alias", "tinier.tiny.txt.alias", "tiny.txt"]);
        h.Touches().ShouldBe([TouchName(file, "big"), TouchName(file, "small"), TouchName(file, "tinier"), TouchName(file, "tiny")]);

        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small"), h.ReadVariant(file, "tiny"), h.ReadVariant(file, "tinier"))
            .ShouldBe(("big 2", "big 2", "tiny", "tiny"));

        // A tree that no longer declares 'tiny' leaves it and its variant as they are, and an alias can become data of its own.
        await h.RunAsync();
        await h.ReplaceAsync(file, "big", DataWith("big 3", ("small", Data("small"))));

        h.Entries(file).ShouldBe(["$main.txt", "big@2.txt", "small@2.txt", "tinier.tiny.txt.alias", "tiny.txt"]);
        h.Touches().ShouldBe([TouchName(file, "big"), TouchName(file, "small")]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small"), h.ReadVariant(file, "tinier")).ShouldBe(("big 3", "small", "tiny"));
    }

    [TestMethod]
    public async Task Replace_LeavesTheVariantsOutsideItsTree_AndAnAliasOfTheOldGenerationKeepsItsDataFile()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("first"));
        await h.AddAsync(file, "copy", Alias(), source: "big");
        await h.AddAsync(file, "derived", new AppendingProcessor("!"u8.ToArray()).ToPipeline(), source: "big");
        await h.RunAsync();

        await h.ReplaceAsync(file, "big", Data("second"));

        // The variants that were made from the old generation are not made again, and the alias reads the old content.
        h.Entries(file).ShouldBe(["$main.txt", "big.txt", "big@1.txt", "copy.big.txt.alias", "derived.txt"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "copy"), h.ReadVariant(file, "derived")).ShouldBe(("second", "first", "first!"));
        h.Touches().ShouldBe([TouchName(file, "big")]);

        // The old data file is not a leftover while the alias names it.
        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.LeftoversRemoved, touched.LeftoversLeft).ShouldBe((0, 0));
        h.Entries(file).ShouldBe(["$main.txt", "big.txt", "big@1.txt", "copy.big.txt.alias", "derived.txt"]);

        // It goes with the alias.
        await h.RetireAsync(file, "copy");
        h.Entries(file).ShouldBe(["$main.txt", "big@1.txt", "derived.txt"]);
    }

    // Its source

    [TestMethod]
    public async Task ReplacementsInARow_KeepOnlyTheNewestGenerationAndTheOneThatAnAliasOutsideTheTreeNames()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("first"));
        await h.AddAsync(file, "outside", Alias(), source: "big");

        // Past generation 9, whose name sorts after that of generation 10.
        for (int i = 1; i <= 12; i++)
        {
            await h.ReplaceAsync(file, "big", Data($"content {i}"));

            h.Entries(file).ShouldBe(["$main.txt", "big.txt", $"big@{i}.txt", "outside.big.txt.alias"]);
            (h.ReadVariant(file, "big"), h.ReadVariant(file, "outside")).ShouldBe(($"content {i}", "first"));
        }

        // Once the alias goes, so does the old generation.
        await h.RetireAsync(file, "outside");
        h.Entries(file).ShouldBe(["$main.txt", "big@12.txt"]);
    }

    [TestMethod]
    public async Task Replace_FromASourceInItsTree_IsRefusedBeforeAnything()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var missing = FileId.CreateSequential();

        await h.AddAsync(file, "big", DataWith("big", ("small", AliasWith(("tiny", Alias())))));
        await h.RunAsync();

        string[] before = ["$main.txt", "big.txt", "small.big.txt.alias", "tiny.big.txt.alias"];

        var ex = await Should.ThrowAsync<ArgumentException>(() => h.ReplaceAsync(file, "big", Data(), source: "Big"));

        ex.ParamName.ShouldBe("sourceVariantId");
        ex.Message.ShouldBe(
            "Variant 'big' is the source of the replacement, so it cannot be in the tree that the replacement stores, which is made from it. " +
            "(Parameter 'sourceVariantId')");

        // A variant that the pipeline declares, at any depth.
        var pipeline = DataWith("big", ("small", AliasWith(("tiny", Alias()))));

        (await Should.ThrowAsync<ArgumentException>(() => h.ReplaceAsync(file, "big", pipeline, source: "small"))).ParamName.ShouldBe("sourceVariantId");
        (await Should.ThrowAsync<ArgumentException>(() => h.ReplaceAsync(file, "big", pipeline, source: "tiny"))).ParamName.ShouldBe("sourceVariantId");

        // Before anything else: a file that is not there is not looked at.
        await Should.ThrowAsync<ArgumentException>(() => h.ReplaceAsync(missing, "big", Data(), source: "big"));
        await Should.ThrowAsync<ArgumentException>(() => h.ReplaceAsync(missing, "big", pipeline, source: "tiny"));

        h.Entries(file).ShouldBe(before);
        h.Touches().ShouldBeEmpty();

        // A variant outside the tree is a source like any other, one that was made from a variant of the tree included.
        await h.ReplaceAsync(file, "big", Data("other"), source: "tiny");
        h.ReadVariant(file, "big").ShouldBe("other");
    }

    [TestMethod]
    public async Task Replace_FromAnAliasOutsideTheTree_OfAVariantInTheTree_MakesTheNewFilesFromItsDataFile_WhichANewAliasNamesAndKeeps()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("first"));
        await h.AddAsync(file, "copy", Alias(), source: "big");
        await h.RunAsync();

        // An alias names the data file that the source resolves to, at its exact generation, which is the old generation of the variant itself.
        var alias = (await h.ReplaceAsync(file, "big", Alias(), source: "copy")).ShouldHaveSingleItem();

        alias.Path.Name.ShouldBe("big.txt");
        h.Entries(file).ShouldBe(["$main.txt", "big.txt", "big@1.big.txt.alias", "copy.big.txt.alias"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "copy")).ShouldBe(("first", "first"));

        // Data of its own is made from that data file, which the alias outside the tree keeps.
        var data = (await h.ReplaceAsync(file, "big", new AppendingProcessor("!"u8.ToArray()).ToPipeline(), source: "copy")).ShouldHaveSingleItem();

        data.Path.Name.ShouldBe("big@2.txt");
        h.Entries(file).ShouldBe(["$main.txt", "big.txt", "big@2.txt", "copy.big.txt.alias"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "copy")).ShouldBe(("first!", "first"));
    }

    [TestMethod]
    public async Task Replace_WithAnIdLongerThanTheLimit_OrATreeThatNamesAVariantTwice_IsRefusedBeforeAnything()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        string tooLong = new('a', RepoVariants.MaxVariantIdLength + 1);

        (await Should.ThrowAsync<ArgumentException>(() => h.ReplaceAsync(file, tooLong))).ParamName.ShouldBe("variantId");
        (await Should.ThrowAsync<ArgumentException>(() => h.ReplaceAsync(file, "big", DataWith("big", (tooLong, Alias()))))).ParamName.ShouldBe("pipeline");
        (await Should.ThrowAsync<ArgumentException>(() => h.ReplaceAsync(file, "big", DataWith("big", ("big", Alias()))))).ParamName.ShouldBe("pipeline");

        h.Entries(file).ShouldBe(["$main.txt"]);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Replace_OnAFileThatIsNotThere_OrFromASourceThatIsNotThere_ThrowsNotFound_AndWritesNothing()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var (file, deleted, retained) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

        h.MarkDeleted(deleted);
        h.MoveToRetained(retained);

        foreach (var notThere in new[] { FileId.CreateSequential(), deleted, retained })
        {
            await Should.ThrowAsync<RepoFileNotFoundException>(() => h.ReplaceAsync(notThere, "thumb"));
            await Should.ThrowAsync<RepoFileNotFoundException>(() => h.ReplaceAsync(notThere, "thumb", source: "big"));
        }

        // A retired source does not exist.
        h.WriteEntry(file, "retired.txt", "retired");
        h.WriteEntry(file, "retired.del");

        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.ReplaceAsync(file, "thumb", source: "missing"));
        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.ReplaceAsync(file, "thumb", source: "retired"));

        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldBe(["$main.txt", "retired.del", "retired.txt"]);
    }

    [TestMethod]
    public async Task Replace_OfAVariantAtTheHighestGeneration_IsRefused_BeforeItWritesAnything()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, $"thumb@{int.MaxValue}.txt", "last");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.ReplaceAsync(file, "thumb"));

        ex.Message.ShouldContain($"File ID '{file}' variant 'thumb' has reached generation {int.MaxValue}");
        h.Entries(file).ShouldBe(["$main.txt", $"thumb@{int.MaxValue}.txt"]);
        h.Touches().ShouldBeEmpty();
        h.ReadVariant(file, "thumb").ShouldBe("last");
    }

    // What holds an old data file

    [TestMethod]
    public async Task Replace_WhoseOldDataFileCannotBeRemoved_StoresTheNewOne_AndARunRemovesTheOldOneOnceItCan()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("first"));
        await h.RunAsync();

        using (h.HoldLeftover(file, "thumb.txt"))
        {
            (await h.ReplaceAsync(file, "thumb", Data("second"))).ShouldHaveSingleItem().Path.Name.ShouldBe("thumb@1.txt");

            h.Entries(file).ShouldBe(["$main.txt", "thumb.txt", "thumb@1.txt"]);
            h.ReadVariant(file, "thumb").ShouldBe("second");

            // The run that the touch brings cannot remove it either: the group gets the touch of the group before its listed touch goes.
            var first = (await h.RunAsync()).TouchedGroups;

            (first.LeftoversRemoved, first.LeftoversLeft, first.GroupsLeftForNextRun, first.TouchesRemoved).ShouldBe((0, 1, 1, 1));
            h.Touches().ShouldBe([TouchName(file)]);
        }

        var second = (await h.RunAsync()).TouchedGroups;

        (second.LeftoversRemoved, second.LeftoversLeft, second.TouchesRemoved).ShouldBe((1, 0, 1));
        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldBe(["$main.txt", "thumb@1.txt"]);
    }

    [TestMethod]
    public async Task Replace_WhileAReaderHasTheOldDataFileOpen_LeavesTheReaderReadingTheOldContent()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        var old = (await h.AddAsync(file, "thumb", Data("first"))).ShouldHaveSingleItem().Path;

        // As the repository opens a file: sharing deletion, so that the open does not keep it from being removed.
        using var reader = new StreamReader(new FileStream(old.PathExport, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

        await h.ReplaceAsync(file, "thumb", Data("second"));

        h.ReadVariant(file, "thumb").ShouldBe("second");
        (await reader.ReadToEndAsync()).ShouldBe("first");
    }

    // Operations on one file at once

    [TestMethod]
    public async Task ReplacementsOfOneVariantAtOnce_AreMadeOneAfterTheOther_AndTheLastStands()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("first"));

        var gate = h.HoldAt(RepoVariantStep.AddPipelinesCompleted);
        var first = Task.Run(() => h.ReplaceAsync(file, "thumb", Data("second")));

        gate.WaitUntilReached();

        // The second waits for the variant's lock, where an add would time out.
        var second = Task.Run(() => h.ReplaceAsync(file, "thumb", Data("third")));

        await Task.Delay(50);
        second.IsCompleted.ShouldBeFalse();

        gate.Open();

        (await first.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem().Path.Name.ShouldBe("thumb@1.txt");
        (await second.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem().Path.Name.ShouldBe("thumb@2.txt");

        h.Entries(file).ShouldBe(["$main.txt", "thumb@2.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("third");
    }

    [TestMethod]
    public async Task Replace_CancelledWhileItWaitsForAVariantOfItsTree_ChangesNothing_AndHoldsNoLock()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("big"));
        await h.AddAsync(file, "small", Data("small"));

        var gate = h.HoldAt(RepoVariantStep.AddPipelinesCompleted);
        var holder = Task.Run(() => h.ReplaceAsync(file, "small", Data("new small")));

        gate.WaitUntilReached();

        // It has the lock of 'big' when it waits for that of 'small'.
        using var cancellation = new CancellationTokenSource();
        var waiting = Task.Run(async () =>
            await h.Variants.ReplaceAsync(file, "big", null, DataWith("new big", ("small", Data("newer small"))), cancellation.Token));

        await Task.Delay(50);
        waiting.IsCompleted.ShouldBeFalse();

        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => waiting.WaitAsync(RepoOwnerTestHarness.Timeout));

        gate.Open();
        await holder.WaitAsync(RepoOwnerTestHarness.Timeout);

        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small")).ShouldBe(("big", "new small"));

        // An add does not wait for a lock: it would time out if one were still held.
        await h.RetireAsync(file, "big", "small");
        await h.AddAsync(file, "big", DataWith("again", ("small", Alias())));
        h.ReadVariant(file, "small").ShouldBe("again");
    }

    [TestMethod]
    public async Task Replacement_AndARetirementOfTheVariantAtOnce_AreMadeOneAfterTheOther_AndTheLastStands()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("first"));

        // The retirement waits for the replacement, and then retires what the replacement stored.
        var gate = h.HoldAt(RepoVariantStep.AddPipelinesCompleted);
        var replacing = Task.Run(() => h.ReplaceAsync(file, "thumb", Data("second")));

        gate.WaitUntilReached();

        var retiring = Task.Run(() => h.RetireAsync(file, "thumb"));

        await Task.Delay(50);
        retiring.IsCompleted.ShouldBeFalse();

        gate.Open();

        await replacing.WaitAsync(RepoOwnerTestHarness.Timeout);
        (await retiring.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(["thumb"]);

        h.ReadVariant(file, "thumb").ShouldBeNull();
        h.Entries(file).ShouldBe(["$main.txt"]);

        // The replacement waits for the retirement, and then stores the variant again.
        await h.AddAsync(file, "thumb", Data("third"));

        var retirementGate = h.HoldAt(RepoVariantStep.RetirementTouched);
        var retiringAgain = Task.Run(() => h.RetireAsync(file, "thumb"));

        retirementGate.WaitUntilReached();

        var replacingAgain = Task.Run(() => h.ReplaceAsync(file, "thumb", Data("fourth")));

        await Task.Delay(50);
        replacingAgain.IsCompleted.ShouldBeFalse();

        retirementGate.Open();

        (await retiringAgain.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(["thumb"]);
        (await replacingAgain.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem().Path.Name.ShouldBe("thumb.txt");

        h.ReadVariant(file, "thumb").ShouldBe("fourth");
    }

    [TestMethod]
    public async Task Replacement_AndAGetOrAddOfItsVariants_GetWhatExistsAtOnce_OrWaitForTheOther()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("old"));
        await h.RunAsync();

        var gate = h.HoldAt(RepoVariantStep.AddPipelinesCompleted);
        var replacing = Task.Run(() => h.ReplaceAsync(file, "thumb", DataWith("new", ("tiny", Data("tiny")))));

        gate.WaitUntilReached();

        // A get-or-add of a variant that exists returns it from one read, without the variant's lock.
        (await h.GetOrAddAsync(file, "thumb", Data("other"))).ShouldHaveSingleItem().Path.Name.ShouldBe("thumb.txt");

        // One of a variant that does not exist yet waits for the lock that the replacement holds, and then finds what the replacement stored.
        var gettingTiny = Task.Run(() => h.GetOrAddAsync(file, "tiny", Data("other")));

        await Task.Delay(50);
        gettingTiny.IsCompleted.ShouldBeFalse();

        gate.Open();

        await replacing.WaitAsync(RepoOwnerTestHarness.Timeout);
        (await gettingTiny.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem().Path.Name.ShouldBe("tiny.txt");
        (h.ReadVariant(file, "thumb"), h.ReadVariant(file, "tiny")).ShouldBe(("new", "tiny"));

        // A replacement waits for a get-or-add that is adding the variant, and stores it again after it.
        var addGate = h.HoldAt(RepoVariantStep.AddPipelinesCompleted);
        var adding = Task.Run(() => h.GetOrAddAsync(file, "small", Data("small 1")));

        addGate.WaitUntilReached();

        var replacingSmall = Task.Run(() => h.ReplaceAsync(file, "small", Data("small 2")));

        await Task.Delay(50);
        replacingSmall.IsCompleted.ShouldBeFalse();

        addGate.Open();

        (await adding.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem().Path.Name.ShouldBe("small.txt");
        (await replacingSmall.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem().Path.Name.ShouldBe("small@1.txt");
        h.ReadVariant(file, "small").ShouldBe("small 2");
    }

    // What another instance can have done: the group is read again under the file's lock

    [TestMethod]
    public async Task Replace_WhoseSourceIsReplacedByAnotherInstanceDuringThePipelines_StartsAgainFromTheSourceAsItIsNow()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("big"));
        await h.AddAsync(file, "copy", Data("copy"));
        await h.RunAsync();

        // While the pipeline runs on big.txt, the instance loses the lock, and another instance that owns the repository meanwhile replaces the
        // source, whose old data file nothing names.
        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.WriteEntry(file, "big@1.txt", "other");
            h.DeleteEntry(file, "big.txt");
        });

        // The pipeline found nothing to change in the old source. It has to look at the new one before the variant can be an alias of it.
        var processor = new NoChangeCountingProcessor();
        var info = (await h.ReplaceAsync(file, "copy", processor.ToPipeline(), source: "big")).ShouldHaveSingleItem();

        processor.InvocationCount.ShouldBe(2);
        info.Path.Name.ShouldBe("big@1.txt");
        h.Entries(file).ShouldBe(["$main.txt", "big@1.txt", "copy@1.big@1.txt.alias"]);
        h.ReadVariant(file, "copy").ShouldBe("other");
    }

    [TestMethod]
    public async Task Replace_WhoseVariantIsChangedByAnotherInstanceDuringThePipelines_DoesNotStartAgain_AndTakesTheGenerationAboveIt()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("first"));
        await h.RunAsync();

        // Another instance retires the variant, adds it again, and leaves two entries of its generation, which an add would start again for and then
        // fail on.
        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.DeleteEntry(file, "thumb.txt");
            h.WriteEntry(file, "thumb@3.txt", "other");
            h.WriteEntry(file, "thumb@3.$main.txt.alias");
        });

        var steps = RecordSteps(h);
        var info = (await h.ReplaceAsync(file, "thumb", Data("second"))).ShouldHaveSingleItem();

        steps.Count(s => s is RepoVariantStep.AddPipelinesCompleted).ShouldBe(1);
        info.Path.Name.ShouldBe("thumb@4.txt");
        h.Entries(file).ShouldBe(["$main.txt", "thumb@4.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("second");
    }

    // A reader

    [TestMethod]
    public async Task Reader_ThroughoutReplacements_AlwaysFindsTheVariants_AndReadsWholeContent_NeverOlderThanBefore()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        const int Replacements = 40;

        // Each content is long enough that a read cut short would show, and tells which replacement stored it.
        var contents = Enumerable.Range(0, Replacements + 1).Select(i => $"content {i} " + new string((char)('a' + (i % 26)), 8192)).ToList();

        await h.AddAsync(file, "big", DataWith(contents[0], ("small", Alias())));

        var seen = new List<(string Big, string Small)>();
        using var stop = new CancellationTokenSource();

        var reading = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                seen.Add((ReadWhole(h, file, "big"), ReadWhole(h, file, "small")));
            }
        });

        for (int i = 1; i <= Replacements; i++)
            await h.ReplaceAsync(file, "big", DataWith(contents[i], ("small", Alias())));

        await stop.CancelAsync();
        await reading.WaitAsync(RepoOwnerTestHarness.Timeout);

        // Each read got the whole content of one replacement, and none an older one than the read before it.
        seen.ShouldNotBeEmpty();

        foreach (var order in new[] { seen.Select(s => contents.IndexOf(s.Big)).ToList(), seen.Select(s => contents.IndexOf(s.Small)).ToList() })
        {
            order.ShouldNotContain(-1);
            order.ShouldBeInOrder();
        }

        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small")).ShouldBe((contents[^1], contents[^1]));
    }

    // The content of the data file that a variant resolves to, read whole. A data file that has gone between the read of the group and its open was
    // superseded and removed meanwhile: the group is read again.
    private static string ReadWhole(RepoVariantsTestHarness h, FileId fileId, string variantId)
    {
        while (true)
        {
            var info = h.Variants.TryGetVariant(fileId, variantId) ?? throw new ShouldAssertException($"Variant '{variantId}' was not found.");

            try
            {
                var share = FileShare.ReadWrite | FileShare.Delete;
                using var reader = new StreamReader(new FileStream(info.Path.PathExport, FileMode.Open, FileAccess.Read, share));
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException)
            {
                // Removed, or on Windows pending removal, since the read.
            }
        }
    }

    private static List<RepoVariantStep> RecordSteps(RepoVariantsTestHarness h)
    {
        var steps = new List<RepoVariantStep>();
        var previous = h.Variants.StepHook;

        h.Variants.StepHook = (step, fileGuid) =>
        {
            previous?.Invoke(step, fileGuid);
            steps.Add(step);
        };

        return steps;
    }
}
