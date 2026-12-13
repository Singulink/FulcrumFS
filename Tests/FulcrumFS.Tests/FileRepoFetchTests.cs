using System.Diagnostics;
using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The fetches of the public class: what each finds in a group, by the rule of the plan's 8.3 and as format version 2 leaves a group, and the corruption
// each finds, which is its own event (the plan's 15.1 rule 4): raised at the end of the call with the repository as the sender, once for each damage
// however often the call read it; what a handler throws comes out of a call that succeeded and undoes nothing, and is listed in the next run's result
// for one that fails with its own exception; every subscriber is called. What the owner has queued is raised by the fetch, and what its handlers throw
// never comes out of it. And the implicit open, a disposed instance, cancellation, and a fetch from inside a callback of a run.
[PrefixTestClass]
public sealed class FileRepoFetchTests
{
    private const string Get = "get";
    private const string GetGroup = "get group";
    private const string GetVariant = "get variant";
    private const string Open = "open";
    private const string OpenVariant = "open variant";

    public required TestContext TestContext { get; set; }

    // The main file

    [TestMethod]
    public async Task Get_AndOpen_OfAFileThatIsThere_FindTheMainFile_WhateverElseTheGroupHolds()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.txt", "thumb");
        WriteEntry(repo, fileId, "small.$main.txt.alias");
        WriteEntry(repo, fileId, "broken.x.alias");
        WriteEntry(repo, fileId, "retired.txt", "retired");
        WriteEntry(repo, fileId, "retired.del");

        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);

        (main.FileId, main.VariantId, main.Path).ShouldBe((fileId, null, Entry(repo, fileId, "$main.txt")));
        (await ReadTextAsync(main, TestContext.CancellationToken)).ShouldBe(MainContent(fileId));

        await using (var stream = await repo.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken))
        {
            stream.Name.ShouldBe(main.Path.PathExport);
            (await ReadTextAsync(stream, TestContext.CancellationToken)).ShouldBe(MainContent(fileId));
        }
    }

    [TestMethod]
    [DataRow("never created")]
    [DataRow("without a main file")]
    [DataRow("deleted")]
    [DataRow("retained")]
    public async Task EveryFetch_OfAFileThatIsNotThere_IsNotFound_AndRaisesNothing(string state)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = state is "never created" ? FileId.CreateSequential() : CreateFile(repo);

        if (state is not "never created")
            WriteEntry(repo, fileId, "thumb.txt", "thumb");

        switch (state)
        {
            case "without a main file":
                DeleteEntry(repo, fileId, "$main.txt");
                break;

            // The whole-file delete marker hides the group and everything in it from every reader (the plan's 7.3).
            case "deleted":
                MarkDeleted(repo, fileId);
                break;

            case "retained":
                var destination = repo.Owner.Layout.GetRetainedGroupDirectory(fileId.Guid);
                destination.ParentDirectory!.Create();
                Group(repo, fileId).MoveTo(destination);
                break;
        }

        foreach (string fetch in new[] { Get, GetGroup, GetVariant, Open, OpenVariant })
        {
            var ex = await Should.ThrowAsync<RepoFileNotFoundException>(() => FetchAsync(repo, fetch, fileId, "thumb"));
            ex.ShouldBeOfType<RepoFileNotFoundException>();
        }

        (await Should.ThrowAsync<RepoFileNotFoundException>(() => FetchAsync(repo, Get, fileId))).Message.ShouldBe($"File ID '{fileId}' was not found.");
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(Get)]
    [DataRow(GetGroup)]
    [DataRow(Open)]
    public async Task Fetch_OfAFileWithTwoMainFiles_ThrowsCorrupted_AndRaisesTheDamageOnce(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "$main.jpg");

        var ex = await Should.ThrowAsync<RepoCorruptedException>(() => FetchAsync(repo, fetch, fileId));

        ex.Message.ShouldContain("'$main.jpg', '$main.txt'");
        raised.ShouldHaveSingleItem().Info.ShouldSatisfyAllConditions(
            info => info.Kind.ShouldBe(RepoCorruptionKind.DuplicateVariantEntry),
            info => info.FileId.ShouldBe(fileId),
            info => info.VariantId.ShouldBeNull());
    }

    // A variant

    [TestMethod]
    public async Task GetVariant_OfAFileWithTwoMainFiles_FindsTheVariant_WhichDoesNotDependOnWhichMainFileItIs_AndRaisesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "$main.jpg");
        WriteEntry(repo, fileId, "thumb.png", "thumb");

        // The fetch of a variant reads the variant's own entries: the damage is the main file's, and a fetch of the main file reports it.
        var variant = await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken);

        variant.VariantId.ShouldBe("thumb");
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task GetVariant_AndOpenVariant_FindADataFile_AndAnAliasByTheDataFileItResolvesTo_WithoutRegardToCase()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.png", "thumb");
        WriteEntry(repo, fileId, "small.thumb.png.alias");
        WriteEntry(repo, fileId, "same.$main.txt.alias");

        var thumb = await repo.GetVariantAsync(fileId, "Thumb", TestContext.CancellationToken);
        var small = await repo.GetVariantAsync(fileId, "SMALL", TestContext.CancellationToken);
        var same = await repo.GetVariantAsync(fileId, "same", TestContext.CancellationToken);

        (thumb.FileId, thumb.VariantId, thumb.Path, thumb.Extension).ShouldBe((fileId, "thumb", Entry(repo, fileId, "thumb.png"), ".png"));
        (small.VariantId, small.Path).ShouldBe(("small", Entry(repo, fileId, "thumb.png")));
        (same.VariantId, same.Path).ShouldBe(("same", Entry(repo, fileId, "$main.txt")));

        await using (var stream = await repo.OpenVariantAsync(fileId, "Small", FileAccessPattern.Random, TestContext.CancellationToken))
            (await ReadTextAsync(stream, TestContext.CancellationToken)).ShouldBe("thumb");

        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("retired")]
    [DataRow("retired alias")]
    [DataRow("retired, with nothing left")]
    public async Task GetVariant_AndOpenVariant_OfAVariantThatIsNotThere_AreNotFound_AndRaiseNothing(string state)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        // A retired variant is not found from the moment its delete marker is there, whatever of it is still in the group (decision 66).
        switch (state)
        {
            case "retired":
                WriteEntry(repo, fileId, "thumb.txt", "thumb");
                WriteEntry(repo, fileId, "thumb.del");
                break;

            case "retired alias":
                WriteEntry(repo, fileId, "thumb.$main.txt.alias");
                WriteEntry(repo, fileId, "thumb.del");
                break;

            case "retired, with nothing left":
                WriteEntry(repo, fileId, "thumb.del");
                break;
        }

        var ex = await Should.ThrowAsync<RepoFileNotFoundException>(() => FetchAsync(repo, GetVariant, fileId, "thumb"));

        ex.ShouldBeOfType<RepoFileNotFoundException>().Message.ShouldBe($"File ID '{fileId}' or its variant 'thumb' was not found.");
        (await Should.ThrowAsync<RepoFileNotFoundException>(() => FetchAsync(repo, OpenVariant, fileId, "thumb"))).ShouldBeOfType<RepoFileNotFoundException>();
        (await repo.GetGroupAsync(fileId, TestContext.CancellationToken)).VariantFiles.ShouldBeEmpty();
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(GetVariant)]
    [DataRow(OpenVariant)]
    public async Task FetchOfAVariant_ThatIsADanglingAlias_ThrowsDanglingAlias_AndRaisesTheDamageOnce(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.gone.png.alias");

        var ex = await Should.ThrowAsync<DanglingAliasException>(() => FetchAsync(repo, fetch, fileId, "thumb"));

        (ex.FileId, ex.VariantId, ex.SourceVariantId, ex.SourceExtension).ShouldBe((fileId, "thumb", "gone", ".png"));

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        Describe(info).ShouldBe(Describe(new RepoGroupDamage(
            RepoGroupDamageKind.DanglingAlias, fileId, "thumb", "thumb.gone.png.alias", SourceVariantId: "gone", SourceExtension: ".png")));
    }

    [TestMethod]
    [DataRow(GetVariant)]
    [DataRow(OpenVariant)]
    public async Task FetchOfAVariant_ThatIsAMalformedAlias_IsNotFound_AndRaisesTheDamageOnce_WithItsVariantId(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.x.alias");

        (await Should.ThrowAsync<RepoFileNotFoundException>(() => FetchAsync(repo, fetch, fileId, "thumb"))).ShouldBeOfType<RepoFileNotFoundException>();

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        Describe(info).ShouldBe(Describe(new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, fileId, "thumb", "thumb.x.alias")));
    }

    [TestMethod]
    [DataRow(GetVariant)]
    [DataRow(OpenVariant)]
    public async Task FetchOfAVariant_ThatHasTwoEntries_ThrowsCorrupted_AndRaisesTheDamageOnce(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.txt", "thumb");
        WriteEntry(repo, fileId, "thumb.$main.txt.alias");

        var ex = await Should.ThrowAsync<RepoCorruptedException>(() => FetchAsync(repo, fetch, fileId, "thumb"));

        ex.Message.ShouldContain("'thumb.$main.txt.alias', 'thumb.txt'");
        Describe(raised.ShouldHaveSingleItem().Info).ShouldBe(Describe(new RepoGroupDamage(
            RepoGroupDamageKind.DuplicateEntry, fileId, "thumb", "thumb.$main.txt.alias", "thumb.txt")));
    }

    [TestMethod]
    [DataRow(GetVariant, "")]
    [DataRow(GetVariant, "thumb.png")]
    [DataRow(OpenVariant, "")]
    [DataRow(OpenVariant, "thumb/x")]
    public async Task FetchOfAVariant_WithAnIdThatIsNotValid_IsRefused_BeforeTheRepositoryIsOpened(string fetch, string variantId)
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        await using var repo = FileRepoTestHarness.NewRepo(owners);

        await Should.ThrowAsync<ArgumentException>(() => FetchAsync(repo, fetch, FileId.CreateSequential(), variantId));
        repo.Owner.IsLockHeld.ShouldBeFalse();
    }

    // The group

    [TestMethod]
    public async Task GetGroup_ListsEveryVariantThatExists_InOrder_AndTheDanglingAliasesApart_AndRaisesEachDamageOnce()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.png", "thumb");
        WriteEntry(repo, fileId, "small.thumb.png.alias");
        WriteEntry(repo, fileId, "same.$main.txt.alias");
        WriteEntry(repo, fileId, "dangling.gone.png.alias");
        WriteEntry(repo, fileId, "malformed.x.alias");
        WriteEntry(repo, fileId, "x.alias");
        WriteEntry(repo, fileId, "twice.txt");
        WriteEntry(repo, fileId, "twice.$main.txt.alias");
        WriteEntry(repo, fileId, "retired.txt");
        WriteEntry(repo, fileId, "retired.del");
        WriteEntry(repo, fileId, "Notes.txt");

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);

        (group.FileId, group.MainFile.FileId, group.MainFile.VariantId, group.MainFile.Path).ShouldBe(
            (fileId, fileId, null, Entry(repo, fileId, "$main.txt")));

        group.VariantFiles.Select(v => (v.FileId, v.VariantId, v.Path.Name)).ShouldBe([
            (fileId, "same", "$main.txt"),
            (fileId, "small", "thumb.png"),
            (fileId, "thumb", "thumb.png"),
        ]);

        var dangling = group.DanglingAliases.ShouldHaveSingleItem();
        (dangling.VariantId, dangling.SourceVariantId, dangling.SourceExtension).ShouldBe(("dangling", "gone", ".png"));

        raised.ShouldAllBe(r => r.Sender == repo);
        raised.Select(r => Describe(r.Info)).ShouldBe(
            [
                Describe(new RepoGroupDamage(
                    RepoGroupDamageKind.DanglingAlias, fileId, "dangling", "dangling.gone.png.alias", SourceVariantId: "gone", SourceExtension: ".png")),
                Describe(new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, fileId, "malformed", "malformed.x.alias")),
                Describe(new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, fileId, "x", "x.alias")),
                Describe(new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, fileId, "twice", "twice.$main.txt.alias", "twice.txt")),
            ],
            ignoreOrder: true);
    }

    // What format version 2 leaves in a group, read as it stands (the plan's section 12)

    [TestMethod]
    public async Task EveryFetch_ReadsWhatFormatVersion2LeavesInAGroup_AsItStands()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        // A retired variant whose data file is still there; a retired source whose alias was never promoted, which keeps it as its backing file; a
        // rebase marker of a promotion that was cut short; and an alias that holds the bytes of a copy that a crash cut short.
        WriteEntry(repo, fileId, "old.png", "old");
        WriteEntry(repo, fileId, "old.del");
        WriteEntry(repo, fileId, "source.png", "source");
        WriteEntry(repo, fileId, "source.del");
        WriteEntry(repo, fileId, "survivor.source.png.alias");
        WriteEntry(repo, fileId, "source.survivor.rebase");
        WriteEntry(repo, fileId, "copied.$main.txt.alias", "half of a copy");

        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "old", TestContext.CancellationToken));
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "source", TestContext.CancellationToken));

        var survivor = await repo.GetVariantAsync(fileId, "survivor", TestContext.CancellationToken);
        (await ReadTextAsync(survivor, TestContext.CancellationToken)).ShouldBe("source");

        await using (var stream = await repo.OpenVariantAsync(fileId, "copied", FileAccessPattern.Sequential, TestContext.CancellationToken))
            (await ReadTextAsync(stream, TestContext.CancellationToken)).ShouldBe(MainContent(fileId));

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);

        group.VariantFiles.Select(v => (v.VariantId, v.Path.Name)).ShouldBe([("copied", "$main.txt"), ("survivor", "source.png")]);
        group.DanglingAliases.ShouldBeEmpty();
        raised.ShouldBeEmpty();
    }

    // A file that is gone when it is opened: the open reads again once and goes by the second read

    [TestMethod]
    public async Task OpenVariant_OfADataFileThatAnotherEntryReplacesBeforeTheOpen_ReadsAgain_AndOpensWhatTheVariantResolvesToNow()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.png", "thumb");

        // After the first listing, which found the data file, the slot is filled anew, as a retirement and an add of the variant in another
        // instance would leave it.
        var listings = OnListed(repo, listing =>
        {
            if (listing is 1)
            {
                DeleteEntry(repo, fileId, "thumb.png");
                WriteEntry(repo, fileId, "thumb.$main.txt.alias");
            }
        });

        await using (var stream = await repo.OpenVariantAsync(fileId, "thumb", FileAccessPattern.Sequential, TestContext.CancellationToken))
        {
            stream.Name.ShouldBe(Entry(repo, fileId, "$main.txt").PathExport);
            (await ReadTextAsync(stream, TestContext.CancellationToken)).ShouldBe(MainContent(fileId));
        }

        listings.Value.ShouldBe(2);
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(Open)]
    [DataRow(OpenVariant)]
    public async Task Open_OfAFileThatIsGoneBeforeTheOpen_ReadsAgain_AndIsNotFound(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.png", "thumb");

        // The group leaves the files directory after the first listing, as a run that removes the file moves it out.
        var listings = OnListed(repo, listing =>
        {
            if (listing is 1)
                Group(repo, fileId).Delete(recursive: true);
        });

        var ex = await Should.ThrowAsync<RepoFileNotFoundException>(() => FetchAsync(repo, fetch, fileId, "thumb"));

        ex.ShouldBeOfType<RepoFileNotFoundException>();
        listings.Value.ShouldBe(2);
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task OpenVariant_WhoseDataFileIsGoneBeforeTheOpen_AndWhoseAliasDanglesOnTheSecondRead_ThrowsDanglingAlias_AndRaisesTheDamageOnce()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.png", "thumb");
        WriteEntry(repo, fileId, "small.thumb.png.alias");

        var listings = OnListed(repo, listing =>
        {
            if (listing is 1)
                DeleteEntry(repo, fileId, "thumb.png");
        });

        await Should.ThrowAsync<DanglingAliasException>(async () =>
            await repo.OpenVariantAsync(fileId, "small", FileAccessPattern.Sequential, TestContext.CancellationToken));

        // The second read is steady only once a listing has shown what the one before it showed.
        listings.Value.ShouldBe(3);
        raised.ShouldHaveSingleItem().Info.Kind.ShouldBe(RepoCorruptionKind.DanglingAlias);
    }

    [TestMethod]
    public async Task Open_OfAFileThatCannotBeOpened_ReadsAgain_OpensTheSameFileAgain_AndThrowsWhatThatOpenThrows()
    {
        RepoOwnerTestHarness.RequireWindows("A file held open without sharing refuses another open");

        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var listings = OnListed(repo);

        await using (Entry(repo, fileId, "$main.txt").OpenStream(FileMode.Open, FileAccess.Read, FileShare.None))
            await Should.ThrowAsync<IOException>(async () => await repo.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken));

        listings.Value.ShouldBe(2);

        // Once nothing holds the file, the open reads once.
        await using (await repo.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken))
            listings.Value.ShouldBe(3);
    }

    [TestMethod]
    public async Task Open_WithAnAccessPatternThatIsNotDefined_IsRefused_WithoutASecondRead()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var listings = OnListed(repo);

        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await repo.OpenAsync(fileId, (FileAccessPattern)2, TestContext.CancellationToken));

        listings.Value.ShouldBe(1);
    }

    // The fetch's own corruption

    [TestMethod]
    [DataRow(GetGroup)]
    [DataRow(GetVariant)]
    [DataRow(OpenVariant)]
    public async Task OwnCorruption_IsRaisedAtTheEndOfTheCall_AfterWhatIsQueued_WithTheRepositoryAsTheSender(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var raised = new List<RepoCorruptionKind>();
        bool fetchedInHandler = false;

        WriteEntry(repo, fileId, "thumb.x.alias");

        repo.CorruptionDetected += (sender, info) =>
        {
            sender.ShouldBeSameAs(repo);
            raised.Add(info.Kind);

            // No lock of the call is held: the handler can call into the repository.
            if (info.Kind is RepoCorruptionKind.MalformedAlias)
                fetchedInHandler = repo.GetAsync(fileId, TestContext.CancellationToken).AsTask().GetAwaiter().GetResult().FileId == fileId;
        };

        QueueCorruption(repo, owners.Time);

        try
        {
            await FetchAsync(repo, fetch, fileId, "thumb");
        }
        catch (RepoFileNotFoundException)
        {
        }

        raised.ShouldBe([RepoCorruptionKind.DamagedJournalFile, RepoCorruptionKind.MalformedAlias]);
        fetchedInHandler.ShouldBeTrue();
    }

    [TestMethod]
    public async Task OwnCorruption_HandlerThatThrows_ComesOutOfAFetchThatSucceeded_OnceEverySubscriberWasCalled_AndUndoesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var thrown = new InvalidOperationException("The handler failed.");
        var called = new List<string>();

        WriteEntry(repo, fileId, "thumb.png", "thumb");
        WriteEntry(repo, fileId, "dangling.gone.png.alias");

        repo.CorruptionDetected += (_, _) => called.Add("first");
        repo.CorruptionDetected += (_, _) => throw thrown;
        repo.CorruptionDetected += (_, _) => called.Add("last");

        (await Should.ThrowAsync<InvalidOperationException>(async () => await repo.GetGroupAsync(fileId, TestContext.CancellationToken)))
            .ShouldBeSameAs(thrown);

        called.ShouldBe(["first", "last"]);
        Entries(repo, fileId).ShouldBe(["$main.txt", "dangling.gone.png.alias", "thumb.png"]);

        // The exception is the call's own: no run lists it.
        repo.Owner.Events.WaitingExceptionCount.ShouldBe(0);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task OwnCorruption_HandlersThatThrowForSeveralDamages_ComeOutAsOneAggregate_InTheOrderThrown()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var thrown = new List<Exception>();

        WriteEntry(repo, fileId, "dangling.gone.png.alias");
        WriteEntry(repo, fileId, "malformed.x.alias");

        repo.CorruptionDetected += (_, info) =>
        {
            var ex = new InvalidOperationException($"The handler failed for '{info.VariantId}'.");
            thrown.Add(ex);

            throw ex;
        };

        var caught = await Should.ThrowAsync<AggregateException>(async () => await repo.GetGroupAsync(fileId, TestContext.CancellationToken));

        thrown.Count.ShouldBe(2);
        caught.InnerExceptions.ShouldBe(thrown);
    }

    [TestMethod]
    [DataRow(GetVariant)]
    [DataRow(OpenVariant)]
    public async Task OwnCorruption_OfAFetchThatFails_ThrowsTheFetchsOwnException_AndWhatTheHandlerThrowsIsListedInTheNextRunsResult(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var thrown = new InvalidOperationException("The handler failed.");
        int called = 0;

        WriteEntry(repo, fileId, "thumb.gone.png.alias");

        repo.CorruptionDetected += (_, _) =>
        {
            called++;
            throw thrown;
        };

        await Should.ThrowAsync<DanglingAliasException>(() => FetchAsync(repo, fetch, fileId, "thumb"));

        called.ShouldBe(1);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBe([thrown]);
    }

    // What the owner has queued

    [TestMethod]
    [DataRow(Get)]
    [DataRow(GetGroup)]
    [DataRow(GetVariant)]
    [DataRow(Open)]
    [DataRow(OpenVariant)]
    public async Task Queued_IsRaisedByAFetchThatSucceeds_AndWhatItsHandlerThrowsIsListedInTheNextRunsResult(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var thrown = new InvalidOperationException("The handler failed.");
        var raised = new List<RepoCorruptionInfo>();

        WriteEntry(repo, fileId, "thumb.png", "thumb");

        repo.CorruptionDetected += (_, info) =>
        {
            raised.Add(info);
            throw thrown;
        };

        QueueCorruption(repo, owners.Time);
        await FetchAsync(repo, fetch, fileId, "thumb");

        raised.ShouldHaveSingleItem().Kind.ShouldBe(RepoCorruptionKind.DamagedJournalFile);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBe([thrown]);
    }

    [TestMethod]
    [DataRow(Get)]
    [DataRow(GetVariant)]
    [DataRow(OpenVariant)]
    public async Task Queued_IsRaisedByAFetchThatFails_WhichThrowsItsOwnException(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var thrown = new InvalidOperationException("The handler failed.");
        int called = 0;

        repo.CorruptionDetected += (_, _) =>
        {
            called++;
            throw thrown;
        };

        QueueCorruption(repo, owners.Time);
        await Should.ThrowAsync<RepoFileNotFoundException>(() => FetchAsync(repo, fetch, FileId.CreateSequential(), "thumb"));

        called.ShouldBe(1);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBe([thrown]);
    }

    // The implicit open, a disposed instance and cancellation

    [TestMethod]
    [DataRow(Get)]
    [DataRow(GetGroup)]
    [DataRow(GetVariant)]
    [DataRow(Open)]
    [DataRow(OpenVariant)]
    public async Task Fetch_OnAnInstanceThatIsNotOpen_OpensIt_AndRaisesWhatTheOpenFound(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var creator = await FileRepoTestHarness.CreateAsync(owners))
        {
            fileId = CreateFile(creator);
            WriteEntry(creator, fileId, "thumb.png", "thumb");
        }

        // A version 3 repository whose last run is over a week old: the session start queues the warning, and the fetch raises it.
        RepoLastRunFile.Write(owners.Layout.LastRunFilePath, RepoOwnerTestHarness.StartTime - TimeSpan.FromDays(8)).ShouldBeTrue();

        await using var repo = FileRepoTestHarness.NewRepo(owners);
        int overdue = 0;

        repo.HousekeepingOverdue += (_, _) => overdue++;

        await FetchAsync(repo, fetch, fileId, "thumb");

        (repo.Owner.IsLockHeld, overdue).ShouldBe((true, 1));
    }

    [TestMethod]
    public async Task Fetch_OfARepositoryThatCannotBeReached_TimesOut()
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);
        await using var repo = FileRepoTestHarness.NewRepo(owners, configure: o => o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(1));

        await Should.ThrowAsync<TimeoutException>(async () => await repo.GetVariantAsync(FileId.CreateSequential(), "thumb", TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(Get)]
    [DataRow(GetGroup)]
    [DataRow(GetVariant)]
    [DataRow(Open)]
    [DataRow(OpenVariant)]
    public async Task Fetch_OnADisposedInstance_ThrowsObjectDisposed_ThroughTheTaskItReturns(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);

        await repo.DisposeAsync();

        Task? task = null;
        Should.NotThrow(() => { task = FetchAsync(repo, fetch, fileId, "thumb"); });

        task!.IsFaulted.ShouldBeTrue();
        (await Should.ThrowAsync<ObjectDisposedException>(task)).ObjectName.ShouldBe(typeof(FileRepo).FullName);
    }

    [TestMethod]
    [DataRow(Get)]
    [DataRow(GetGroup)]
    [DataRow(GetVariant)]
    [DataRow(Open)]
    [DataRow(OpenVariant)]
    public async Task Fetch_WithATokenThatIsCancelled_IsCancelled_AndReadsNothing(string fetch)
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        await using var repo = FileRepoTestHarness.NewRepo(owners);
        var listings = OnListed(repo);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => FetchAsync(repo, fetch, FileId.CreateSequential(), "thumb", cancellation.Token));
        (listings.Value, repo.Owner.IsLockHeld).ShouldBe((0, false));
    }

    // From inside a callback of a run

    [TestMethod]
    public async Task Fetch_FromInsideACallbackOfARun_Reads_AndOnceTheSessionHasEnded_FailsAtOnce_InsteadOfWaitingForARunThatWaitsForIt()
    {
        var owners = new RepoOwnerTestHarness();
        FileRepo? repo = null;
        FileId fileId = null!;
        string? fetched = null;
        Exception? failure = null;
        var waited = TimeSpan.Zero;

        var removalRule = DeletedFileRemoval.OnceBackedUp(async token =>
        {
            fetched = await ReadTextAsync(await repo!.GetAsync(fileId, token), token);

            // The session ends while the run is inside the callback: a new one would wait for the run, which waits for the callback.
            RepoOwnerTestHarness.FailHealthCheck(repo.Owner);

            var stopwatch = Stopwatch.StartNew();
            try
            {
                await repo.GetAsync(fileId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            waited = stopwatch.Elapsed;

            return owners.Time.GetUtcNow();
        });

        repo = await FileRepoTestHarness.CreateAsync(owners, removalRule, o => o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(30));

        await using (repo)
        {
            fileId = CreateFile(repo);
            await FileRepoTestHarness.CommitDeletionAsync(repo);
            owners.Time.Advance(TimeSpan.FromSeconds(2));

            await repo.RunHousekeepingAsync(TestContext.CancellationToken);

            fetched.ShouldBe(MainContent(fileId));
            (failure?.GetType(), waited < TimeSpan.FromSeconds(10)).ShouldBe((typeof(InvalidOperationException), true), $"{failure} after {waited}");
            failure!.Message.ShouldContain("callback of a housekeeping run");

            // Outside the run the next fetch takes the lock again.
            (await repo.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);
            repo.Owner.IsLockHeld.ShouldBeTrue();
        }
    }

    // Each fetch, by its name, with the variant ID where it takes one. An open reads what it opened and closes it.
    private static async Task FetchAsync(FileRepo repo, string fetch, FileId fileId, string variantId = "thumb", CancellationToken cancellationToken = default)
    {
        switch (fetch)
        {
            case Get:
                await repo.GetAsync(fileId, cancellationToken);
                break;

            case GetGroup:
                await repo.GetGroupAsync(fileId, cancellationToken);
                break;

            case GetVariant:
                await repo.GetVariantAsync(fileId, variantId, cancellationToken);
                break;

            case Open:
                await using (var stream = await repo.OpenAsync(fileId, FileAccessPattern.Sequential, cancellationToken))
                    await ReadAllAsync(stream, cancellationToken);

                break;

            default:
                await using (var stream = await repo.OpenVariantAsync(fileId, variantId, FileAccessPattern.Sequential, cancellationToken))
                    await ReadAllAsync(stream, cancellationToken);

                break;
        }
    }
}
