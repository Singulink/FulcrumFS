using FulcrumFS.Journal;
using FulcrumFS.Utilities;
using static FulcrumFS.RepoVariantsTestHarness;

namespace FulcrumFS;

// The add of variants on a format version 3 repository, in its three forms: what format version 2 does, and what format version 3 changes, which is the
// touch written before the change under the file's lock and a group that is read again under that lock.
[PrefixTestClass]
public sealed class RepoVariantAddTests
{
    private const string Add = "add";
    private const string TryAdd = "try add";
    private const string GetOrAdd = "get or add";
    private const string Nested = "nested in big";

    // What format version 2 does

    [TestMethod]
    public async Task Add_StoresTheVariant_AndLeavesItsTouchForTheNextRun()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        var infos = await h.AddAsync(file, "Thumb");

        infos.Select(i => (i.FileId, i.VariantId, i.Path.Name)).ShouldBe([(file, "thumb", "thumb.txt")]);
        h.Entries(file).ShouldBe(["$main.txt", "thumb.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("thumb");

        // The touch was written before the change, and a run is due for it.
        h.Touches().ShouldBe([TouchName(file, "thumb")]);
        (h.Owner.RunDue & RepoRunDue.LeftByOperation).ShouldBe(RepoRunDue.LeftByOperation);

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.TouchesListed, touched.GroupsTidied, touched.TouchesRemoved, touched.LeftoversRemoved).ShouldBe((1, 1, 1, 0));
        h.Touches().ShouldBeEmpty();
        h.ReadVariant(file, "thumb").ShouldBe("thumb");
    }

    // No file is flushed after its rename into the group, so on Windows the directory has to be.
    [TestMethod]
    [DoNotParallelize] // DurableIO.WindowsDirectoryObserver is process-wide.
    public async Task Add_FlushesTheDirectoryOfTheGroup_OnWindowsToo()
    {
        RepoOwnerTestHarness.RequireWindows("Elsewhere the path library flushes a directory");

        await using var h = await CreateAsync();
        var file = h.CreateFile();
        string group = h.Owner.Layout.GetGroupDirectory(file.Guid).PathExport;
        int count = 0;

        DurableIO.WindowsDirectoryObserver = path =>
        {
            if (path == group)
                Interlocked.Increment(ref count);
        };

        try
        {
            await h.AddAsync(file, "Thumb");
        }
        finally
        {
            DurableIO.WindowsDirectoryObserver = null;
        }

        count.ShouldBe(1);
    }

    [TestMethod]
    public async Task Add_WithNestedVariants_StoresEachInPreOrder_AndAnAliasNamesTheDataFileItResolvesTo()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        var pipeline = DataWith("big", ("small", AliasWith(("smaller", Alias()))), ("tiny", Data("tiny")));
        var infos = await h.AddAsync(file, "big", pipeline);

