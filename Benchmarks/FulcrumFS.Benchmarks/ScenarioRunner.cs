using System.Diagnostics;
using FulcrumFS.Benchmarks.Adapters;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// Prepares a scenario, measures it and removes what it made.
/// </summary>
internal static class ScenarioRunner
{
    public static async Task<ScenarioResult> RunAsync(Scenario scenario, BenchmarkRoot root, bool isQuick)
    {
        var startedAt = DateTimeOffset.Now;
        long start = Stopwatch.GetTimestamp();

        var context = new ScenarioContext(root, scenario.Id, isQuick);

        // A pass that was stopped can have left something.
        RepoDirectories.Delete(context.WorkDirectory);
        Directory.CreateDirectory(context.WorkDirectory);

        try
        {
            var workload = await scenario.SetUpAsync(context);
            var result = await MeasureAsync(scenario, workload, Stopwatch.GetElapsedTime(start));

            RepoDirectories.Delete(context.WorkDirectory);
            return result with { StartedAt = startedAt, TotalSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds };
        }
        catch
        {
            // What failed is the news, and not a directory that something still holds open. The end of the run deletes it.
            try { RepoDirectories.Delete(context.WorkDirectory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException) { }

            throw;
        }
    }

    private static async Task<ScenarioResult> MeasureAsync(Scenario scenario, Workload workload, TimeSpan setUpTime)
    {
        long[] latencies = new long[workload.Operations];
        long elapsed;
        long allocated;
        int threads;
        int scheduledRuns;
        long peakWorkingSet;

        try
        {
            if (workload.WarmUpOperations > 0)
                await RunOperationsAsync(workload, scenario.Concurrency, firstIndex: 0, new long[workload.WarmUpOperations]);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            int scheduledRunsBefore = workload.Repo?.ScheduledRuns ?? 0;
            (elapsed, allocated) = await RunOperationsAsync(workload, scenario.Concurrency, workload.WarmUpOperations, latencies);

            threads = ThreadPool.ThreadCount;
            scheduledRuns = (workload.Repo?.ScheduledRuns ?? 0) - scheduledRunsBefore;

            using (var process = Process.GetCurrentProcess())
                peakWorkingSet = process.PeakWorkingSet64;

            if (workload.Repo is { } repo)
                await CheckAsync(repo, workload);
        }
        finally
        {
            if (workload.Repo is { } repo)
                await repo.DisposeAsync();
        }

        Array.Sort(latencies);
        double elapsedSeconds = Stopwatch.GetElapsedTime(0, elapsed).TotalSeconds;

        return new ScenarioResult
        {
            Scenario = scenario.Id,
            Name = scenario.Name,
            Concurrency = scenario.Concurrency,
            Target = BenchmarkTarget.Name,
            Operations = workload.Operations,
            WarmUpOperations = workload.WarmUpOperations,
            FilesPerOperation = workload.FilesPerOperation,
            BytesPerOperation = workload.BytesPerOperation,
            ElapsedSeconds = elapsedSeconds,
            OperationsPerSecond = workload.Operations / elapsedSeconds,
            MedianMilliseconds = GetPercentile(latencies, 0.5),
            P95Milliseconds = GetPercentile(latencies, 0.95),
            P99Milliseconds = GetPercentile(latencies, 0.99),
            MaxMilliseconds = GetPercentile(latencies, 1),
            AllocatedBytes = allocated,
            PeakWorkingSetBytes = peakWorkingSet,
            ThreadPoolThreads = threads,
            ScheduledRuns = scheduledRuns,
            SetUpSeconds = setUpTime.TotalSeconds,
        };
    }

    private static Task<(long Elapsed, long Allocated)> RunOperationsAsync(Workload workload, int concurrency, int firstIndex, long[] latencies)
    {
        if (workload.BeforeAsync is null && workload.AfterAsync is null)
            return RunConcurrentlyAsync(workload, concurrency, firstIndex, latencies);

        if (concurrency is not 1)
            throw new InvalidOperationException("Only a scenario that makes one operation at a time can have work between them.");

        return RunOneByOneAsync(workload, firstIndex, latencies);
    }

    // The elapsed time is that of all operations together, from the moment the workers are released. The loop of a worker allocates nothing.
    private static async Task<(long Elapsed, long Allocated)> RunConcurrentlyAsync(Workload workload, int concurrency, int firstIndex, long[] latencies)
    {
        int lastOperation = -1;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new Task[concurrency];

        for (int i = 0; i < workers.Length; i++)
            workers[i] = RunWorkerAsync(i);

        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();

        release.SetResult();
        await Task.WhenAll(workers);

        long elapsed = Stopwatch.GetTimestamp() - start;
        return (elapsed, GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore);

        async Task RunWorkerAsync(int worker)
        {
            await release.Task;

            while (true)
            {
                int operation = Interlocked.Increment(ref lastOperation);

                if (operation >= latencies.Length)
                    return;

                long operationStart = Stopwatch.GetTimestamp();
                await workload.RunAsync(worker, firstIndex + operation);
                latencies[operation] = Stopwatch.GetTimestamp() - operationStart;
            }
        }
    }

    // The elapsed time and the allocations are those of the operations alone, without the work between them.
    private static async Task<(long Elapsed, long Allocated)> RunOneByOneAsync(Workload workload, int firstIndex, long[] latencies)
    {
        long elapsed = 0;
        long allocated = 0;

        for (int i = 0; i < latencies.Length; i++)
        {
            if (workload.BeforeAsync is { } beforeAsync)
                await beforeAsync(firstIndex + i);

            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();

            await workload.RunAsync(0, firstIndex + i);

            latencies[i] = Stopwatch.GetTimestamp() - start;
            elapsed += latencies[i];
            allocated += GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

            if (workload.AfterAsync is { } afterAsync)
                await afterAsync(firstIndex + i);
        }

        return (elapsed, allocated);
    }

    private static async Task CheckAsync(IBenchmarkRepo repo, Workload workload)
    {
        ScenarioContext.ThrowIfCommitFailed(repo);

        if (workload.ExpectedFiles is not { } expectedFiles)
            return;

        var (files, pendingDeletions) = await ScenarioContext.CountFilesAsync(repo);

        if (files != expectedFiles || pendingDeletions != workload.ExpectedPendingDeletions)
        {
            throw new InvalidOperationException(
                $"The repository holds {files} files with {pendingDeletions} pending deletions after the scenario, and not {expectedFiles} with " +
                $"{workload.ExpectedPendingDeletions}.");
        }
    }

    // The nearest rank: the smallest latency that the given part of all latencies does not exceed.
    private static double GetPercentile(long[] sortedLatencies, double part)
    {
        int rank = (int)Math.Ceiling(part * sortedLatencies.Length);
        return Stopwatch.GetElapsedTime(0, sortedLatencies[rank - 1]).TotalMilliseconds;
    }
}
