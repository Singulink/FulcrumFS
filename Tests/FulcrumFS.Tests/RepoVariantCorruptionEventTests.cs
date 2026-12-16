using static FulcrumFS.RepoVariantsTestHarness;

namespace FulcrumFS;

// The corruption that a variant operation finds in the slots that it reads, which is the operation's own event (the plan's 15.1 rule 4): raised at
// its end, after what the owner has queued, each damage once and to each subscriber on its own; nothing of it is queued; what a handler throws comes
// out of an operation that succeeded, which stands all the same, and is listed in the next run's result for one that failed with its own exception.
[PrefixTestClass]
public sealed class RepoVariantCorruptionEventTests
{
    private const string Add = "add";
    private const string TryAdd = "try add";
    private const string GetOrAdd = "get or add";

    [TestMethod]
    [DataRow(Add)]
    [DataRow(TryAdd)]
    [DataRow(GetOrAdd)]
    public async Task Add_IntoDamagedSlots_RaisesEachDamageOnce_AfterWhatIsQueued_AndQueuesNothing(string form)
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var raised = new List<RepoCorruptionInfo>();

        h.WriteEntry(file, "thumb.gone.txt.alias");
        h.WriteEntry(file, "small.x.alias");

        h.Owner.Events.CorruptionDetected = raised.Add;
        h.Owner.ReportDamagedLostFile(NewLostName(h));

        (await AddInFormAsync(h, form, file, "thumb", DataWith("thumb", ("small", Alias())))).ShouldNotBeNull().Count.ShouldBe(2);

