using FulcrumFS.Benchmarks.Adapters;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// What a scenario measures once its set-up is done: a fixed number of operations, made after some that are not measured.
/// </summary>
internal sealed class Workload
{
    /// <summary>
    /// Gets the number of operations that are measured.
    /// </summary>
    public required int Operations { get; init; }

    /// <summary>
    /// Gets the number of operations that are made before the measured ones, so that the code is compiled and the thread pool has grown.
    /// </summary>
    public int WarmUpOperations { get; init; }

    /// <summary>
    /// Gets the operation. It is given the number of the worker that makes it and the index of the operation, which is unique and goes from zero to the number
    /// of operations of both kinds.
    /// </summary>
    public required Func<int, int, ValueTask> RunAsync { get; init; }

    /// <summary>
    /// Gets the work that comes before each operation and is not measured. Only for a scenario that makes one operation at a time.
    /// </summary>
    public Func<int, Task>? BeforeAsync { get; init; }

    /// <summary>
    /// Gets the work that comes after each operation and is not measured. Only for a scenario that makes one operation at a time.
    /// </summary>
    public Func<int, Task>? AfterAsync { get; init; }

    /// <summary>
    /// Gets the number of files that one operation handles.
    /// </summary>
    public int FilesPerOperation { get; init; } = 1;

    /// <summary>
    /// Gets the size of the file content that one operation writes or reads, or zero where the throughput in bytes says nothing.
    /// </summary>
    public long BytesPerOperation { get; init; }

    /// <summary>
    /// Gets the repository that the operations use, or <see langword="null"/> if each opens its own. It is checked and disposed after the measurement.
    /// </summary>
    public IBenchmarkRepo? Repo { get; init; }

    /// <summary>
    /// Gets the number of files that <see cref="Repo"/> has to hold afterwards, or <see langword="null"/> not to look.
    /// </summary>
    public int? ExpectedFiles { get; init; }

    /// <summary>
    /// Gets the number of files of <see cref="Repo"/> whose deletion has to be pending afterwards.
    /// </summary>
    public int ExpectedPendingDeletions { get; init; }
}
