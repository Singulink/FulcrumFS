using System.Text;
using FulcrumFS.Journal;
using FulcrumFS.Utilities;

namespace FulcrumFS;

// The add of a transaction over the owner: the lazy begin, the lock first, the order of the journal and the group, the working directories, and what
// an add that fails leaves (the plan's 5.3 and 5.4).
[PrefixTestClass]
public sealed class RepoTransactionAddTests
{
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    // The lazy begin

    [TestMethod]
    public async Task Begin_DoesNoIo_TakesNoLock_AndEntersNothingInTheJournal()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(open: false);

        var transaction = h.Begin();

        transaction.Journal.ShouldBeNull();
        transaction.EndReason.ShouldBeNull();
        (h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.Owner.SessionCount).ShouldBe((false, false, 0));
        h.Journal.TransactionCount.ShouldBe(0);

        // Ending it does nothing either.
        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        (h.Owner.IsLockHeld, h.Owner.IsTakeInProgress).ShouldBe((false, false));
    }

    [TestMethod]
    public async Task FirstTransactionOfANewInstance_BegunBeforeAnythingOpenedTheRepository_IsNotEndedByItsOwnFirstTake()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(open: false);
        var transaction = h.Begin();

        // The first add takes the lock for the first time, which starts a session, which ends every transaction the journal has in memory. The
        // transaction enters the journal only after that.
        var file = await RepoTransactionTestHarness.AddAsync(transaction);

        (h.Owner.IsLockHeld, h.Owner.SessionCount).ShouldBe((true, 1));
        transaction.EndReason.ShouldBeNull();

        var journal = transaction.Journal;
        journal.ShouldNotBeNull();
        journal.State.ShouldBe(JournalTransactionState.Open);
        h.StateInJournal(journal).ShouldBe(JournalReadState.NotStaged);
        h.AddsOf(journal).ShouldBe([file.Guid]);
        h.ReadMain(file).ShouldBe("content");

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(file).ShouldBeTrue();
    }

    // The order of an add

    [TestMethod]
    public async Task Add_RunsItsPipelineInAReservedWorkingDirectory_WithoutTheJournalAndWithoutTheFilesLock()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var file = FileId.CreateSequential();
        int idsGenerated = 0;
        (int Transactions, int Reserved, int LeftByClearing, int IdsGenerated, bool FileLocked, int Groups) atPipelineEnd = default;

        h.Factory.FileIdHook = () =>
        {
            idsGenerated++;
            return file;
        };

        h.Factory.StepHook = (step, _) =>
        {
            if (step is not RepoTransactionStep.AddPipelineCompleted)
                return;

            // A clearing of the working directory, as a session start and every run make it, leaves what the add has reserved.
            h.Owner.Temp.Clear();

            atPipelineEnd = (
                h.Journal.TransactionCount, h.Owner.Temp.ReservedCount, h.TempEntries().Count, idsGenerated, h.Owner.FileLocks.IsLocked(file.Guid),
                h.GroupCount());
        };

        var added = await RepoTransactionTestHarness.AddAsync(transaction);

        // The new file has no ID until its pipeline has run, and then one.
        atPipelineEnd.ShouldBe((0, 1, 1, 0, false, 0));
        (added, idsGenerated).ShouldBe((file, 1));

        // Once the add is done with its working directory, the directory is gone and its reservation released.
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();
        h.HasGroup(added).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Add_UnderWay_KeepsItsWorkingDirectory_ThroughARunAndASessionStart()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var gate = new RepoOwnerTestHarness.Gate();

        // The pipeline of the variant waits while the result of the main file is in its working directory with nothing open on it, so that only the
        // reservation keeps a clearing from deleting it.
        var pipeline = FileProcessingPipeline.Empty.WithVariant("thumb", new ActingRewriteProcessor(gate.Enter, [9, 9]));
        var add = Task.Run(() => RepoTransactionTestHarness.AddAsync(transaction, pipeline: pipeline));
        gate.WaitUntilReached();

        string underWay = h.TempEntries().ShouldHaveSingleItem();

        // An entry that nothing has reserved any more is cleared each time.
        LeaveEntry();
        (await h.RunAsync()).TempEntriesLeft.ShouldBe(0);
        h.TempEntries().ShouldBe([underWay]);

        LeaveEntry();
        await h.EndSessionAndTakeAgainAsync();
        h.Owner.SessionCount.ShouldBe(2);
        h.TempEntries().ShouldBe([underWay]);

        gate.Open();
        var file = await add;

        h.ReadMain(file).ShouldBe("content");
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();

        void LeaveEntry()
        {
            using var left = h.Owner.Temp.Reserve(Guid.NewGuid());
            left.Path.Create();
            File.WriteAllText(left.Path.CombineFile("1.txt", PathOptions.None).PathExport, "left by an add");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Add_ThatEndedAndCouldNotRemoveItsWorkingDirectory_LeavesItToTheNextRunOrSessionStart(bool sessionStart)
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        FileStream? held = null;

        // Something of the pipeline still has a file open in the working directory when the add ends, as a process that has not exited has.
        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.AddPipelineCompleted)
            {
                var directory = h.Repo.Layout.TempDirectory.CombineDirectory(h.TempEntries().ShouldHaveSingleItem(), PathOptions.None);
                held = directory.CombineFile("held.tmp", PathOptions.None).OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
        };

        FileId file;

        try
        {
            file = await RepoTransactionTestHarness.AddAsync(transaction);
            h.TempEntries().Count.ShouldBe(1);
            h.Owner.Temp.ReservedCount.ShouldBe(0);
        }
        finally
        {
            held?.Dispose();
        }

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        if (sessionStart)
            await h.EndSessionAndTakeAgainAsync();
        else
            (await h.RunAsync()).TempEntriesLeft.ShouldBe(0);

        h.TempEntries().ShouldBeEmpty();
        h.ReadMain(file).ShouldBe("content");
    }

    [TestMethod]
    public async Task Add_ListsTheFileInTheJournal_BeforeTheGroupExists_UnderTheFilesLock()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        (string Lines, long Flushed, bool HasGroup, bool FileLocked, JournalFilePhase? Phase) atLine = default;
        var listed = Guid.Empty;

        h.Factory.StepHook = (step, adding) =>
        {
            if (step is not RepoTransactionStep.AddLineConfirmed)
                return;

            var journal = adding.Journal!;
            listed = h.AddsOf(journal)[^1];

            // The line is on disk: the segment was flushed up to its end, which is the end of the line.
            long unflushed;

            using (var held = journal.Session.EnterLock())
                unflushed = held.ActiveSegment.Length - held.ActiveSegment.FlushedLength;

            atLine = (
                h.KindsOf(journal),
                unflushed,
                h.Repo.HasGroup(listed),
                h.Owner.FileLocks.IsLocked(listed),
                h.Journal.TryGetFileStatus(listed, out var status) ? status.Phase : null);
        };

        var added = await RepoTransactionTestHarness.AddAsync(transaction);

        added.Guid.ShouldBe(listed);
        atLine.ShouldBe(("A", 0, false, true, JournalFilePhase.Open));

        // The file's lock is held until the add returns, and no longer.
        h.Owner.FileLocks.IsLocked(added.Guid).ShouldBeFalse();
    }

    [TestMethod]
    [DoNotParallelize] // DurableIO.Observer is process-wide.
    public async Task Add_FlushesTheLineFirst_ThenEachDataFileAtItsDestination_ThenTheDirectoriesUpToTheFilesDirectory()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var layout = h.Repo.Layout;
        string root = h.Repo.BaseDirectory.PathExport;
        var flushed = new List<string>();
        var flushedDirectories = new List<string>();

        var pipeline = FileProcessingPipeline.Empty.WithVariant("thumb", new FileProcessingPipeline(new RewriteProcessor([9, 9])));

        DurableIO.Observer = path =>
        {
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                flushed.Add(path);
        };

        DurableIO.WindowsDirectoryObserver = path =>
        {
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                flushedDirectories.Add(path);
        };

        FileId file;

        try
        {
            file = await RepoTransactionTestHarness.AddAsync(transaction, pipeline: pipeline);
        }
        finally
        {
            DurableIO.Observer = null;
            DurableIO.WindowsDirectoryObserver = null;
        }

        var group = layout.GetGroupDirectory(file.Guid);
        string segment;

        using (var held = transaction.Journal!.Session.EnterLock())
            segment = held.ActiveSegment.File.PathExport;

        string[] expected =
        [
            segment,
            group.CombineFile("$main.txt").PathExport,
            group.CombineFile("thumb.txt").PathExport,
            group.PathExport,
            group.ParentDirectory!.PathExport,
            group.ParentDirectory!.ParentDirectory!.PathExport,
            layout.FilesDirectory.PathExport,
        ];

        // The line is flushed before anything of the group is, and nothing in the working directory is flushed at all.
        flushed.ShouldBe(expected);

        // On Windows the flushes of the data files have covered the directories, which are not flushed themselves.
        flushedDirectories.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_WithVariants_StoresDataFilesAndAliasesUnderTheirGenerationZeroNames()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        // A pipeline whose processor reports no changes, with nothing set on it: a variant that it leaves unchanged is always an alias.
        static FileProcessingPipeline Alias() => new(new NoChangeCountingProcessor());

        // A data variant with an alias under it, and an alias of the main file with an alias under it, which names the main file too: an alias
        // never names another alias.
        var pipeline = FileProcessingPipeline.Empty
            .WithVariant("thumb", new FileProcessingPipeline(new RewriteProcessor([9, 9])).WithVariant("thumbsame", Alias()))
            .WithVariant("same", Alias().WithVariant("samesame", Alias()));

        var stream = new MemoryStream(Encoding.UTF8.GetBytes("content"));
        var result = await transaction.AddAsync(stream, ".TXT", leaveOpen: false, pipeline);

        var group = h.Repo.Layout.GetGroupDirectory(result.FileId.Guid);
        string main = group.CombineFile("$main.txt").PathExport;
        string thumb = group.CombineFile("thumb.txt").PathExport;

        group.GetChildEntries().Select(e => e.Name).Order(StringComparer.Ordinal).ShouldBe(
            ["$main.txt", "same.$main.txt.alias", "samesame.$main.txt.alias", "thumb.txt", "thumbsame.thumb.txt.alias"]);

        new FileInfo(group.CombineFile("same.$main.txt.alias").PathExport).Length.ShouldBe(0);

        // The result gives each variant by the data file it resolves to, with its size.
        (result.MainFile.VariantId, result.MainFile.Path.PathExport, result.MainFile.Length).ShouldBe((null, main, 7));

        result.VariantFiles.Select(v => (v.VariantId, v.Path.PathExport, v.Length)).ShouldBe(
            [("thumb", thumb, 2), ("thumbsame", thumb, 2), ("same", main, 7), ("samesame", main, 7)]);

        // One line for the file, whatever its variants.
        h.AddsOf(transaction.Journal!).ShouldBe([result.FileId.Guid]);
        h.KindsOf(transaction.Journal!).ShouldBe("A");
        h.TempEntries().ShouldBeEmpty();
        h.Owner.Temp.ReservedCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Add_VariantsWhosePipelinesMakeNoChanges_AreAliases_WithOrWithoutProcessors_AndTheVariantsUnderThemRunAgainstTheUnchangedSource()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        // 'empty' has no processors and 'same' one that reports no changes, with nothing set on either pipeline. Under 'same', 'longer' makes data of its
        // own from what 'same' resolves to, the main file, with 'longersame' under it that changes nothing.
        var pipeline = FileProcessingPipeline.Empty
            .WithVariant("empty", new FileProcessingPipeline())
            .WithVariant("same", new NoChangeCountingProcessor().WithVariant(
                "longer", new AppendingProcessor("!"u8.ToArray()).WithVariant("longersame", new NoChangeCountingProcessor())));

        var stream = new MemoryStream(Encoding.UTF8.GetBytes("content"));
        var result = await transaction.AddAsync(stream, ".TXT", leaveOpen: false, pipeline);

        var group = h.Repo.Layout.GetGroupDirectory(result.FileId.Guid);
        string main = group.CombineFile("$main.txt").PathExport;
        string longer = group.CombineFile("longer.txt").PathExport;

        group.GetChildEntries().Select(e => e.Name).Order(StringComparer.Ordinal).ShouldBe(
            ["$main.txt", "empty.$main.txt.alias", "longer.txt", "longersame.longer.txt.alias", "same.$main.txt.alias"]);

        File.ReadAllText(longer).ShouldBe("content!");

        result.VariantFiles.Select(v => (v.VariantId, v.Path.PathExport, v.Length)).ShouldBe(
            [("empty", main, 7), ("same", main, 7), ("longer", longer, 8), ("longersame", longer, 8)]);

        h.TempEntries().ShouldBeEmpty();
        h.Owner.Temp.ReservedCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Add_DoesNotUseTheResultOfAVariantPipelineThatReportsNoChanges_NorItsExtension()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        var pipeline = FileProcessingPipeline.Empty.WithVariant(
            "same", new ExtensionChangingProcessor(".other", hasChanges: false).WithVariant("longer", new AppendingProcessor("!"u8.ToArray())));

        var result = await transaction.AddAsync(new MemoryStream("content"u8.ToArray()), ".txt", leaveOpen: false, pipeline);
        var group = h.Repo.Layout.GetGroupDirectory(result.FileId.Guid);

        group.GetChildEntries().Select(e => e.Name).Order(StringComparer.Ordinal).ShouldBe(["$main.txt", "longer.txt", "same.$main.txt.alias"]);
        File.ReadAllText(group.CombineFile("longer.txt").PathExport).ShouldBe("content!");
        h.Owner.Temp.ReservedCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Add_ClosesAStreamThatAnUnchangedVariantLeftOpenOnTheMainFile_BeforeItStoresTheFiles()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        var pipeline = FileProcessingPipeline.Empty.WithVariant("same", new NoChangeOpenStreamProcessor());
        var file = await RepoTransactionTestHarness.AddAsync(transaction, pipeline: pipeline);

        h.Repo.Layout.GetGroupDirectory(file.Guid).GetChildEntries().Select(e => e.Name).Order(StringComparer.Ordinal).ShouldBe(
            ["$main.txt", "same.$main.txt.alias"]);

        h.ReadMain(file).ShouldBe("content");
    }

    [TestMethod]
    [DataRow(".alias")]
    [DataRow(".del")]
    [DataRow(".rebase")]
    public async Task Add_OfAVariantWithTheExtensionOfARepositoryEntry_IsRefused_AndLeavesNothing_ButTheMainFileMayHaveIt(string extension)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var processor = new ExtensionChangingProcessor(extension, hasChanges: true);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => RepoTransactionTestHarness.AddAsync(transaction, pipeline: FileProcessingPipeline.Empty.WithVariant("thumb", processor)));

        // The new file has no ID that the message could name.
        ex.Message.ShouldBe(
            $"Variant 'thumb' of the new file cannot be added with the extension '{extension}', which the repository uses for its own entries.");

        h.GroupCount().ShouldBe(0);
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();

        var file = await RepoTransactionTestHarness.AddAsync(transaction, pipeline: processor.ToPipeline());

        h.Repo.Layout.GetGroupDirectory(file.Guid).GetChildEntries().Select(e => e.Name).ShouldBe(["$main" + extension]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Add_WhoseMainPipelineMakesNoChanges_StoresTheSourceAsTheMainFile_InTheStoreMode_WhichIsTheDefault(bool withProcessor)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        var pipeline = withProcessor ? new NoChangeCountingProcessor().ToPipeline() : new FileProcessingPipeline();

        pipeline.UnchangedMainSourceMode.ShouldBe(UnchangedMainSourceMode.Store);

        var file = await RepoTransactionTestHarness.AddAsync(transaction, pipeline: pipeline);

        h.Repo.Layout.GetGroupDirectory(file.Guid).GetChildEntries().Select(e => e.Name).ShouldBe(["$main.txt"]);
        h.ReadMain(file).ShouldBe("content");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Add_WhoseMainPipelineMakesNoChanges_InTheThrowMode_ThrowsFileSourceUnchanged_AndLeavesNothing(bool withProcessor)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        bool hasVariantRun = false;
        var variant = new ActingRewriteProcessor(() => hasVariantRun = true, [1]);

        var pipeline = withProcessor
            ? new NoChangeCountingProcessor().ToPipeline(unchangedMainSourceMode: UnchangedMainSourceMode.Throw).WithVariant("thumb", variant)
            : new FileProcessingPipeline() { UnchangedMainSourceMode = UnchangedMainSourceMode.Throw }.WithVariant("thumb", variant);

        var ex = await Should.ThrowAsync<FileSourceUnchangedException>(() => RepoTransactionTestHarness.AddAsync(transaction, pipeline: pipeline));
        ex.Message.ShouldBe("File processing did not result in any changes to the source file.");

        // Before the line of the add and before the variants run: the transaction is as it was, and goes on.
        hasVariantRun.ShouldBeFalse();
        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();
        h.Repo.ReadJournal().Lines.ShouldBeEmpty();
        h.GroupCount().ShouldBe(0);
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();

        // A pipeline in the mode that changes the source stores it.
        var changing = new RewriteProcessor("changed"u8.ToArray()).ToPipeline(unchangedMainSourceMode: UnchangedMainSourceMode.Throw);
        var file = await RepoTransactionTestHarness.AddAsync(transaction, pipeline: changing);

        h.ReadMain(file).ShouldBe("changed");
    }

    [TestMethod]
    public async Task Add_WhoseVariantProcessorThrowsFileSourceUnchangedItself_FailsWithIt_AndLeavesNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        // A processor reports no changes through its result: one that throws the exception fails the add, as any failure of a processor does.
        var pipeline = FileProcessingPipeline.Empty.WithVariant("thumb", new UnchangedThrowingProcessor());

        await Should.ThrowAsync<FileSourceUnchangedException>(() => RepoTransactionTestHarness.AddAsync(transaction, pipeline: pipeline));

        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();
        h.GroupCount().ShouldBe(0);
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_FromAFileStream_TakesTheExtensionFromItsName()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var source = h.Repo.Root.CombineFile("source.DAT", PathOptions.None);
        File.WriteAllText(source.PathExport, "from a file");

        var stream = new FileStream(source.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = await transaction.AddAsync(stream, leaveOpen: false, RepoTransactionTestHarness.Pipeline);

        result.MainFile.Extension.ShouldBe(".dat");
        File.ReadAllText(result.MainFile.Path.PathExport).ShouldBe("from a file");
        stream.CanRead.ShouldBeFalse();

        // The source is copied into the working directory, never moved out of where it was.
        File.ReadAllText(source.PathExport).ShouldBe("from a file");
        h.TempEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_PipelineThatNamesAVariantTwice_ThrowsBeforeAnythingIsReserved()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        var pipeline = FileProcessingPipeline.Empty
            .WithVariant("a", FileProcessingPipeline.Empty.WithVariant("b", FileProcessingPipeline.Empty))
            .WithVariant("c", FileProcessingPipeline.Empty.WithVariant("b", FileProcessingPipeline.Empty));

        await Should.ThrowAsync<ArgumentException>(() => RepoTransactionTestHarness.AddAsync(transaction, pipeline: pipeline));

        transaction.Journal.ShouldBeNull();
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_PipelineThatDeclaresAVariantWithAnIdLongerThanANewVariantCanHave_ThrowsBeforeAnythingIsReserved_AtAnyDepth()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        string longest = new('a', RepoVariants.MaxVariantIdLength);
        string tooLong = longest + "a";

        var ex = await Should.ThrowAsync<ArgumentException>(() => RepoTransactionTestHarness.AddAsync(
            transaction, pipeline: FileProcessingPipeline.Empty.WithVariant(tooLong, FileProcessingPipeline.Empty)));

        ex.ParamName.ShouldBe("pipeline");
        ex.Message.ShouldBe($"The ID of a new variant can have at most 100 characters, and '{tooLong}' has 101. (Parameter 'pipeline')");

        // One that a retirement could not even name, declared under another variant.
        var nested = FileProcessingPipeline.Empty.WithVariant(
            "thumb", FileProcessingPipeline.Empty.WithVariant(new string('b', TouchMarker.MaxVariantIdLength + 12), FileProcessingPipeline.Empty));

        (await Should.ThrowAsync<ArgumentException>(() => RepoTransactionTestHarness.AddAsync(transaction, pipeline: nested))).ParamName.ShouldBe("pipeline");

        transaction.Journal.ShouldBeNull();
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();

        // The longest that a new variant can have is added.
        await RepoTransactionTestHarness.AddAsync(transaction, pipeline: FileProcessingPipeline.Empty.WithVariant(longest, FileProcessingPipeline.Empty));
    }

    [TestMethod]
    [DataRow(false, 7)]
    [DataRow(true, 4)]
    public async Task Add_MakesTheFileIdAsTheSettingSays(bool secure, int expectedVersion)
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();
        await using var owner = repo.NewOwner();
        var options = new RepoTransactionOptions { FileIdMode = secure ? FileIdMode.Secure : FileIdMode.Sequential };
        var transaction = new RepoTransactionFactory(owner, options).Begin();

        var file = await RepoTransactionTestHarness.AddAsync(transaction);

        // A sequential ID is a version 7 UUID, which carries its time, and a secure one is a random version 4 UUID.
        file.Guid.Version.ShouldBe(expectedVersion);
        repo.HasGroup(file.Guid).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Add_SequentialIds_GoByTheOrderInWhichTheFilesWereStored_AndNotByWhenTheirAddsBegan()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (slow, quick) = (h.Begin(), h.Begin());
        FileId? storedFirst = null;

        // Another add begins and ends while the pipeline of this one runs.
        var pipeline = new FileProcessingPipeline(new ActingRewriteProcessor(
            () => storedFirst = RepoTransactionTestHarness.AddAsync(quick).GetAwaiter().GetResult(), [1]));

        var storedLast = await RepoTransactionTestHarness.AddAsync(slow, pipeline: pipeline);

        storedFirst.ShouldNotBeNull();
        storedLast.ToOrderedBytes().AsSpan().SequenceCompareTo(storedFirst.ToOrderedBytes()).ShouldBeGreaterThan(0);
    }

    // The source stream

    [TestMethod]
    public async Task Add_ClosesTheStream_WhetherItSucceedsOrFails_UnlessItIsLeftOpen()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var succeeded = new MemoryStream([1]);
        await transaction.AddAsync(succeeded, ".bin", leaveOpen: false, RepoTransactionTestHarness.Pipeline);
        succeeded.CanRead.ShouldBeFalse();

        var failed = new MemoryStream([1]);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await transaction.AddAsync(failed, ".bin", leaveOpen: false, RepoTransactionTestHarness.Pipeline, cancellation.Token));

        failed.CanRead.ShouldBeFalse();

        var leftOpen = new MemoryStream([1]);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await transaction.AddAsync(leftOpen, ".bin", leaveOpen: true, RepoTransactionTestHarness.Pipeline, cancellation.Token));

        await transaction.AddAsync(leftOpen, ".bin", leaveOpen: true, RepoTransactionTestHarness.Pipeline);
        leftOpen.CanRead.ShouldBeTrue();
    }

    // The lock first

    [TestMethod]
    public async Task Add_WhenTheLockCannotBeHad_ThrowsBeforeThePipelineRuns()
    {
        // The base directory holds no repository, which is what a volume that is away looks like.
        var repo = new RepoOwnerTestHarness();
        await using var owner = repo.NewOwner(accessWait: _shortWait);
        await using var h = RepoTransactionTestHarness.For(repo, owner);
        var transaction = h.Begin();
        var processor = new NoChangeCountingProcessor();
        var stream = new MemoryStream([1]);

        await Should.ThrowAsync<TimeoutException>(async () =>
            await transaction.AddAsync(stream, ".bin", leaveOpen: false, new FileProcessingPipeline(processor)));

        processor.InvocationCount.ShouldBe(0);
        stream.CanRead.ShouldBeFalse();
        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();
        repo.BaseDirectory.GetChildEntries().ShouldBeEmpty();
    }

    // The end of a session

    [TestMethod]
    public async Task Add_SessionEndedWhileThePipelineRan_TheTransactionHasEndedWithIt_AndTheAddCreatesNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, first) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.AddPipelineCompleted)
                h.EndSession();
        };

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(() => RepoTransactionTestHarness.AddAsync(transaction, "second"));

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);

        // The add is an operation of the application, so it made the take, which started a session. That session start read the lines of the
        // transaction and rolled it back. The add in flight removed nothing but its own working directory.
        h.Owner.SessionCount.ShouldBe(2);
        journal.State.ShouldBe(JournalTransactionState.Abandoned);
        h.StateInJournal(journal).ShouldBe(JournalReadState.Ended);
        h.HasGroup(first).ShouldBeFalse();
        h.GroupCount().ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task Add_SessionEndedWhileThePipelineRan_FirstAddOfTheBatch_GoesOnInTheNewSession()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.AddPipelineCompleted)
                h.EndSession();
        };

        // The transaction had not entered the journal, so it had nothing in the session that ended, and its working directory has a name that
        // is never used twice and was reserved through the clearing of the session start.
        var file = await RepoTransactionTestHarness.AddAsync(transaction);

        h.Owner.SessionCount.ShouldBe(2);
        transaction.EndReason.ShouldBeNull();
        transaction.Journal!.Session.ShouldBeSameAs(h.Owner.JournalSession);
        h.StateInJournal(transaction.Journal).ShouldBe(JournalReadState.NotStaged);
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.ReadMain(file).ShouldBe("content");
    }

    [TestMethod]
    public async Task Add_WhoseLineIsNotConfirmed_BecauseTheInstanceIsNoLongerTheOwner_HasEndedWithItsSession_AndCreatesNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, first) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();

        // The instance has lost the lock and has not noticed: the check that the confirmed flush of the add's line makes is the first to find out.
        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.AddPipelineCompleted)
                RepoOwnerTestHarness.FailNextProbe(h.Owner);
        };

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(() => RepoTransactionTestHarness.AddAsync(transaction, "second"));

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        (journal.Session.IsEnded, h.Owner.IsLockHeld, h.Owner.SessionCount).ShouldBe((true, false, 1));
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);

        // The line of the second add is in the journal, and nothing was created for it. Nothing of the first was removed here either: the
        // library rolls nothing back by itself, and no take was made. The next session start rolls the transaction back.
        h.KindsOf(journal).ShouldBe("AA");
        h.GroupCount().ShouldBe(1);
        h.HasGroup(first).ShouldBeTrue();
        h.TempEntries().ShouldBeEmpty();

        // Every later call says the same, and a rollback does nothing and makes no take.
        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => RepoTransactionTestHarness.AddAsync(transaction))).Reason
            .ShouldBe(RepoTransactionEndReason.SessionEnded);

        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        (h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.Owner.SessionCount).ShouldBe((false, false, 1));
        h.HasGroup(first).ShouldBeTrue();

        // The application's next operation makes the take, and its session start rolls the transaction back.
        await h.Owner.EnsureLockAsync();

        h.GroupCount().ShouldBe(0);
        h.StateInJournal(journal).ShouldBe(JournalReadState.Ended);
    }

    [TestMethod]
    public async Task Add_OnATransactionWhoseSessionHasEnded_Throws_BeforeThePipelineRuns_AndMakesNoTake()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, first) = await h.OpenTransactionAsync();
        var processor = new NoChangeCountingProcessor();

        h.EndSession();

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(
            () => RepoTransactionTestHarness.AddAsync(transaction, pipeline: new FileProcessingPipeline(processor)));

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        processor.InvocationCount.ShouldBe(0);

        // An operation of a transaction of an ended session fails, and the application's next operation makes the take. Until then what the
        // transaction added is still there.
        (h.Owner.IsLockHeld, h.Owner.SessionCount).ShouldBe((false, 1));
        h.HasGroup(first).ShouldBeTrue();
        h.TempEntries().ShouldBeEmpty();

        var next = h.Begin();
        var added = await RepoTransactionTestHarness.AddAsync(next);

        h.Owner.SessionCount.ShouldBe(2);
        h.HasGroup(first).ShouldBeFalse();
        h.HasGroup(added).ShouldBeTrue();
    }

    // A new file ID that turns out to be taken

    [TestMethod]
    public async Task Add_NewFileIdWhoseLockIsHeld_FailsTheAdd_BeforeTheFileEntersTheJournal()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        KeyLockHolder? other = null;
        var taken = FileId.CreateSequential();

        h.Factory.FileIdHook = () => taken;

        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.AddPipelineCompleted)
                other = KeyLockHolder.Lock(h.Owner, taken.Guid);
        };

        var watch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var ex = await Should.ThrowAsync<IOException>(() => RepoTransactionTestHarness.AddAsync(transaction));
            ex.Message.ShouldContain("already in use");
        }
        finally
        {
            other?.Dispose();
        }

        // The lock is taken only if it is free: the add does not wait for the other file.
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));

        // The transaction entered the journal for this add and left it again, having nothing in it.
        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
        h.Repo.ReadJournal().Lines.ShouldBeEmpty();
        h.HasGroup(taken).ShouldBeFalse();
        h.TempEntries().ShouldBeEmpty();

        h.Factory.StepHook = null;
        h.Factory.FileIdHook = null;
        h.HasGroup(await RepoTransactionTestHarness.AddAsync(transaction)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Add_NewFileIdWhoseGroupExists_FailsTheAdd_AndLeavesTheOtherFilesGroupAlone()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, first) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var taken = FileId.CreateSequential();
        var othersMain = RepoOwnerTestHarness.CreateGroup(h.Repo.Layout, taken.Guid);

        h.Factory.FileIdHook = () => taken;

        var ex = await Should.ThrowAsync<IOException>(() => RepoTransactionTestHarness.AddAsync(transaction, "second"));

        ex.Message.ShouldContain("already in use");

        // Checked before the line: neither the add's clean-up nor the rollback of the transaction touches the other file's group.
        h.AddsOf(journal).ShouldBe([first.Guid]);
        h.Journal.TryGetFileStatus(taken.Guid, out _).ShouldBeFalse();
        transaction.EndReason.ShouldBeNull();

        await transaction.RollbackAsync();

        othersMain.Exists.ShouldBeTrue();
        h.HasGroup(first).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Add_NewFileIdThatAnUnfinishedTransactionLists_FailsTheAdd_AndLeavesThatTransactionAlone()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var taken = FileId.CreateSequential();

        // Another transaction added a file under this ID and its group is gone again, as after an add that was discarded: the line is left.
        var other = h.Journal.Begin();
        (await h.Journal.AddAsync(other, taken.Guid)).ShouldBe(JournalAddResult.Added);

        h.Factory.FileIdHook = () => taken;

        var ex = await Should.ThrowAsync<IOException>(() => RepoTransactionTestHarness.AddAsync(transaction));

        ex.Message.ShouldContain("already in use");
        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();
        h.HasGroup(taken).ShouldBeFalse();
        h.Journal.TryGetFileStatus(taken.Guid, out var status).ShouldBeTrue();
        status.TransactionId.ShouldBe(other.TransactionId);
        h.AddsOf(other).ShouldBe([taken.Guid]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Add_GroupThatAppearsUnderTheNewIdAfterTheLook_FailsTheAdd_AndLeavesThatGroupAsItWas(bool sameName)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        string othersName = sameName ? "$main.txt" : "$main.bin";
        IAbsoluteDirectoryPath? othersGroup = null;
        FileId? taken = null;

        h.Factory.StepHook = (step, adding) =>
        {
            if (step is not RepoTransactionStep.AddLineConfirmed)
                return;

            // Another process in the repository creates a file under the same ID once this add has looked and found none. The add finds out
            // from its move, which is made before it creates anything.
            taken = new FileId(h.AddsOf(adding.Journal!)[^1]);
            othersGroup = h.Repo.Layout.GetGroupDirectory(taken.Guid);
            othersGroup.Create();
            File.WriteAllText(othersGroup.CombineFile(othersName, PathOptions.None).PathExport, "the other file");
        };

        var ex = await Should.ThrowAsync<IOException>(() => RepoTransactionTestHarness.AddAsync(transaction));

        ex.Message.ShouldContain("already in use");

        // The other file's group is as it was: nothing was put into it, and the add's clean-up did not remove it.
        othersGroup!.GetChildEntries().Select(e => e.Name).ShouldBe([othersName]);
        File.ReadAllText(othersGroup.CombineFile(othersName, PathOptions.None).PathExport).ShouldBe("the other file");
        h.TempEntries().ShouldBeEmpty();
        h.Owner.FileLocks.IsLocked(taken!.Guid).ShouldBeFalse();
        transaction.EndReason.ShouldBeNull();
    }

    // An add that fails

    [TestMethod]
    public async Task Add_PipelineFails_LeavesNothing_HasNotEnteredTheJournal_AndGeneratesNoFileId()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        bool idGenerated = false;

        h.Factory.FileIdHook = () =>
        {
            idGenerated = true;
            return FileId.CreateSequential();
        };

        var failure = new InvalidOperationException("The processor failed.");
        var pipeline = new FileProcessingPipeline(new ActingRewriteProcessor(() => throw failure, [1]));

        (await Should.ThrowAsync<FileProcessingException>(() => RepoTransactionTestHarness.AddAsync(transaction, pipeline: pipeline)))
            .InnerException.ShouldBeSameAs(failure);

        idGenerated.ShouldBeFalse();
        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();
        h.Journal.TransactionCount.ShouldBe(0);
        h.Repo.ReadJournal().Lines.ShouldBeEmpty();
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_WhoseLineCannotBeAppended_EndsTheSession_AndTheTransactionWithIt_AndNothingIsCreated()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        RepoOwnerTestHarness.FailJournalAppends(h.Owner);

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(() => RepoTransactionTestHarness.AddAsync(transaction));

        // One response to every fault: the session ends, and a transaction does not outlive its session.
        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        ex.InnerException.ShouldBeOfType<IOException>().Message.ShouldBe("The volume is full.");
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        h.Owner.IsLockHeld.ShouldBeFalse();
        h.Journal.FileCount.ShouldBe(0);
        h.GroupCount().ShouldBe(0);
        h.TempEntries().ShouldBeEmpty();

        // The object is finished: the unit of work is run again on a new transaction, whose first operation makes the take.
        await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ => Task.CompletedTask));

        var next = h.Begin();

        h.HasGroup(await RepoTransactionTestHarness.AddAsync(next)).ShouldBeTrue();
        h.Owner.SessionCount.ShouldBe(2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Add_FailsAfterItsLine_RemovesTheGroupAtOnce_AndTheTransactionIsStillUsable(bool filesMoved)
    {
        // Before the group is created, and once its files are in it.
        var where = filesMoved ? RepoTransactionStep.AddFilesMoved : RepoTransactionStep.AddLineConfirmed;
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, first) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var failed = Guid.Empty;
        h.Owner.TakeRunDue();

        h.Factory.StepHook = (step, adding) =>
        {
            if (step == where)
            {
                failed = h.AddsOf(journal)[^1];
                throw new IOException("The volume failed.");
            }
        };

        var ex = await Should.ThrowAsync<IOException>(() => RepoTransactionTestHarness.AddAsync(transaction, "second"));

        ex.Message.ShouldBe("The volume failed.");
        h.Repo.HasGroup(failed).ShouldBeFalse();
        h.TempEntries().ShouldBeEmpty();
        h.Owner.FileLocks.IsLocked(failed).ShouldBeFalse();

        // Its line stays in the journal, where it means nothing once the group is gone, the file has left the set, and no deletion is recorded
        // for it.
        transaction.EndReason.ShouldBeNull();
        h.AddsOf(journal).ShouldBe([first.Guid, failed]);
        h.Journal.TryGetFileStatus(failed, out _).ShouldBeFalse();
        (journal.HasDeletions, h.Owner.RunDue).ShouldBe((false, RepoRunDue.None));

        h.Factory.StepHook = null;
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.KindsOf(journal).ShouldBe("AASC");
        h.HasGroup(first).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Add_FailsAfterItsLine_AndTheGroupCannotBeRemoved_GetsTheDeleteMarker_AndTheTransactionRecordsADeletion()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var failed = Guid.Empty;
        h.Owner.TakeRunDue();

        h.Factory.StepHook = (step, adding) =>
        {
            if (step is RepoTransactionStep.AddFilesMoved)
            {
                failed = h.AddsOf(adding.Journal!)[^1];
                throw new IOException("The flush failed.");
            }
        };

        // Something has a file of the group open, so its directory cannot be renamed.
        h.Owner.Groups.MovingHook = _ => throw new IOException("A file in the group is open.");

        await Should.ThrowAsync<IOException>(() => RepoTransactionTestHarness.AddAsync(transaction));

        var journal = transaction.Journal;
        journal.ShouldNotBeNull();

        // No reader finds the file, and the group goes through a run like any other deletion when the transaction commits. The file stays in
        // the set until the transaction is finished, so that a rollback would remove it.
        h.Owner.Groups.GetState(failed).ShouldBe(RepoGroupState.PendingDeletion);
        (journal.HasDeletions, journal.PendingDeletionCount).ShouldBe((true, 1));
        h.Journal.TryGetFileStatus(failed, out _).ShouldBeTrue();
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);
        transaction.EndReason.ShouldBeNull();

        h.Factory.StepHook = null;
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        h.KindsOf(journal).ShouldBe("ADSC");
        h.AddsOf(journal).ShouldBe([failed]);
        h.DeletionsOf(journal).ShouldBe([failed]);
        h.Journal.TryGetFileStatus(failed, out _).ShouldBeFalse();
    }

    // Holds the in-process lock of a file as another operation of the instance would, on a thread of its own: the lock is not one that the thread
    // that holds it can take again.
    private sealed class KeyLockHolder : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly Task _holding;

        private KeyLockHolder(RepoOwner owner, Guid fileGuid)
        {
            var taken = new ManualResetEventSlim();

            _holding = Task.Run(() =>
            {
                using (owner.FileLocks.Lock(fileGuid))
                {
                    taken.Set();
                    _release.Wait(RepoOwnerTestHarness.Timeout);
                }
            });

            taken.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
        }

        public static KeyLockHolder Lock(RepoOwner owner, Guid fileGuid) => new(owner, fileGuid);

        public void Dispose()
        {
            _release.Set();
            _holding.Wait(RepoOwnerTestHarness.Timeout);
        }
    }
}
