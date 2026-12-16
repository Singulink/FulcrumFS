using System.Diagnostics;
using System.Text;
using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The variant operations of the public class, which hand their work to RepoVariants: every form of an add, the replacement and the retirement, the
// limit on the ID of a new variant, cancellation, a disposed instance, the implicit open, the floor of free space, and the events of the plan's 15.1:
// what is queued is raised by each operation, and the corruption it found is its own, raised at its end. What RepoVariants does with a group is tested
// in the RepoVariant*Tests classes; these check that the public class gets it.
[PrefixTestClass]
public sealed class FileRepoVariantTests
{
    private const string Add = "add";
    private const string AddFromSource = "add from source";
    private const string TryAdd = "try add";
    private const string TryAddFromSource = "try add from source";
    private const string GetOrAdd = "get or add";
    private const string GetOrAddFromSource = "get or add from source";
    private const string Replace = "replace";
    private const string ReplaceFromSource = "replace from source";
    private const string Delete = "delete";

    public required TestContext TestContext { get; set; }

    // A file exists from the moment its add returns, so a variant can be added to it before its transaction commits. The variant is stored at once,
    // and a rollback of the transaction removes it with the file.
    [TestMethod]
    public async Task Add_ToAFileWhoseTransactionIsStillOpen_StoresTheVariant_WhichARollbackRemovesWithTheFile()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        FileId fileId;

        await using (var transaction = await repo.BeginTransactionAsync())
        {
            await using (var source = new MemoryStream("main"u8.ToArray()))
                fileId = (await transaction.AddAsync(source, ".txt", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken)).FileId;

            (await repo.AddVariantAsync(fileId, "thumb", Data("thumb"), TestContext.CancellationToken)).ShouldHaveSingleItem();
            (await ReadTextAsync(await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken))
                .ShouldBe("thumb");

            await transaction.RollbackAsync(TestContext.CancellationToken);
        }