        raised.Select(n => n.Kind).ShouldBe([RepoCorruptionKind.DamagedJournalFile, RepoCorruptionKind.DanglingAlias, RepoCorruptionKind.MalformedAlias]);
        raised.Skip(1).Select(Describe).ShouldBe([
            Describe(new RepoGroupDamage(
                RepoGroupDamageKind.DanglingAlias, file, "thumb", "thumb.gone.txt.alias", SourceVariantId: "gone", SourceExtension: ".txt")),
            Describe(new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, file, "small", "small.x.alias")),
        ]);

        // The broken aliases were superseded by the next generation, and the tidy of the add removed them.
        h.Entries(file).ShouldBe(["$main.txt", "small@1.thumb@1.txt.alias", "thumb@1.txt"]);
        (h.Owner.NoticeCount, h.Owner.Events.WaitingExceptionCount).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task Add_FromADamagedSource_FailsAsFormatVersion2Does_AndRaisesTheDamage()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var raised = new List<RepoCorruptionInfo>();

        h.WriteEntry(file, "dangling.gone.txt.alias");
        h.WriteEntry(file, "broken.x.alias");
        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.$main.txt.alias");

        h.Owner.Events.CorruptionDetected = raised.Add;

        (await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "thumb", source: "dangling")))
            .Message.ShouldContain("alias points to missing data file");
        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "thumb", source: "broken"));
        (await Should.ThrowAsync<RepoCorruptedException>(() => h.AddAsync(file, "thumb", source: "twice")))
            .Message.ShouldStartWith($"Multiple data files found for 'twice' in file group of file ID '{file}'");

        h.WriteEntry(file, "$main.jpg");

        (await Should.ThrowAsync<RepoCorruptedException>(() => h.AddAsync(file, "thumb")))
            .Message.ShouldStartWith($"Multiple data files found for '$main' in file group of file ID '{file}'");

        raised.Select(d => (d.Kind, d.FileId, d.VariantId)).ShouldBe([
            (RepoCorruptionKind.DanglingAlias, file, "dangling"),
            (RepoCorruptionKind.MalformedAlias, file, "broken"),
            (RepoCorruptionKind.DuplicateVariantEntry, file, "twice"),
            (RepoCorruptionKind.DuplicateVariantEntry, file, null),
        ]);

        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldNotContain(n => n.StartsWith("thumb", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(Add)]
    [DataRow(TryAdd)]
    [DataRow(GetOrAdd)]
    public async Task Add_OfAVariantWithTwoEntries_FailsBeforeAnythingIsWritten_AndRaisesTheDamage(string form)
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var raised = new List<RepoCorruptionInfo>();

        h.WriteEntry(file, "thumb.txt");
        h.WriteEntry(file, "thumb.$main.txt.alias");

        h.Owner.Events.CorruptionDetected = raised.Add;

        await Should.ThrowAsync<RepoCorruptedException>(() => AddInFormAsync(h, form, file, "thumb", Data()));

        raised.Select(Describe).ShouldBe([
            Describe(new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, file, "thumb", "thumb.$main.txt.alias", "thumb.txt")),
        ]);
        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldBe(["$main.txt", "thumb.$main.txt.alias", "thumb.txt"]);
    }

    [TestMethod]
    public async Task Add_IntoASlotWhoseBrokenAliasIsRetiredBeforeTheFilesLock_TakesTheGenerationAfterTheMarker_AndRaisesTheDamageOnce()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var raised = new List<RepoCorruptionInfo>();

        h.WriteEntry(file, "thumb.gone.txt.alias");

        // What another instance can have done while this one did not own the repository: the slot is retired with the broken alias still in it.
        h.At(RepoVariantStep.AddPipelinesCompleted, () => h.WriteEntry(file, "thumb.del"));

        h.Owner.Events.CorruptionDetected = raised.Add;

        await h.AddAsync(file, "thumb", Data());

        // The slot was read with the alias in it, and under the file's lock retired, which a new variant can be added over.
        raised.Select(Describe).ShouldBe([
            Describe(new RepoGroupDamage(
                RepoGroupDamageKind.DanglingAlias, file, "thumb", "thumb.gone.txt.alias", SourceVariantId: "gone", SourceExtension: ".txt")),
        ]);

        // The tidy of the add removed the alias and the marker, which the new generation superseded.
        h.Touches().ShouldBe([TouchName(file, "thumb")]);
        h.Entries(file).ShouldBe(["$main.txt", "thumb@1.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe("thumb");
    }

    [TestMethod]
    public async Task Replace_OfDamagedSlots_SupersedesTheDamage_AndRaisesEachOnce_AfterWhatIsQueued()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var raised = new List<RepoCorruptionInfo>();

        // Two entries of one generation, which an add fails on, a malformed alias, and an alias whose data file is gone, at a later generation.
        h.WriteEntry(file, "thumb.txt", "one");
        h.WriteEntry(file, "thumb.$main.txt.alias");
        h.WriteEntry(file, "small.x.alias");
        h.WriteEntry(file, "tiny@2.gone.txt.alias");

        h.Owner.Events.CorruptionDetected = raised.Add;
        h.Owner.ReportDamagedLostFile(NewLostName(h));

        var infos = await h.ReplaceAsync(file, "thumb", DataWith("thumb", ("small", Alias()), ("tiny", Data("tiny"))));

        infos.Select(i => i.Path.Name).ShouldBe(["thumb@1.txt", "thumb@1.txt", "tiny@3.txt"]);

        raised.Select(n => n.Kind).ShouldBe([
            RepoCorruptionKind.DamagedJournalFile,
            RepoCorruptionKind.DuplicateVariantEntry,
            RepoCorruptionKind.MalformedAlias,
            RepoCorruptionKind.DanglingAlias,
        ]);
        raised.Skip(1).Select(Describe).ShouldBe([
            Describe(new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, file, "thumb", "thumb.$main.txt.alias", "thumb.txt")),
            Describe(new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, file, "small", "small.x.alias")),
            Describe(new RepoGroupDamage(
                RepoGroupDamageKind.DanglingAlias, file, "tiny", "tiny@2.gone.txt.alias", SourceVariantId: "gone", SourceExtension: ".txt")),
        ]);

        // Each was superseded by the next generation, and the tidy of the replacement removed it.
        h.Entries(file).ShouldBe(["$main.txt", "small@1.thumb@1.txt.alias", "thumb@1.txt", "tiny@3.txt"]);
        (h.ReadVariant(file, "thumb"), h.ReadVariant(file, "small"), h.ReadVariant(file, "tiny")).ShouldBe(("thumb", "thumb", "tiny"));
        (h.Owner.NoticeCount, h.Owner.Events.WaitingExceptionCount).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task Replace_FromADamagedSource_FailsAsAnAddDoes_AndRaisesTheDamage()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var raised = new List<RepoCorruptionInfo>();

        h.WriteEntry(file, "dangling.gone.txt.alias");
        h.WriteEntry(file, "broken.x.alias");
        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.$main.txt.alias");

        h.Owner.Events.CorruptionDetected = raised.Add;

        (await Should.ThrowAsync<RepoFileNotFoundException>(() => h.ReplaceAsync(file, "thumb", source: "dangling")))
            .Message.ShouldContain("alias points to missing data file");
        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.ReplaceAsync(file, "thumb", source: "broken"));
        (await Should.ThrowAsync<RepoCorruptedException>(() => h.ReplaceAsync(file, "thumb", source: "twice")))
            .Message.ShouldStartWith($"Multiple data files found for 'twice' in file group of file ID '{file}'");

        raised.Select(d => (d.Kind, d.FileId, d.VariantId)).ShouldBe([
            (RepoCorruptionKind.DanglingAlias, file, "dangling"),
            (RepoCorruptionKind.MalformedAlias, file, "broken"),
            (RepoCorruptionKind.DuplicateVariantEntry, file, "twice"),
        ]);

        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldNotContain(n => n.StartsWith("thumb", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Retire_OfDamagedSlots_RaisesTheDamageThatItRetires()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var raised = new List<RepoCorruptionInfo>();

        h.WriteEntry(file, "dangling.gone.txt.alias");
        h.WriteEntry(file, "malformed.x.alias");
        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.$main.txt.alias");
        h.WriteEntry(file, "retired.txt");
        h.WriteEntry(file, "retired.$main.txt.alias");
        h.WriteEntry(file, "retired.del");

        h.Owner.Events.CorruptionDetected = raised.Add;

        (await h.RetireAsync(file, "dangling", "malformed", "twice", "retired")).ShouldBe(["dangling", "malformed", "twice"]);

        // What was retired already is a leftover, which is no damage.
        raised.Select(d => (d.Kind, d.FileId, d.VariantId)).ShouldBe([
            (RepoCorruptionKind.DanglingAlias, file, "dangling"),
            (RepoCorruptionKind.MalformedAlias, file, "malformed"),
            (RepoCorruptionKind.DuplicateVariantEntry, file, "twice"),
        ]);

        h.Entries(file).ShouldBe(["$main.txt"]);
        (h.Owner.NoticeCount, h.Owner.Events.WaitingExceptionCount).ShouldBe((0, 0));
    }

    // What a handler throws

    [TestMethod]
    [DataRow(Add)]
    [DataRow(TryAdd)]
    [DataRow(GetOrAdd)]
    public async Task Add_WhoseSubscriberThrows_ThrowsItOutOfTheAdd_OnceEverySubscriberWasCalled_AndTheAddStands(string form)
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var thrown = new InvalidOperationException("The handler failed.");
        var called = new List<string>();

        h.WriteEntry(file, "thumb.gone.txt.alias");

        h.Owner.Events.CorruptionDetected = _ => called.Add("first");
        h.Owner.Events.CorruptionDetected += _ => throw thrown;
        h.Owner.Events.CorruptionDetected += _ => called.Add("last");

        (await Should.ThrowAsync<InvalidOperationException>(() => AddInFormAsync(h, form, file, "thumb", Data()))).ShouldBeSameAs(thrown);

        called.ShouldBe(["first", "last"]);
        h.ReadVariant(file, "thumb").ShouldBe("thumb");
        h.Touches().ShouldBe([TouchName(file, "thumb")]);

        // The exception is the call's own: no run lists it.
        h.Owner.Events.WaitingExceptionCount.ShouldBe(0);
        (await h.Run.RunAsync(RepoRunCutOff.None)).EventHandlerExceptions.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Retire_WhoseSubscribersThrowForEachDamage_ThrowsThemAsOneAggregate_InTheOrderThrown_AndTheRetirementStands()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var thrown = new List<Exception>();

        h.WriteEntry(file, "dangling.gone.txt.alias");
        h.WriteEntry(file, "malformed.x.alias");

        h.Owner.Events.CorruptionDetected = notice =>
        {
            var ex = new InvalidOperationException($"The handler failed for '{notice.VariantId}'.");
            thrown.Add(ex);

            throw ex;
        };

        var caught = await Should.ThrowAsync<AggregateException>(() => h.RetireAsync(file, "dangling", "malformed"));

        caught.InnerExceptions.ShouldBe(thrown);
        thrown.Count.ShouldBe(2);
        h.Entries(file).ShouldBe(["$main.txt"]);
        h.Owner.Events.WaitingExceptionCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Add_ThatFails_ThrowsItsOwnException_AndWhatTheHandlerThrowsIsListedInTheNextRunsResult()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var thrown = new InvalidOperationException("The handler failed.");

        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.$main.txt.alias");

        h.Owner.Events.CorruptionDetected = _ => throw thrown;

        await Should.ThrowAsync<RepoCorruptedException>(() => h.AddAsync(file, "thumb", source: "twice"));

        (h.Owner.NoticeCount, h.Owner.Events.WaitingExceptionCount).ShouldBe((0, 1));
        (await h.Run.RunAsync(RepoRunCutOff.None)).EventHandlerExceptions.ShouldBe([thrown]);
    }

    [TestMethod]
    public async Task Retire_ThatFails_ThrowsItsOwnException_AndWhatTheHandlerThrowsIsListedInTheNextRunsResult()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var thrown = new InvalidOperationException("The handler failed.");

        h.WriteEntry(file, "dangling.gone.txt.alias");

        h.Owner.Events.CorruptionDetected = _ => throw thrown;
        h.CrashAt(RepoVariantStep.RetirementTouched);

        await Should.ThrowAsync<SimulatedCrashException>(() => h.RetireAsync(file, "dangling"));

        (h.Owner.NoticeCount, h.Owner.Events.WaitingExceptionCount).ShouldBe((0, 1));
        (await h.Run.RunAsync(RepoRunCutOff.None)).EventHandlerExceptions.ShouldBe([thrown]);
    }

    private static async Task<IReadOnlyList<RepoFileInfo>?> AddInFormAsync(
        RepoVariantsTestHarness h, string form, FileId fileId, string variantId, FileProcessingPipeline pipeline)
    {
        return form switch
        {
            Add => await h.AddAsync(fileId, variantId, pipeline),
            TryAdd => await h.TryAddAsync(fileId, variantId, pipeline),
            _ => await h.GetOrAddAsync(fileId, variantId, pipeline),
        };
    }

    // What a handler is told of the damage.
    private static (RepoCorruptionKind Kind, FileId? FileId, string? VariantId, string? JournalFilePath, string Message, Exception? Exception) Describe(
        RepoCorruptionInfo info)
    {
        return (info.Kind, info.FileId, info.VariantId, info.JournalFilePath, info.Message, info.Exception);
    }

    private static (RepoCorruptionKind Kind, FileId? FileId, string? VariantId, string? JournalFilePath, string Message, Exception? Exception) Describe(
        RepoGroupDamage damage)
    {
        return Describe(damage.ToCorruptionInfo());
    }

    private static Journal.JournalLostFileName NewLostName(RepoVariantsTestHarness h)
    {
        return new(Journal.JournalTransactionId.Create(), h.Housekeeping.Time.GetUtcNow().UtcDateTime);
    }
}
