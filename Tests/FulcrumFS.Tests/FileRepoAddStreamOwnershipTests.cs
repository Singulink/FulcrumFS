using Microsoft.Win32.SafeHandles;
using static FulcrumFS.FileRepoTransactionTestHarness;

namespace FulcrumFS;

// What an add of the version 3 public transaction does with its source stream: the counterpart of the version 2 AddStreamOwnershipTests. With
// leaveOpen false it closes the stream whether it succeeds or fails, however early it fails, and closes it once; with leaveOpen true it never closes
// it.
//
// The version 2 cases that changed: there is one kind of transaction, which stages itself, so the staged transaction is a state of it and not a
// kind; a transaction or a repository that has been disposed fails the add with a RepoTransactionFinishedException (decision 155), not an
// ObjectDisposedException; and a repository has no cleanup directory to lose, so the failure of the repository that the add finds before its pipeline
// runs is the floor of free space.
[PrefixTestClass]
public sealed class FileRepoAddStreamOwnershipTests
{
    public required TestContext TestContext { get; set; }

    // What makes an add fail before the processing context of its main file takes the stream over.
    public enum EarlyFailure
    {
        // The transaction has been disposed.
        TransactionDisposed,

        // The transaction is staged, with its stage open.
        TransactionStaged,

        // The token is cancelled before the add is awaited.
        TokenCancelled,

        // The token is cancelled while the add waits for another add of the transaction to finish.
        CancelledWhileWaitingForTheTransaction,

        // The add takes the extension from the name of a file stream that has no path.
        FileStreamWithoutAPath,

        // The extension is not a valid extension.
        InvalidExtension,

        // The repository has been disposed, which ended the transaction with its session.
        RepositoryDisposed,

        // The free space of the volume is below the floor.
        InsufficientFreeSpace,

        // The pipeline selector throws.
        SelectorThrows,

        // The pipeline declares the same variant ID twice.
        DuplicateVariantIds,
    }