        Group(repo, fileId).Exists.ShouldBeFalse();
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken));
    }

    // Every form

    [TestMethod]
    public async Task EveryFormOfAnAdd_StoresTheVariant_AndReturnsIt_WithItsProgress()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);

        var addTask = repo.AddVariantAsync(fileId, "Thumb", Data("thumb"), TestContext.CancellationToken);
        var progress = new List<ProgressValue>();

        await foreach (var value in addTask.WithCancellation(TestContext.CancellationToken))
            progress.Add(value);

        var thumb = (await addTask).ShouldHaveSingleItem();

        progress.ShouldBe([new("thumb", nameof(RewriteProcessor), 0.0), new("thumb", nameof(RewriteProcessor), 1.0)]);
        (thumb.FileId, thumb.VariantId, thumb.Path).ShouldBe((fileId, "thumb", Entry(repo, fileId, "thumb.txt")));

        var small = (await repo.AddVariantAsync(fileId, "small", "thumb", VariantPipelines.Alias(), TestContext.CancellationToken)).ShouldHaveSingleItem();
        (small.VariantId, small.Path).ShouldBe(("small", thumb.Path));

        (await repo.TryAddVariantAsync(fileId, "large", Data("large"), TestContext.CancellationToken)).ShouldNotBeNull().ShouldHaveSingleItem()
            .VariantId.ShouldBe("large");
        (await repo.TryAddVariantAsync(fileId, "tiny", "small", Data("tiny"), TestContext.CancellationToken)).ShouldNotBeNull().ShouldHaveSingleItem()
            .VariantId.ShouldBe("tiny");

        // One that exists: a try add adds nothing, and an add throws.
        (await repo.TryAddVariantAsync(fileId, "thumb", Data("other"), TestContext.CancellationToken)).ShouldBeNull();
        (await repo.TryAddVariantAsync(fileId, "small", "large", Data("other"), TestContext.CancellationToken)).ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(async () => await repo.AddVariantAsync(fileId, "thumb", Data("other"), TestContext.CancellationToken));

        // A get-or-add adds what does not exist, and returns what does without running its pipeline.
        (await repo.GetOrAddVariantAsync(fileId, "same", VariantPipelines.Alias(), TestContext.CancellationToken)).ShouldHaveSingleItem().Path
            .ShouldBe(Entry(repo, fileId, "$main.txt"));
        (await repo.GetOrAddVariantAsync(fileId, "thumb", Data("other"), TestContext.CancellationToken)).ShouldHaveSingleItem().Path.ShouldBe(thumb.Path);
        (await repo.GetOrAddVariantAsync(fileId, "copy", "large", VariantPipelines.Alias(), TestContext.CancellationToken)).ShouldHaveSingleItem().Path
            .ShouldBe(Entry(repo, fileId, "large.txt"));

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);
        var contents = new List<(string?, string)>();

        foreach (var variant in group.VariantFiles)
            contents.Add((variant.VariantId, await ReadTextAsync(variant, TestContext.CancellationToken)));

        contents.ShouldBe([
            ("copy", "large"),
            ("large", "large"),
            ("same", MainContent(fileId)),
            ("small", "thumb"),
            ("thumb", "thumb"),
            ("tiny", "tiny"),
        ]);
    }

    [TestMethod]
    public async Task ReplaceVariant_InEachForm_StoresTheTreeAgain_AndReturnsIt_WithItsProgress()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);

        await repo.AddVariantAsync(fileId, "thumb", Data("first").WithVariant("small", VariantPipelines.Alias()), TestContext.CancellationToken);

        var pipeline = Data("second").WithVariant("small", VariantPipelines.Alias());
        var replaceTask = repo.ReplaceVariantAsync(fileId, "Thumb", pipeline, TestContext.CancellationToken);
        var progress = new List<ProgressValue>();

        await foreach (var value in replaceTask.WithCancellation(TestContext.CancellationToken))
            progress.Add(value);

        var replaced = await replaceTask;

        progress.ShouldBe([new("thumb", nameof(RewriteProcessor), 0.0), new("thumb", nameof(RewriteProcessor), 1.0)]);
        replaced.Select(v => (v.VariantId, v.Path)).ShouldBe([("thumb", Entry(repo, fileId, "thumb@1.txt")), ("small", Entry(repo, fileId, "thumb@1.txt"))]);

        // From a source, and through the interface, which returns the same.
        IFileRepo view = repo;

        var fromSource = await view.ReplaceVariantAsync(fileId, "copy", "small", VariantPipelines.Alias(), TestContext.CancellationToken);
        fromSource.ShouldBeAssignableTo<IReadOnlyList<RepoFileInfo>>().ShouldHaveSingleItem().Path.ShouldBe(Entry(repo, fileId, "thumb@1.txt"));

        (await view.ReplaceVariantAsync(fileId, "copy", Data("copy"), TestContext.CancellationToken)).ShouldHaveSingleItem().VariantId.ShouldBe("copy");

        Entries(repo, fileId).ShouldBe(["$main.txt", "copy@1.txt", "small@1.thumb@1.txt.alias", "thumb@1.txt"]);
        (await ReadTextAsync(await repo.GetVariantAsync(fileId, "small", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("second");
        (await ReadTextAsync(await repo.GetVariantAsync(fileId, "copy", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("copy");
    }

    [TestMethod]
    public async Task ReplaceVariant_FromASourceInItsTree_IsRefused_BeforeTheRepositoryIsOpened()
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        await using var repo = FileRepoTestHarness.NewRepo(owners);

        var ex = await Should.ThrowAsync<ArgumentException>(async () =>
            await repo.ReplaceVariantAsync(FileId.CreateSequential(), "thumb", "Thumb", Data(), TestContext.CancellationToken));

        ex.ParamName.ShouldBe("sourceVariantId");
        repo.Owner.IsLockHeld.ShouldBeFalse();
    }

    [TestMethod]
    public async Task AddAndReplaceVariant_BelowTheFloorOfFreeSpace_AreRefused_AndWriteNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.MinimumFreeSpace = 1000);
        var fileId = CreateFile(repo);

        await repo.AddVariantAsync(fileId, "thumb", Data("first"), TestContext.CancellationToken);
        repo.Owner.FreeSpaceHook = () => 999;
        owners.Time.Advance(RepoOwner.FreeSpaceReadingAge);

        await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () =>
            await repo.AddVariantAsync(fileId, "other", Data(), TestContext.CancellationToken));
        await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () =>
            await repo.ReplaceVariantAsync(fileId, "thumb", Data("second"), TestContext.CancellationToken));

        Entries(repo, fileId).ShouldBe(["$main.txt", "thumb.txt"]);
    }

    [TestMethod]
    public async Task DeleteVariants_RetiresTheListedVariantsThatExist_AndReturnsThem()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);

        await repo.AddVariantAsync(fileId, "a", Data("a").WithVariant("b", VariantPipelines.Alias()), TestContext.CancellationToken);
        await repo.AddVariantAsync(fileId, "c", "b", VariantPipelines.Alias(), TestContext.CancellationToken);

        (await repo.DeleteVariantsAsync(fileId, ["A", "b", "never"], TestContext.CancellationToken)).ShouldBe(["a", "b"]);

        // 'c' was not listed: it stays, with the content of the data file it resolves to, which stays while an alias names it.
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "a", TestContext.CancellationToken));
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken));
        (await ReadTextAsync(await repo.GetVariantAsync(fileId, "c", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("a");

        // Again, or none at all, retires nothing.
        (await repo.DeleteVariantsAsync(fileId, ["a", "never"], TestContext.CancellationToken)).ShouldBeEmpty();
        (await repo.DeleteVariantsAsync(fileId, [], TestContext.CancellationToken)).ShouldBeEmpty();
        (await repo.DeleteVariantsAsync(FileId.CreateSequential(), [], TestContext.CancellationToken)).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task DeleteVariants_OfAFileThatIsNotThere_RetiresNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var deleted = CreateFile(repo);

        MarkDeleted(repo, deleted);

        (await repo.DeleteVariantsAsync(FileId.CreateSequential(), ["thumb"], TestContext.CancellationToken)).ShouldBeEmpty();
        (await repo.DeleteVariantsAsync(deleted, ["thumb"], TestContext.CancellationToken)).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AddVariant_OfAVariantThatIsRetired_AndNotTidiedAwayYet_AddsItAgainAtOnce()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "thumb.txt", "old");
        WriteEntry(repo, fileId, "thumb.del");

        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken));

        (await repo.AddVariantAsync(fileId, "thumb", Data("new"), TestContext.CancellationToken)).ShouldHaveSingleItem();

        (await ReadTextAsync(await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("new");
        Group(repo, fileId).CombineFile("thumb@1.txt", PathOptions.None).Exists.ShouldBeTrue();
    }

    // The limit on the ID of a new variant (decisions 81 and 145)

    [TestMethod]
    [DataRow(Add)]
    [DataRow(AddFromSource)]
    [DataRow(TryAdd)]
    [DataRow(TryAddFromSource)]
    [DataRow(GetOrAdd)]
    [DataRow(GetOrAddFromSource)]
    [DataRow(Replace)]
    [DataRow(ReplaceFromSource)]
    public async Task Add_OfAVariantWhoseIdIsLongerThan100Characters_IsRefused_BeforeTheRepositoryIsOpened(string operation)
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        await using var repo = FileRepoTestHarness.NewRepo(owners);
        string tooLong = new('a', RepoVariants.MaxVariantIdLength + 1);

        var ex = await Should.ThrowAsync<ArgumentException>(() => RunAsync(repo, operation, FileId.CreateSequential(), tooLong, Data()));

        ex.ParamName.ShouldBe("variantId");
        repo.Owner.IsLockHeld.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(Add)]
    [DataRow(TryAdd)]
    [DataRow(GetOrAdd)]
    [DataRow(Replace)]
    public async Task Add_WhosePipelineDeclaresAVariantWhoseIdIsLongerThan100Characters_IsRefused_AndAddsNothing(string operation)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        string tooLong = new('a', RepoVariants.MaxVariantIdLength + 1);

        var ex = await Should.ThrowAsync<ArgumentException>(() =>
            RunAsync(repo, operation, fileId, "thumb", Data().WithVariant(tooLong, VariantPipelines.Alias())));

        ex.ParamName.ShouldBe("pipeline");
        Entries(repo, fileId).ShouldBe(["$main.txt"]);
    }

    [TestMethod]
    public async Task Add_OfAVariantWhoseIdHas100Characters_StoresIt()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        string longest = new('a', RepoVariants.MaxVariantIdLength);

        (await repo.AddVariantAsync(fileId, longest, Data(), TestContext.CancellationToken)).ShouldHaveSingleItem().VariantId.ShouldBe(longest);
        (await repo.GetVariantAsync(fileId, longest, TestContext.CancellationToken)).VariantId.ShouldBe(longest);
    }

    [TestMethod]
    public async Task AVariantThatFormatVersion2AddedWithALongerId_IsFetched_UsedAsASource_AndRetired_ButNotGotOrAddedByIt()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        string longer = new('b', RepoVariants.MaxVariantIdLength + 1);

        WriteEntry(repo, fileId, longer + ".txt", "long");

        (await repo.GetVariantAsync(fileId, longer, TestContext.CancellationToken)).VariantId.ShouldBe(longer);
        (await repo.AddVariantAsync(fileId, "small", longer, VariantPipelines.Alias(), TestContext.CancellationToken)).ShouldHaveSingleItem().Path
            .ShouldBe(Entry(repo, fileId, longer + ".txt"));

        // A call whose arguments are valid for one file is valid for every file: the limit holds whether the variant exists or not.
        await Should.ThrowAsync<ArgumentException>(async () => await repo.GetOrAddVariantAsync(fileId, longer, Data(), TestContext.CancellationToken));

        (await repo.DeleteVariantsAsync(fileId, [longer], TestContext.CancellationToken)).ShouldBe([longer]);
    }

    // Cancellation, a disposed instance and the implicit open

    [TestMethod]
    [DataRow(Add)]
    [DataRow(AddFromSource)]
    [DataRow(TryAdd)]
    [DataRow(TryAddFromSource)]
    [DataRow(GetOrAdd)]
    [DataRow(GetOrAddFromSource)]
    [DataRow(Replace)]
    [DataRow(ReplaceFromSource)]
    [DataRow(Delete)]
    public async Task VariantOperation_WithATokenThatIsCancelled_IsCancelled_AndDoesNothing(string operation)
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        await using var repo = FileRepoTestHarness.NewRepo(owners);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            RunAsync(repo, operation, FileId.CreateSequential(), "thumb", Data(), cancellation.Token));

        repo.Owner.IsLockHeld.ShouldBeFalse();
    }

    [TestMethod]
    public async Task AddVariant_CancelledWhileItsPipelineRuns_IsCancelled_AndAddsNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var gate = new GatedRewriteProcessor(Encoding.UTF8.GetBytes("th"), Encoding.UTF8.GetBytes("umb"));

        using var cancellation = new CancellationTokenSource();
        var adding = Task.Run(async () => await repo.AddVariantAsync(fileId, "thumb", gate.ToPipeline(), cancellation.Token), TestContext.CancellationToken);

        await gate.Entered.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
        await cancellation.CancelAsync();
        gate.Release();

        await Should.ThrowAsync<OperationCanceledException>(adding);
        Entries(repo, fileId).ShouldBe(["$main.txt"]);
    }

    [TestMethod]
    [DataRow(Add)]
    [DataRow(AddFromSource)]
    [DataRow(TryAdd)]
    [DataRow(TryAddFromSource)]
    [DataRow(GetOrAdd)]
    [DataRow(GetOrAddFromSource)]
    [DataRow(Replace)]
    [DataRow(ReplaceFromSource)]
    [DataRow(Delete)]
    public async Task VariantOperation_OnADisposedInstance_ThrowsObjectDisposed_ThroughWhatItReturns(string operation)
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);

        await repo.DisposeAsync();

        Task? task = null;
        Should.NotThrow(() => { task = RunAsync(repo, operation, fileId, "thumb", Data()); });

        (await Should.ThrowAsync<ObjectDisposedException>(task!)).ObjectName.ShouldBe(typeof(FileRepo).FullName);
    }

    [TestMethod]
    [DataRow(Add)]
    [DataRow(TryAdd)]
    [DataRow(GetOrAdd)]
    [DataRow(Replace)]
    [DataRow(Delete)]
    public async Task VariantOperation_OnAnInstanceThatIsNotOpen_OpensIt_AndRaisesWhatTheOpenFound(string operation)
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var creator = await FileRepoTestHarness.CreateAsync(owners))
            fileId = CreateFile(creator);

        RepoLastRunFile.Write(owners.Layout.LastRunFilePath, RepoOwnerTestHarness.StartTime - TimeSpan.FromDays(8)).ShouldBeTrue();

        await using var repo = FileRepoTestHarness.NewRepo(owners);
        int overdue = 0;

        repo.HousekeepingOverdue += (_, _) => overdue++;

        await RunAsync(repo, operation, fileId, "thumb", Data());

        (repo.Owner.IsLockHeld, overdue).ShouldBe((true, 1));
    }

    [TestMethod]
    public async Task GetOrAddVariant_OfVariantsThatAllExist_OpensAnInstanceThatIsNotOpen()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var creator = await FileRepoTestHarness.CreateAsync(owners))
        {
            fileId = CreateFile(creator);
            WriteEntry(creator, fileId, "thumb.txt", "thumb");
            WriteEntry(creator, fileId, "small.thumb.txt.alias");
        }

        await using var repo = FileRepoTestHarness.NewRepo(owners);

        var got = await repo.GetOrAddVariantAsync(fileId, "thumb", Data("other").WithVariant("small", VariantPipelines.Alias()), TestContext.CancellationToken);

        got.Select(v => (v.VariantId, v.Path.Name)).ShouldBe([("thumb", "thumb.txt"), ("small", "thumb.txt")]);
        repo.Owner.IsLockHeld.ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(Add)]
    [DataRow(GetOrAdd)]
    [DataRow(Replace)]
    [DataRow(Delete)]
    public async Task VariantOperation_OnARepositoryThatCannotBeReached_TimesOut_EvenWithAPipelineChosenByTheSourcesExtension(string operation)
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);
        await using var repo = FileRepoTestHarness.NewRepo(owners, configure: o => o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(1));

        // The selector reads the group for the extension of the source: before the lock is made sure of, that read would find no file.
        var selector = new FileProcessingPipelineSelector(Data());

        await Should.ThrowAsync<TimeoutException>(() => RunAsync(repo, operation, FileId.CreateSequential(), "thumb", selector));
    }

    // Events

    [TestMethod]
    public async Task AddVariant_OverADanglingAlias_RaisesItsOwnCorruption_AtItsEnd_AndWhatAHandlerThrowsComesOut_AndUndoesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var thrown = new InvalidOperationException("The handler failed.");
        var raised = new List<(RepoCorruptionKind Kind, List<string> Entries)>();

        WriteEntry(repo, fileId, "thumb.gone.png.alias");

        repo.CorruptionDetected += (sender, info) =>
        {
            sender.ShouldBeSameAs(repo);
            raised.Add((info.Kind, Entries(repo, fileId)));
        };

        repo.CorruptionDetected += (_, _) => throw thrown;

        (await Should.ThrowAsync<InvalidOperationException>(async () => await repo.AddVariantAsync(fileId, "thumb", Data(), TestContext.CancellationToken)))
            .ShouldBeSameAs(thrown);

        // Raised once, after the add had superseded the alias with the next generation and its tidy had removed the alias.
        var (kind, entries) = raised.ShouldHaveSingleItem();
        kind.ShouldBe(RepoCorruptionKind.DanglingAlias);
        entries.ShouldBe(["$main.txt", "thumb@1.txt"]);
        (await ReadTextAsync(await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("thumb");
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AddVariant_FromADanglingAlias_ThrowsItsOwnException_AndWhatTheHandlerThrowsIsListedInTheNextRunsResult()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var thrown = new InvalidOperationException("The handler failed.");
        var raised = new List<RepoCorruptionKind>();

        WriteEntry(repo, fileId, "thumb.gone.png.alias");

        repo.CorruptionDetected += (_, info) =>
        {
            raised.Add(info.Kind);
            throw thrown;
        };

        await Should.ThrowAsync<RepoFileNotFoundException>(async () =>
            await repo.AddVariantAsync(fileId, "small", "thumb", VariantPipelines.Alias(), TestContext.CancellationToken));

        raised.ShouldBe([RepoCorruptionKind.DanglingAlias]);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBe([thrown]);
    }

    [TestMethod]
    [DataRow(Add)]
    [DataRow(TryAdd)]
    [DataRow(GetOrAdd)]
    [DataRow(Replace)]
    [DataRow(Delete)]
    public async Task Queued_IsRaisedByAVariantOperation_AndWhatItsHandlerThrowsIsListedInTheNextRunsResult(string operation)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var thrown = new InvalidOperationException("The handler failed.");
        var raised = new List<RepoCorruptionKind>();

        repo.CorruptionDetected += (_, info) =>
        {
            raised.Add(info.Kind);
            throw thrown;
        };

        QueueCorruption(repo, owners.Time);
        await RunAsync(repo, operation, fileId, "thumb", Data());

        raised.ShouldBe([RepoCorruptionKind.DamagedJournalFile]);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBe([thrown]);
    }

    // From inside a callback of a run

    [TestMethod]
    [DataRow(Add)]
    [DataRow(Replace)]
    [DataRow(Delete)]
    public async Task VariantOperation_FromInsideACallbackOfARun_OnceTheSessionHasEnded_FailsAtOnce(string operation)
    {
        var owners = new RepoOwnerTestHarness();
        FileRepo? repo = null;
        FileId fileId = null!;
        Exception? failure = null;
        var waited = TimeSpan.Zero;

        var removalRule = DeletedFileRemoval.OnceBackedUp(async token =>
        {
            RepoOwnerTestHarness.FailHealthCheck(repo!.Owner);
            var stopwatch = Stopwatch.StartNew();

            try
            {
                await RunAsync(repo, operation, fileId, "thumb", Data(), CancellationToken.None);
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
            WriteEntry(repo, fileId, "thumb.txt", "thumb");
            await FileRepoTestHarness.CommitDeletionAsync(repo);
            owners.Time.Advance(TimeSpan.FromSeconds(2));

            await repo.RunHousekeepingAsync(TestContext.CancellationToken);

            (failure?.GetType(), waited < TimeSpan.FromSeconds(10)).ShouldBe((typeof(InvalidOperationException), true), $"{failure} after {waited}");
            Entries(repo, fileId).ShouldBe(["$main.txt", "thumb.txt"]);
        }
    }

    private static FileProcessingPipeline Data(string content = "thumb") => VariantPipelines.RealData(Encoding.UTF8.GetBytes(content));

    // Each operation, by its name: an add or a replacement of the variant from the main file, or from the variant 'source'; or the retirement of the
    // variant.
    private static async Task RunAsync(
        FileRepo repo, string operation, FileId fileId, string variantId, IFileProcessingPipelineSelector pipeline, CancellationToken cancellationToken = default)
    {
        switch (operation)
        {
            case Add:
                await repo.AddVariantAsync(fileId, variantId, pipeline, cancellationToken);
                break;

            case AddFromSource:
                await repo.AddVariantAsync(fileId, variantId, "source", pipeline, cancellationToken);
                break;

            case TryAdd:
                await repo.TryAddVariantAsync(fileId, variantId, pipeline, cancellationToken);
                break;

            case TryAddFromSource:
                await repo.TryAddVariantAsync(fileId, variantId, "source", pipeline, cancellationToken);
                break;

            case GetOrAdd:
                await repo.GetOrAddVariantAsync(fileId, variantId, pipeline, cancellationToken);
                break;

            case GetOrAddFromSource:
                await repo.GetOrAddVariantAsync(fileId, variantId, "source", pipeline, cancellationToken);
                break;

            case Replace:
                await repo.ReplaceVariantAsync(fileId, variantId, pipeline, cancellationToken);
                break;

            case ReplaceFromSource:
                await repo.ReplaceVariantAsync(fileId, variantId, "source", pipeline, cancellationToken);
                break;

            default:
                await repo.DeleteVariantsAsync(fileId, [variantId], cancellationToken);
                break;
        }
    }
}
