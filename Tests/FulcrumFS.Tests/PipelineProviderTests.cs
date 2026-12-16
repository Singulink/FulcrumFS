namespace FulcrumFS;

[PrefixTestClass]
public sealed class PipelineProviderTests
{
    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly IAbsoluteDirectoryPath _repoDir = _appDir.CombineDirectory("RepoRoot_PipelineProvider");
    private static readonly IAbsoluteDirectoryPath _sampleDir = _appDir.CombineDirectory("SampleFiles");

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task BareProcessor_AddedDirectly_AsProvider()
    {
        await using var repo = await CreateRepoAsync();
        var processor = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg));

        await using var source = File.OpenRead(_sampleDir.CombineFile("sample.jpg").PathExport);
        await using var txn = await repo.BeginTransactionAsync();
        var group = await txn.AddAsync(source, ".jpg", leaveOpen: true, processor, TestContext.CancellationToken);
        await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);

        group.MainFile.Extension.ShouldBe(".jpg");
        group.VariantFiles.Count.ShouldBe(0);
    }

    [TestMethod]
    public async Task Pipeline_WithVariant_ProducesAutoVariant()
    {
        await using var repo = await CreateRepoAsync();

        var pipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg))
            .ToPipeline()
            .WithVariant("copy", FileProcessingPipeline.Empty);

        await using var source = File.OpenRead(_sampleDir.CombineFile("sample.jpg").PathExport);
        await using var txn = await repo.BeginTransactionAsync();
        var group = await txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline, TestContext.CancellationToken);
        await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);

        group.MainFile.Extension.ShouldBe(".jpg");
        group.VariantFiles.Count.ShouldBe(1);
        group.VariantFiles[0].VariantId.ShouldBe("copy");
        group.VariantFiles[0].Extension.ShouldBe(".jpg");
        File.Exists(group.VariantFiles[0].Path.PathExport).ShouldBeTrue();

        // A pipeline without processors makes no changes, so the variant is an alias of the main file.
        group.VariantFiles[0].Path.ShouldBe(group.MainFile.Path);
    }

    [TestMethod]
    public void UnchangedMainSourceMode_IsStoreByDefault_IsSetByToPipeline_AndIsKeptByWithVariant()
    {
        var processor = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg));

        new FileProcessingPipeline().UnchangedMainSourceMode.ShouldBe(UnchangedMainSourceMode.Store);
        processor.ToPipeline().UnchangedMainSourceMode.ShouldBe(UnchangedMainSourceMode.Store);

        var throwing = processor.ToPipeline(unchangedMainSourceMode: UnchangedMainSourceMode.Throw);

        throwing.UnchangedMainSourceMode.ShouldBe(UnchangedMainSourceMode.Throw);
        throwing.WithVariant("thumb", FileProcessingPipeline.Empty).UnchangedMainSourceMode.ShouldBe(UnchangedMainSourceMode.Throw);
    }

    [TestMethod]
    public void UnchangedMainSourceMode_UndefinedValue_Throws()
    {
        var processor = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg));

        Should.Throw<ArgumentOutOfRangeException>(() => new FileProcessingPipeline() { UnchangedMainSourceMode = (UnchangedMainSourceMode)2 });
        Should.Throw<ArgumentOutOfRangeException>(() => processor.ToPipeline(unchangedMainSourceMode: (UnchangedMainSourceMode)(-1)));
    }

    [TestMethod]
    public async Task PipelineGroup_RoutesByExtension()
    {
        await using var repo = await CreateRepoAsync();

        var jpegPipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg));
        var pdfPipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Pdf));
        var group = new FileProcessingPipelineSelector(jpegPipeline, pdfPipeline);

        // JPEG path
        await using (var jpegSource = File.OpenRead(_sampleDir.CombineFile("sample.jpg").PathExport))
        await using (var txn = await repo.BeginTransactionAsync())
        {
            var added = await txn.AddAsync(jpegSource, ".jpg", leaveOpen: true, group, TestContext.CancellationToken);
            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
            added.MainFile.Extension.ShouldBe(".jpg");
        }

        // PDF path
        await using (var pdfSource = File.OpenRead(_sampleDir.CombineFile("sample.pdf").PathExport))
        await using (var txn = await repo.BeginTransactionAsync())
        {
            var added = await txn.AddAsync(pdfSource, ".pdf", leaveOpen: true, group, TestContext.CancellationToken);
            await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
            added.MainFile.Extension.ShouldBe(".pdf");
        }
    }

    [TestMethod]
    public async Task PipelineGroup_UnmatchedExtension_Throws()
    {
        await using var repo = await CreateRepoAsync();
        var jpegPipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg));
        var group = new FileProcessingPipelineSelector(jpegPipeline);

        await using var source = File.OpenRead(_sampleDir.CombineFile("sample.pdf").PathExport);
        await using var txn = await repo.BeginTransactionAsync();
        await Should.ThrowAsync<FileProcessingException>(async () =>
            await txn.AddAsync(source, ".pdf", leaveOpen: true, group, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task PipelineGroup_DefaultFallback_HandlesUnmatched()
    {
        await using var repo = await CreateRepoAsync();

        var jpegPipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg));
        var group = new FileProcessingPipelineSelector(jpegPipeline, FileProcessingPipeline.Empty);

        await using var source = File.OpenRead(_sampleDir.CombineFile("sample.pdf").PathExport);
        await using var txn = await repo.BeginTransactionAsync();
        var added = await txn.AddAsync(source, ".pdf", leaveOpen: true, group, TestContext.CancellationToken);
        await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);

        added.MainFile.Extension.ShouldBe(".pdf");
    }

    [TestMethod]
    public async Task Progress_SingleProcessor_ReportsZeroAndOne()
    {
        await using var repo = await CreateRepoAsync();
        var pipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg)).ToPipeline();

        await using var source = File.OpenRead(_sampleDir.CombineFile("sample.jpg").PathExport);
        await using var txn = await repo.BeginTransactionAsync();

        var progress = new List<ProgressValue>();
        await foreach (var pv in txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline, TestContext.CancellationToken).WithCancellation(TestContext.CancellationToken))
            progress.Add(pv);

        await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);

        progress.ShouldBe(
        [
            new(null, "FileFormatValidationProcessor", 0.0),
            new(null, "FileFormatValidationProcessor", 1.0),
        ]);
    }

    [TestMethod]
    public async Task Progress_ProcessorMessage_ReportedWithLatestFraction()
    {
        await using var repo = await CreateRepoAsync();
        var pipeline = new MessageReportingProcessor().ToPipeline();

        await using var source = File.OpenRead(_sampleDir.CombineFile("sample.jpg").PathExport);
        await using var txn = await repo.BeginTransactionAsync();

        var progress = new List<ProgressValue>();
        await foreach (var pv in txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline, TestContext.CancellationToken).WithCancellation(TestContext.CancellationToken))
            progress.Add(pv);

        await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);

        progress.ShouldBe(
        [
            new(null, "MessageReportingProcessor", 0.0),
            new(null, "MessageReportingProcessor", 0.0, "Working"),
            new(null, "MessageReportingProcessor", 0.5, "Working"),
            new(null, "MessageReportingProcessor", 1.0, "Working"),
        ]);
    }

    [TestMethod]
    public async Task Progress_MultipleProcessors_ReportZeroAndOneForEach()
    {
        await using var repo = await CreateRepoAsync();
        var pipeline = new FileProcessingPipeline(
            new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg)),
            new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg)));

        await using var source = File.OpenRead(_sampleDir.CombineFile("sample.jpg").PathExport);
        await using var txn = await repo.BeginTransactionAsync();

        var progress = new List<ProgressValue>();
        await foreach (var pv in txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline, TestContext.CancellationToken).WithCancellation(TestContext.CancellationToken))
            progress.Add(pv);

        await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);

        // Two processors with the same display name are disambiguated with a " (2)" suffix on the second.
        progress.ShouldBe(
        [
            new(null, "FileFormatValidationProcessor", 0.0),
            new(null, "FileFormatValidationProcessor", 1.0),
            new(null, "FileFormatValidationProcessor (2)", 0.0),
            new(null, "FileFormatValidationProcessor (2)", 1.0),
        ]);
    }

    [TestMethod]
    public async Task Progress_WithVariant_ReportsForMainAndVariant()
    {
        await using var repo = await CreateRepoAsync();
        var pipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg))
            .ToPipeline()
            .WithVariant("copy", new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Jpeg)));

        await using var source = File.OpenRead(_sampleDir.CombineFile("sample.jpg").PathExport);
        await using var txn = await repo.BeginTransactionAsync();

        var progress = new List<ProgressValue>();
        await foreach (var pv in txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline, TestContext.CancellationToken).WithCancellation(TestContext.CancellationToken))
            progress.Add(pv);

        await txn.CommitWithoutDatabaseAsync(TestContext.CancellationToken);

        // The main pipeline reports under a null variant ID, then the "copy" variant reports under its own variant ID. Its processor makes no changes, so
        // it is stored as an alias of the main file, and it reports all the same.
        progress.ShouldBe(
        [
            new(null, "FileFormatValidationProcessor", 0.0),
            new(null, "FileFormatValidationProcessor", 1.0),
            new("copy", "FileFormatValidationProcessor", 0.0),
            new("copy", "FileFormatValidationProcessor", 1.0),
        ]);
    }

    // Housekeeping is manual so that no run changes what a test finds on disk, and the floor of free space is off so that no test depends on how full
    // the volume is.
    private async Task<FileRepo> CreateRepoAsync()
    {
        if (_repoDir.Exists)
            _repoDir.Delete(recursive: true);

        var repo = new FileRepo(_repoDir, RepoFormatVersion.Latest, DeletedFileRemoval.AtCommit, options => {
            options.Housekeeping = HousekeepingSchedule.Manual;
            options.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(60);
            options.MinimumFreeSpace = 0;
        });

        await repo.EnsureCreatedAsync(TestContext.CancellationToken);
        return repo;
    }
}