    [TestMethod]
    [DataRow(EarlyFailure.TransactionDisposed)]
    [DataRow(EarlyFailure.TransactionStaged)]
    [DataRow(EarlyFailure.TokenCancelled)]
    [DataRow(EarlyFailure.CancelledWhileWaitingForTheTransaction)]
    [DataRow(EarlyFailure.FileStreamWithoutAPath)]
    [DataRow(EarlyFailure.InvalidExtension)]
    [DataRow(EarlyFailure.RepositoryDisposed)]
    [DataRow(EarlyFailure.InsufficientFreeSpace)]
    [DataRow(EarlyFailure.SelectorThrows)]
    [DataRow(EarlyFailure.DuplicateVariantIds)]
    public async Task Add_ThatFailsBeforeAContextTakesTheStreamOver_ClosesItUnlessLeftOpen(EarlyFailure failure)
    {
        foreach (bool leaveOpen in (bool[])[false, true])
        {
            var owners = new RepoOwnerTestHarness();
            var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.MinimumFreeSpace = 1000);
            var transaction = await repo.BeginTransactionAsync();
            Stream? stream = null;
            CancellationTokenSource? cancellation = null;
            Action release = () => { };

            try
            {
                string? extension = ".bin";
                IFileProcessingPipelineSelector pipeline = FileProcessingPipeline.Empty;
                var cancellationToken = TestContext.CancellationToken;
                Func<Task>? whileAdding = null;

                switch (failure)
                {
                    case EarlyFailure.TransactionDisposed:
                        await transaction.DisposeAsync();
                        break;
                    case EarlyFailure.TransactionStaged:
                        await AddAsync(transaction, cancellationToken: TestContext.CancellationToken);
                        await transaction.StageAsync(TestContext.CancellationToken);
                        break;
                    case EarlyFailure.TokenCancelled:
                        cancellationToken = new CancellationToken(canceled: true);
                        break;
                    case EarlyFailure.CancelledWhileWaitingForTheTransaction:
                        // Another add holds the transaction until it is released, and the add is cancelled while it waits for it.
                        var gate = new GateProcessor();
                        release = gate.Release;

                        var holder = Start(() => transaction.AddAsync(new MemoryStream([9]), ".bin", leaveOpen: false, gate.ToPipeline(), TestContext.CancellationToken));
                        await gate.Entered.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);

                        cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
                        cancellationToken = cancellation.Token;

                        whileAdding = async () =>
                        {
                            await cancellation.CancelAsync();
                            release();
                            await holder;
                        };

                        break;
                    case EarlyFailure.FileStreamWithoutAPath:
                        extension = null;
                        break;
                    case EarlyFailure.InvalidExtension:
                        extension = ".a/b";
                        break;
                    case EarlyFailure.RepositoryDisposed:
                        await repo.DisposeAsync();
                        break;
                    case EarlyFailure.InsufficientFreeSpace:
                        repo.Owner.FreeSpaceHook = () => 999;
                        break;
                    case EarlyFailure.SelectorThrows:
                        pipeline = new ThrowingSelector();
                        break;
                    case EarlyFailure.DuplicateVariantIds:
                        pipeline = FileProcessingPipeline.Empty
                            .WithVariant("a", VariantPipelines.Alias().WithVariant("b", VariantPipelines.Alias()))
                            .WithVariant("b", VariantPipelines.Alias());
                        break;
                }

                stream = failure is EarlyFailure.FileStreamWithoutAPath ? OpenFileStreamWithoutAPath(owners.Root) : new MemoryStream([1, 2, 3]);
                var add = StartAdd(transaction, stream, extension, leaveOpen, pipeline, cancellationToken);

                if (whileAdding is not null)
                    await whileAdding();

                var ex = await Should.ThrowAsync<Exception>(() => add);
                ex.ShouldBeAssignableTo(ExpectedException(failure), $"leaveOpen: {leaveOpen}");

                if (failure is EarlyFailure.TransactionStaged or EarlyFailure.SelectorThrows)
                    ex.ShouldBeOfType<InvalidOperationException>();

                if (ex is RepoTransactionFinishedException finished)
                {
                    var reason = failure is EarlyFailure.TransactionDisposed ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.SessionEnded;
                    finished.Reason.ShouldBe(reason);
                }

                stream.CanRead.ShouldBe(leaveOpen, $"leaveOpen: {leaveOpen}");
            }
            finally
            {
                release();
                stream?.Dispose();
                cancellation?.Dispose();

                await transaction.DisposeAsync();
                await repo.DisposeAsync();
            }
        }

        static Type ExpectedException(EarlyFailure failure) => failure switch
        {
            EarlyFailure.TransactionDisposed or EarlyFailure.RepositoryDisposed => typeof(RepoTransactionFinishedException),
            EarlyFailure.TransactionStaged or EarlyFailure.SelectorThrows => typeof(InvalidOperationException),
            EarlyFailure.TokenCancelled or EarlyFailure.CancelledWhileWaitingForTheTransaction => typeof(OperationCanceledException),
            EarlyFailure.FileStreamWithoutAPath or EarlyFailure.InvalidExtension or EarlyFailure.DuplicateVariantIds => typeof(ArgumentException),
            EarlyFailure.InsufficientFreeSpace => typeof(RepoInsufficientFreeSpaceException),
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };
    }

    [TestMethod]
    public async Task Add_ThatFailsAfterAContextTookTheStreamOver_ClosesItOnceUnlessLeftOpen()
    {
        foreach (bool leaveOpen in (bool[])[false, true])
        {
            var owners = new RepoOwnerTestHarness();
            await using var repo = await FileRepoTestHarness.CreateAsync(owners);
            await using var transaction = await repo.BeginTransactionAsync();
            await using var stream = new CloseCountingStream([1, 2, 3]);

            await Should.ThrowAsync<FileProcessingException>(
                () => StartAdd(transaction, stream, ".bin", leaveOpen, new FailingProcessor().ToPipeline(), TestContext.CancellationToken));

            stream.CloseCount.ShouldBe(leaveOpen ? 0 : 1, $"leaveOpen: {leaveOpen}");
            transaction.Transaction.EndReason.ShouldBeNull();
        }
    }

    [TestMethod]
    public async Task Add_ThatSucceeds_ClosesTheStreamOnceUnlessLeftOpen()
    {
        foreach (bool leaveOpen in (bool[])[false, true])
        {
            var owners = new RepoOwnerTestHarness();
            await using var repo = await FileRepoTestHarness.CreateAsync(owners);
            await using var transaction = await repo.BeginTransactionAsync();
            await using var stream = new CloseCountingStream([1, 2, 3]);

            var added = await StartAdd(transaction, stream, ".bin", leaveOpen, FileProcessingPipeline.Empty, TestContext.CancellationToken);

            stream.CloseCount.ShouldBe(leaveOpen ? 0 : 1, $"leaveOpen: {leaveOpen}");
            (await File.ReadAllBytesAsync(added.MainFile.Path.PathExport, TestContext.CancellationToken)).ShouldBe([1, 2, 3]);
        }
    }

    [TestMethod]
    public async Task Add_OfAFileStream_ThatSucceeds_TakesTheExtensionFromItsName_AndClosesItUnlessLeftOpen()
    {
        foreach (bool leaveOpen in (bool[])[false, true])
        {
            var owners = new RepoOwnerTestHarness();
            await using var repo = await FileRepoTestHarness.CreateAsync(owners);
            await using var transaction = await repo.BeginTransactionAsync();

            var sourceFile = owners.Root.CombineFile("source.jpg", PathOptions.None);
            await File.WriteAllBytesAsync(sourceFile.PathExport, [1, 2, 3], TestContext.CancellationToken);
            await using var stream = File.OpenRead(sourceFile.PathExport);

            var added = await StartAdd(transaction, stream, extension: null, leaveOpen, FileProcessingPipeline.Empty, TestContext.CancellationToken);

            stream.CanRead.ShouldBe(leaveOpen, $"leaveOpen: {leaveOpen}");
            added.MainFile.Path.Extension.ShouldBe(".jpg");
            (await File.ReadAllBytesAsync(added.MainFile.Path.PathExport, TestContext.CancellationToken)).ShouldBe([1, 2, 3]);
        }
    }

    // Starts an add through the overload that takes the extension from a file stream's name when the extension is null, at once, as awaiting it
    // does, and also when the call itself throws.
    private static Task<RepoFileGroupInfo> StartAdd(
        FileRepoTransaction transaction,
        Stream stream,
        string? extension,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return extension is null
            ? Start(() => transaction.AddAsync((FileStream)stream, leaveOpen, pipeline, cancellationToken))
            : Start(() => transaction.AddAsync(stream, extension, leaveOpen, pipeline, cancellationToken));
    }

    // Opens a file stream on a handle that does not know its path, as one on a handle that the process inherited, whose name is then not a path.
    private static FileStream OpenFileStreamWithoutAPath(IAbsoluteDirectoryPath directory)
    {
        var file = directory.CombineFile("source.bin", PathOptions.None);
        File.WriteAllBytes(file.PathExport, [1, 2, 3]);

        using var opened = File.OpenHandle(file.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var handle = new SafeFileHandle(opened.DangerousGetHandle(), ownsHandle: true);
        opened.SetHandleAsInvalid();

        var stream = new FileStream(handle, FileAccess.Read);
        Should.Throw<ArgumentException>(() => FilePath.ParseAbsolute(stream.Name, PathOptions.None));

        return stream;
    }

    // A selector that fails to select a pipeline.
    private sealed class ThrowingSelector : IFileProcessingPipelineSelector
    {
        public FileProcessingPipeline GetPipeline(string extension) => throw new InvalidOperationException("Simulated selector failure.");
    }

    // A processor that fails without touching its source.
    private sealed class FailingProcessor : FileProcessor
    {
        public override IReadOnlyList<string> AllowedFileExtensions => [];

        protected override Task<FileProcessingResult> ProcessAsync(FileProcessingContext context) =>
            throw new InvalidOperationException("Simulated processor failure.");
    }
}