        infos.Select(i => (i.VariantId, i.Path.Name)).ShouldBe([("big", "big.txt"), ("small", "big.txt"), ("smaller", "big.txt"), ("tiny", "tiny.txt")]);
        h.Entries(file).ShouldBe(["$main.txt", "big.txt", "small.big.txt.alias", "smaller.big.txt.alias", "tiny.txt"]);
        h.Touches().ShouldBe([TouchName(file, "big"), TouchName(file, "small"), TouchName(file, "smaller"), TouchName(file, "tiny")]);

        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small"), h.ReadVariant(file, "smaller"), h.ReadVariant(file, "tiny"))
            .ShouldBe(("big", "big", "big", "tiny"));
    }

    [TestMethod]
    public async Task Add_FromASourceVariant_NamesTheDataFileThatTheSourceResolvesTo()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("big"));
        await h.AddAsync(file, "small", Alias(), source: "big");
        await h.AddAsync(file, "smaller", Alias(), source: "Small");
        await h.AddAsync(file, "copy", Alias());

        // An alias never names another alias: the alias of an alias names the data file that its source resolves to.
        h.Entries(file).ShouldBe(["$main.txt", "big.txt", "copy.$main.txt.alias", "small.big.txt.alias", "smaller.big.txt.alias"]);
        (h.ReadVariant(file, "smaller"), h.ReadVariant(file, "copy")).ShouldBe(("big", $"content of {file.Guid:D}"));

        var info = (await h.AddAsync(file, "derived", Data("derived"), source: "smaller")).ShouldHaveSingleItem();
        (info.Path.Name, h.ReadVariant(file, "derived")).ShouldBe(("derived.txt", "derived"));
    }

    [TestMethod]
    public async Task Add_OfAVariantThatExists_Throws_TryAddReturnsNull_AndGetOrAddReturnsIt_AndNoneOfThemWritesATouch()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("first"));
        await h.RunAsync();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.AddAsync(file, "thumb", Data("second")));
        ex.Message.ShouldBe($"File ID '{file}' variant 'thumb' already exists.");

        (await h.TryAddAsync(file, "thumb", Data("second"))).ShouldBeNull();

        var info = (await h.GetOrAddAsync(file, "thumb", Data("second"))).ShouldHaveSingleItem();
        (info.VariantId, info.Path.Name).ShouldBe(("thumb", "thumb.txt"));

        h.ReadVariant(file, "thumb").ShouldBe("first");
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_WhoseTreeHasAVariantThatExists_AddsNothing()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "small", Data("small"));
        await h.RunAsync();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.AddAsync(file, "big", DataWith("big", ("small", Data("other")))));
        ex.Message.ShouldBe($"File ID '{file}' variant 'small' already exists.");
        (await h.TryAddAsync(file, "big", DataWith("big", ("small", Data("other"))))).ShouldBeNull();

        h.Entries(file).ShouldBe(["$main.txt", "small.txt"]);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task GetOrAdd_AddsTheVariantsThatAreMissing_AndRunsTheirPipelinesOnThoseThatExist()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("big"));
        await h.AddAsync(file, "copy", Alias());
        await h.RunAsync();

        var infos = await h.GetOrAddAsync(file, "big", DataWith("other", ("small", Alias()), ("tiny", Data("tiny"))));

        infos.Select(i => (i.VariantId, i.Path.Name)).ShouldBe([("big", "big.txt"), ("small", "big.txt"), ("tiny", "tiny.txt")]);
        h.ReadVariant(file, "big").ShouldBe("big");
        h.Touches().ShouldBe([TouchName(file, "small"), TouchName(file, "tiny")]);

        // A variant that exists as an alias: an alias among its variants names the data file it resolves to.
        await h.GetOrAddAsync(file, "copy", AliasWith(("copy-of-copy", Alias())));
        h.Entries(file).ShouldContain("copy-of-copy.$main.txt.alias");

        // All of them exist: they come from one read, and nothing is written.
        await h.RunAsync();
        var again = await h.GetOrAddAsync(file, "big", DataWith("other", ("small", Alias()), ("tiny", Data("tiny"))));

        again.Select(i => i.VariantId).ShouldBe(["big", "small", "tiny"]);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_WhileAnotherOperationHoldsTheVariant_TimesOut_TryAddReturnsNull_AndGetOrAddWaits()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        var held = await h.Owner.VariantLocks.LockAsync((file.Guid, "small"));

        // The variant is one that the tree of the add declares.
        await Should.ThrowAsync<TimeoutException>(() => h.AddAsync(file, "big", DataWith("big", ("small", Alias()))));
        (await h.TryAddAsync(file, "small")).ShouldBeNull();

        var waiting = h.GetOrAddAsync(file, "small", Data("small"));

        await Task.Delay(50);
        waiting.IsCompleted.ShouldBeFalse();

        held.Dispose();

        (await waiting.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem().VariantId.ShouldBe("small");
        h.Entries(file).ShouldBe(["$main.txt", "small.txt"]);
    }

    [TestMethod]
    public async Task Add_WhoseTreeNamesAVariantTwice_OrHasAnIdLongerThanTheLimit_IsRefusedBeforeAnything()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();
        var missing = FileId.CreateSequential();

        await Should.ThrowAsync<ArgumentException>(() => h.AddAsync(file, "thumb", DataWith("big", ("thumb", Data()))));

        // The ID of a new variant has at most 100 characters (decision 81), which a touch always carries.
        RepoVariants.MaxVariantIdLength.ShouldBe(100);
        RepoVariants.MaxVariantIdLength.ShouldBeLessThanOrEqualTo(TouchMarker.MaxVariantIdLength);

        string tooLong = new('A', RepoVariants.MaxVariantIdLength + 1);

        var ex = await Should.ThrowAsync<ArgumentException>(() => h.AddAsync(file, tooLong));
        ex.ParamName.ShouldBe("variantId");
        ex.Message.ShouldBe($"The ID of a new variant can have at most 100 characters, and '{tooLong.ToLowerInvariant()}' has 101. (Parameter 'variantId')");

        await Should.ThrowAsync<ArgumentException>(() => h.TryAddAsync(file, tooLong));
        await Should.ThrowAsync<ArgumentException>(() => h.GetOrAddAsync(file, tooLong));

        // One that the pipeline declares, at any depth.
        ex = await Should.ThrowAsync<ArgumentException>(() => h.AddAsync(file, "big", DataWith("big", ("small", AliasWith((tooLong, Alias()))))));
        ex.ParamName.ShouldBe("pipeline");

        await Should.ThrowAsync<ArgumentException>(() => h.TryAddAsync(file, "big", DataWith("big", (tooLong, Alias()))));
        await Should.ThrowAsync<ArgumentException>(() => h.GetOrAddAsync(file, "big", DataWith("big", (tooLong, Alias()))));

        // Before anything else: a file that is not there is not looked at.
        await Should.ThrowAsync<ArgumentException>(() => h.AddAsync(missing, tooLong));

        h.Entries(file).ShouldBe(["$main.txt"]);
        h.Touches().ShouldBeEmpty();

        // The longest that a new variant can have is added, and touched.
        string longest = new('a', RepoVariants.MaxVariantIdLength);

        await h.AddAsync(file, longest, AliasWith((longest[..^1] + "b", Alias())));

        h.Touches().ShouldBe([TouchName(file, longest), TouchName(file, longest[..^1] + "b")], ignoreOrder: true);
        h.ReadVariant(file, longest).ShouldBe($"content of {file.Guid:D}");
    }

    [TestMethod]
    public async Task Variant_ThatFormatVersion2AddedWithAnIdLongerThanTheLimit_IsRead_Listed_UsedAsASource_Retired_AndTidied_ButNotGotOrAdded()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        // As format version 2 left them: a data file, and a longer ID than any touch can carry, which a variant of format version 2 could have.
        string longId = new('a', 150);
        string longerThanATouch = new('b', TouchMarker.MaxVariantIdLength + 12);

        h.WriteEntry(file, longId + ".txt", "long");
        h.WriteEntry(file, longerThanATouch + ".txt", "longer");

        // Read, fetched and listed.
        (h.ReadVariant(file, longId), h.ReadVariant(file, longerThanATouch.ToUpperInvariant())).ShouldBe(("long", "longer"));
        new RepoGroupReader(h.Layout).ReadGroup(file).Variants.Select(v => v.VariantId).ShouldBe([longId, longerThanATouch], ignoreOrder: true);

        // The source of an add, which is not held to the limit.
        await h.AddAsync(file, "small", Alias(), source: longId);
        h.ReadVariant(file, "small").ShouldBe("long");

        // Not got by a get-or-add, which is an add: its arguments are refused whatever the file holds.
        await Should.ThrowAsync<ArgumentException>(() => h.GetOrAddAsync(file, longId));
        await h.RunAsync();

        // Retired by its ID, touched, and its leftover tidied away. Its alias keeps its data file, as any alias does.
        (await h.RetireAsync(file, longId)).ShouldBe([longId]);
        h.ReadVariant(file, longId).ShouldBeNull();
        h.Touches().ShouldBe([TouchName(file, longId)]);

        await h.RetireAsync(file, "small");
        await h.RunAsync();

        h.Entries(file).ShouldBe(["$main.txt", longerThanATouch + ".txt"]);
        h.Touches().ShouldBeEmpty();

        // An ID that no touch can name stays readable, and is refused by a retirement, as format version 2 could not retire it either.
        await Should.ThrowAsync<ArgumentException>(() => h.RetireAsync(file, longerThanATouch));
        h.ReadVariant(file, longerThanATouch).ShouldBe("longer");
    }

    // Files and sources that are not there

    [TestMethod]
    public async Task Add_OnAFileThatIsNotThere_IsDeleted_OrIsInTheRetainedDirectory_ThrowsNotFound()
    {
        await using var h = await CreateAsync();
        var (deleted, retained) = (h.CreateFile(), h.CreateFile());
        var missing = FileId.CreateSequential();

        h.MarkDeleted(deleted);
        h.MoveToRetained(retained);

        foreach (var file in new[] { missing, deleted, retained })
        {
            await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "thumb"));
            await Should.ThrowAsync<RepoFileNotFoundException>(() => h.TryAddAsync(file, "thumb"));
            await Should.ThrowAsync<RepoFileNotFoundException>(() => h.GetOrAddAsync(file, "thumb"));
            await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "thumb", source: "big"));
        }

        h.Touches().ShouldBeEmpty();
        h.Entries(deleted).ShouldNotContain("thumb.txt");
    }

    [TestMethod]
    public async Task Add_FromASourceThatIsMissing_Retired_Malformed_OrDangling_ThrowsNotFound()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        // A retirement that a crash stopped before its tidy left the data file and the delete marker. A retired variant is unreadable from the moment
        // it is retired (decision 66), so it is no source.
        h.WriteEntry(file, "retired.txt", "retired");
        h.WriteEntry(file, "retired.del");
        h.WriteEntry(file, "broken.x.alias");
        h.WriteEntry(file, "dangling.gone.txt.alias");

        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "thumb", source: "missing"));
        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "thumb", source: "retired"));
        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "thumb", source: "broken"));

        var ex = await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "thumb", source: "dangling"));
        ex.Message.ShouldContain("alias points to missing data file");

        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldNotContain(n => n.StartsWith("thumb", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Add_FromAMainFileWithTheExtensionOfAMarker_ReadsItAsTheMainFile_AndRefusesADataFileWithThatExtension()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "$main.del", "main");
        h.DeleteEntry(file, "$main.txt");

        // An alias of it is a variant like any other.
        await h.AddAsync(file, "small", Alias());
        h.ReadVariant(file, "small").ShouldBe("main");

        // A data file named thumb.del would be the delete marker of its own variant.
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.AddAsync(file, "thumb", Data("thumb")));

        ex.Message.ShouldContain("'.del'");
        h.Entries(file).ShouldBe(["$main.del", "small.$main.del.alias"]);
    }

    [TestMethod]
    [DataRow(Add)]
    [DataRow(TryAdd)]
    [DataRow(GetOrAdd)]
    [DataRow(Nested)]
    public async Task Add_OfARetiredVariantThatIsNotTidied_TakesTheNextGeneration_AndTheLeftoversGoWhenTheyCan(string form)
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("first"));
        await h.RunAsync();

        using (h.HoldLeftover(file, "thumb.txt"))
        {
            // The retirement could not remove the data file.
            (await h.RetireAsync(file, "thumb")).ShouldBe(["thumb"]);
            h.Entries(file).ShouldBe(["$main.txt", "thumb.del", "thumb.txt"]);

            // Nor could the tidy of the add, which keeps the delete marker above it too.
            var added = await AddInFormAsync(h, form, file, Data("second"));

            added.ShouldNotBeNull().Select(i => i.VariantId).ShouldContain("thumb");
            h.Entries(file).ShouldBe(["$main.txt", .. NestedEntries(form), "thumb.del", "thumb.txt", "thumb@1.txt"]);
            h.ReadVariant(file, "thumb").ShouldBe("second");
        }

        // The run that the touches bring removes the leftovers.
        (await h.RunAsync()).TouchedGroups.LeftoversRemoved.ShouldBe(2);

        h.Entries(file).ShouldBe(["$main.txt", .. NestedEntries(form), "thumb@1.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("second");
    }

    [TestMethod]
    public async Task Add_OfARetiredVariant_ThatIsTidied_TakesTheGenerationAfterTheOneItHad()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb", Data("first"));
        await h.RetireAsync(file, "thumb");
        h.Entries(file).ShouldBe(["$main.txt"]);

        // With nothing of the variant left, the add starts again at generation 0.
        await h.AddAsync(file, "thumb", Data("second"));
        h.Entries(file).ShouldBe(["$main.txt", "thumb.txt"]);

        // A delete marker counts as much as a data file does.
        h.WriteEntry(file, "thumb@4.del");
        await h.AddAsync(file, "thumb", Data("third"));

        h.Entries(file).ShouldBe(["$main.txt", "thumb@5.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("third");
    }

    [TestMethod]
    public async Task Add_IntoASlotThatHoldsAMalformedOrDanglingAlias_TakesTheNextGeneration_AndItsTidyRemovesTheAlias()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "thumb.gone.txt.alias");
        h.WriteEntry(file, "small.x.alias");

        h.ReadVariant(file, "thumb").ShouldBeNull();
        (await h.GetOrAddAsync(file, "thumb", Data("thumb"))).ShouldHaveSingleItem();
        await h.AddAsync(file, "small", Alias());

        h.Entries(file).ShouldBe(["$main.txt", "small@1.$main.txt.alias", "thumb@1.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("thumb");
        h.ReadVariant(file, "small").ShouldBe(h.ReadEntry(file, "$main.txt"));
    }

    [TestMethod]
    public async Task Add_OfAVariantAtTheHighestGeneration_IsRefused_BeforeItWritesAnything()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, $"thumb@{int.MaxValue}.del");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.AddAsync(file, "thumb", Data("thumb")));

        ex.Message.ShouldContain($"File ID '{file}' variant 'thumb' has reached generation {int.MaxValue}");
        h.Entries(file).ShouldBe(["$main.txt", $"thumb@{int.MaxValue}.del"]);
        h.Touches().ShouldBeEmpty();

        // Once what is left of it is gone, the ID starts again at generation 0.
        h.DeleteEntry(file, $"thumb@{int.MaxValue}.del");
        await h.AddAsync(file, "thumb", Data("thumb"));
        h.Entries(file).ShouldBe(["$main.txt", "thumb.txt"]);
    }

    [TestMethod]
    public async Task Add_OfAVariantWhoseOldGenerationAnAliasNames_KeepsTheOldDataFile_ForTheAlias()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", DataWith("first", ("small", Alias())));
        await h.RetireAsync(file, "big");

        h.Entries(file).ShouldBe(["$main.txt", "big.del", "big.txt", "small.big.txt.alias"]);

        // The new generation of big is a data file of its own, and the alias that names the old one reads it still.
        await h.AddAsync(file, "big", DataWith("second", ("tiny", Alias())));

        h.Entries(file).ShouldBe(["$main.txt", "big.del", "big.txt", "big@1.txt", "small.big.txt.alias", "tiny.big@1.txt.alias"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small"), h.ReadVariant(file, "tiny")).ShouldBe(("second", "first", "second"));

        // The old data file goes with the last alias that names it, and the marker above it then too.
        await h.RetireAsync(file, "small");

        h.Entries(file).ShouldBe(["$main.txt", "big@1.txt", "tiny.big@1.txt.alias"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "tiny")).ShouldBe(("second", "second"));
    }

    [TestMethod]
    public async Task Add_FromAVariantOfALaterGeneration_NamesItsDataFile_AndAnAliasOfAnAliasNamesTheSame()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "big@3.txt", "big");
        h.WriteEntry(file, "mid@2.big@3.txt.alias");

        await h.AddAsync(file, "small", Alias(), source: "big");
        await h.AddAsync(file, "tiny", Alias(), source: "mid");

        h.Entries(file).ShouldBe(["$main.txt", "big@3.txt", "mid@2.big@3.txt.alias", "small.big@3.txt.alias", "tiny.big@3.txt.alias"]);
        (h.ReadVariant(file, "small"), h.ReadVariant(file, "tiny")).ShouldBe(("big", "big"));
    }

    [TestMethod]
    public async Task GetOrAdd_ThatKeepsAVariantOfALaterGeneration_NamesItsDataFile_InTheAliasesNestedUnderIt()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "big@2.txt", "big");

        var infos = await h.GetOrAddAsync(file, "big", DataWith("other", ("small", Alias())));

        infos.Select(i => (i.VariantId, i.Path.Name)).ShouldBe([("big", "big@2.txt"), ("small", "big@2.txt")]);
        h.Entries(file).ShouldBe(["$main.txt", "big@2.txt", "small.big@2.txt.alias"]);
        h.ReadVariant(file, "small").ShouldBe("big");
    }

    [TestMethod]
    public async Task Add_OnAFileThatATransactionIsStillAdding_IsMade_AndTheRollbackTakesItAwayWithTheGroup()
    {
        await using var h = await CreateAsync();

        var tx = await h.Housekeeping.OpenAsync(adds: 1);
        var file = new FileId(tx.File);

        await h.AddAsync(file, "thumb");
        h.ReadVariant(file, "thumb").ShouldBe("thumb");

        // The run keeps the touch until the add of the file has finished.
        var first = (await h.RunAsync()).TouchedGroups;

        (first.GroupsBeingAdded, first.GroupsTidied, first.TouchesRemoved).ShouldBe((1, 0, 0));
        h.Touches().ShouldBe([TouchName(file, "thumb")]);

        (await h.Housekeeping.Journal.RollbackAsync(tx.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        h.Entries(file).ShouldBeEmpty();

        var second = (await h.RunAsync()).TouchedGroups;

        (second.GroupsGone, second.TouchesRemoved).ShouldBe((1, 1));
        h.Touches().ShouldBeEmpty();
    }

    // What another instance can have done: the group is read again under the file's lock

    [TestMethod]
    public async Task Add_AcrossALostAndRetakenLock_ReadsTheGroupAgain_AndStartsAgainFromItsSource()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        // While the pipeline runs the instance loses the lock, and another instance that owns the repository meanwhile adds the variant.
        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.WriteEntry(file, "thumb.txt", "other");
        });

        var steps = RecordSteps(h);
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.AddAsync(file, "thumb", Data("mine")));

        // The add took the lock again after its pipeline, found the slot filled under the file's lock, wrote nothing, and started again from its
        // source, which collides.
        ex.Message.ShouldBe($"File ID '{file}' variant 'thumb' already exists.");
        h.Owner.IsLockHeld.ShouldBeTrue();
        steps.ShouldBe([RepoVariantStep.AddPipelinesCompleted]);
        h.ReadVariant(file, "thumb").ShouldBe("other");
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task GetOrAdd_AcrossALostAndRetakenLock_ReturnsWhatTheOtherInstanceAdded()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.WriteEntry(file, "thumb.txt", "other");
        });

        var info = (await h.GetOrAddAsync(file, "thumb", Data("mine"))).ShouldHaveSingleItem();

        (info.Path.Name, h.ReadVariant(file, "thumb")).ShouldBe(("thumb.txt", "other"));
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_WhoseAliasTargetIsReplacedByAnotherInstance_StartsAgainFromTheSourceAsItIsNow()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("big"));
        await h.AddAsync(file, "small", Alias(), source: "big");
        await h.RunAsync();

        // The source resolves to big.txt when the pipeline runs. Another instance then retires both variants and adds the source again as its own
        // data file.
        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.DeleteEntry(file, "small.big.txt.alias");
            h.DeleteEntry(file, "big.txt");
            h.WriteEntry(file, "small.txt", "small");
        });

        var info = (await h.AddAsync(file, "copy", Alias(), source: "small")).ShouldHaveSingleItem();

        (info.Path.Name, h.ReadVariant(file, "copy")).ShouldBe(("small.txt", "small"));
        h.Entries(file).ShouldBe(["$main.txt", "copy.small.txt.alias", "small.txt"]);
        h.Touches().ShouldBe([TouchName(file, "copy")]);
    }

    [TestMethod]
    public async Task Add_WhoseAliasTargetIsAnotherFileOfTheSameNameByThen_StartsAgainFromTheSource()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("big"));
        await h.RunAsync();

        // Another instance retires the source, which leaves nothing of it, and adds it again, so that it has generation 0 and the same name again.
        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.DeleteEntry(file, "big.txt");
            h.WriteEntry(file, "big.txt", "other content");
        });

        // The pipeline found nothing to change in the old source. It has to look at the new one before the variant can be an alias of it.
        var processor = new NoChangeCountingProcessor();
        await h.AddAsync(file, "copy", processor.ToPipeline(), source: "big");

        processor.InvocationCount.ShouldBe(2);
        h.Entries(file).ShouldBe(["$main.txt", "big.txt", "copy.big.txt.alias"]);
        h.ReadVariant(file, "copy").ShouldBe("other content");
    }

    [TestMethod]
    public async Task GetOrAdd_WhoseKeptVariantHasAnotherGenerationByThen_StartsAgain_AndMakesItsVariantsFromThatOne()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("big"));
        await h.RunAsync();

        // Another instance retires the variant and adds it again while an alias of its own keeps the old data file.
        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.WriteEntry(file, "big.del");
            h.WriteEntry(file, "big@1.txt", "new");
            h.WriteEntry(file, "keeps.big.txt.alias");
        });

        var pipeline = Data("not used").WithVariant("longer", new AppendingProcessor("!"u8.ToArray()));
        var infos = await h.GetOrAddAsync(file, "big", pipeline);

        infos.Select(i => i.Path.Name).ShouldBe(["big@1.txt", "longer.txt"]);
        h.ReadVariant(file, "longer").ShouldBe("new!");
    }

    [TestMethod]
    public async Task Add_WhoseSourceIsRetiredByAnotherInstance_ThrowsNotFound_AndWritesNothing()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", Data("big"));
        await h.RunAsync();

        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.DeleteEntry(file, "big.txt");
        });

        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "copy", Alias(), source: "big"));

        h.Entries(file).ShouldBe(["$main.txt"]);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_WhoseOwnershipCheckBeforeTheChangeFails_ChangesNothing_AndTheNextOperationTakesTheLockAgain()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        // The pipeline took longer than a confirmation stands for, and the check before the file's lock fails.
        h.At(RepoVariantStep.AddPipelinesCompleted, () =>
        {
            h.Housekeeping.Time.Advance(2 * RepoHousekeepingTestHarness.Second);
            RepoOwnerTestHarness.FailNextProbe(h.Owner);
        });

        var ex = await Should.ThrowAsync<IOException>(() => h.AddAsync(file, "thumb"));

        ex.ShouldNotBeAssignableTo<RepoFileNotFoundException>();
        h.Owner.IsLockHeld.ShouldBeFalse();
        h.Entries(file).ShouldBe(["$main.txt"]);
        h.Touches().ShouldBeEmpty();

        await h.AddAsync(file, "thumb");

        h.Owner.IsLockHeld.ShouldBeTrue();
        h.ReadVariant(file, "thumb").ShouldBe("thumb");
    }

    // Operations on one file at once

    [TestMethod]
    public async Task AddsOfOneVariantAtOnce_OneAddsIt_AndTheOtherFindsItThere()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        var gate = h.HoldAt(RepoVariantStep.AddPipelinesCompleted);
        var first = Task.Run(() => h.AddAsync(file, "thumb", Data("first")));

        gate.WaitUntilReached();

        await Should.ThrowAsync<TimeoutException>(() => h.AddAsync(file, "thumb", Data("second")));
        (await h.TryAddAsync(file, "thumb", Data("second"))).ShouldBeNull();

        var second = h.GetOrAddAsync(file, "thumb", Data("second"));

        await Task.Delay(50);
        second.IsCompleted.ShouldBeFalse();

        gate.Open();

        await first.WaitAsync(RepoOwnerTestHarness.Timeout);
        (await second.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem().Path.Name.ShouldBe("thumb.txt");

        h.ReadVariant(file, "thumb").ShouldBe("first");
        h.Touches().ShouldBe([TouchName(file, "thumb")]);
    }

    [TestMethod]
    public async Task AddsOfTwoVariantsOfOneFileAtOnce_TakeTheFilesLockInTurn_AndBothAreStored()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        // The first add holds the file's lock, between its touch and its change.
        var gate = h.HoldAt(RepoVariantStep.AddTouched);
        var first = Task.Run(() => h.AddAsync(file, "first", Data("first")));

        gate.WaitUntilReached();

        var second = Task.Run(() => h.AddAsync(file, "second", Data("second")));

        await Task.Delay(50);
        second.IsCompleted.ShouldBeFalse();
        h.Entries(file).ShouldBe(["$main.txt"]);

        gate.Open();

        await Task.WhenAll(first, second).WaitAsync(RepoOwnerTestHarness.Timeout);

        h.Entries(file).ShouldBe(["$main.txt", "first.txt", "second.txt"]);
        h.Touches().ShouldBe([TouchName(file, "first"), TouchName(file, "second")]);
    }

    [TestMethod]
    public async Task Add_ThatARunDeletesTheFileUnder_ThrowsNotFound_AndWritesNothing()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.Housekeeping.CommittedAsync(adds: 0, file.Guid);
        h.Housekeeping.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        // The run deletes the file while the pipeline runs, which holds no file's lock.
        var gate = h.HoldAt(RepoVariantStep.AddPipelinesCompleted);
        var add = Task.Run(() => h.AddAsync(file, "thumb"));

        gate.WaitUntilReached();
        (await h.Housekeeping.RunToCompletionAsync(h.Housekeeping.Due)).FilesRemoved.ShouldBe(1);
        gate.Open();

        await Should.ThrowAsync<RepoFileNotFoundException>(() => add.WaitAsync(RepoOwnerTestHarness.Timeout));

        h.Housekeeping.WhereIs(file.Guid).ShouldBe("gone");
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_ThatHoldsTheFilesLockWhenARunDeletesTheFile_IsMadeFirst_AndTheRunRemovesItsTouch()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        await h.Housekeeping.CommittedAsync(adds: 0, file.Guid);
        h.Housekeeping.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        // The add has written its touch and holds the file's lock. The run lists the touch and then waits for the lock to delete the group.
        var gate = h.HoldAt(RepoVariantStep.AddTouched);
        var add = Task.Run(() => h.AddAsync(file, "thumb"));

        gate.WaitUntilReached();

        var listed = new ManualResetEventSlim();
        h.Housekeeping.At(RepoHousekeepingStep.TouchesListed, listed.Set);

        var run = Task.Run(() => h.Housekeeping.RunToCompletionAsync(h.Housekeeping.Due));

        listed.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
        await Task.Delay(50);
        run.IsCompleted.ShouldBeFalse();

        gate.Open();

        (await add.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldHaveSingleItem();

        var result = await run.WaitAsync(RepoOwnerTestHarness.Timeout);

        (result.FilesRemoved, result.TouchedGroups.GroupsGone, result.TouchedGroups.TouchesRemoved).ShouldBe((1, 1, 1));
        h.Housekeeping.WhereIs(file.Guid).ShouldBe("gone");
        h.Touches().ShouldBeEmpty();
    }

    private static Task<RepoVariantsTestHarness> CreateAsync() => RepoVariantsTestHarness.CreateAsync();

    // Adds thumb with the pipeline in one of the forms, the last of which adds it nested in a new variant big.
    private static async Task<IReadOnlyList<RepoFileInfo>?> AddInFormAsync(RepoVariantsTestHarness h, string form, FileId fileId, FileProcessingPipeline pipeline)
    {
        return form switch
        {
            Add => await h.AddAsync(fileId, "thumb", pipeline),
            TryAdd => await h.TryAddAsync(fileId, "thumb", pipeline),
            GetOrAdd => await h.GetOrAddAsync(fileId, "thumb", pipeline),
            _ => await h.AddAsync(fileId, "big", DataWith("big", ("thumb", pipeline))),
        };
    }

    // The entries that the form adds besides those of thumb.
    private static string[] NestedEntries(string form) => form is Nested ? ["big.txt"] : [];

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
