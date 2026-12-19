using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Singulink.IO;

namespace FulcrumFS.Videos;

/// <summary>
/// Provides utility methods for running external processes related to video processing.
/// </summary>
internal static class ProcessUtils
{
    /// <summary>
    /// The number of characters at the end of a process's standard error that the methods with error handling keep for the exception they throw. The
    /// error that made the process fail is reported at the end, and a long run can write far more than is useful to keep.
    /// </summary>
    internal const int MaxKeptStandardErrorLength = 256 * 1024;

    private static readonly SemaphoreSlim _shortLivedProcessesSemaphore = new(1, 1);
    private static readonly SemaphoreSlim _mediumLivedProcessesSemaphore = new(1, 1);
    private static readonly SemaphoreSlim _cheapLongLivedProcessesSemaphore = new(1, 1);
    private static SemaphoreSlim? _processesSemaphore;
    private static SemaphoreSlim ProcessesSemaphore
        => _processesSemaphore ??= new SemaphoreSlim(VideoProcessor.MaxConcurrentProcesses, VideoProcessor.MaxConcurrentProcesses);

    private static async ValueTask<SemaphoreSlim> JoinProcessSemaphoreAsync(
        ProcessLifetime lifetime,
        bool runAsynchronously,
        Func<bool, ValueTask>? queueingCallback,
        CancellationToken cancellationToken)
    {
        // Try to enter the main semaphore without waiting first to avoid unnecessary context switches.
        // Note: short/medium-lived can still use the main semaphore if available, we are just trying to prioritize them running since they're faster to allow
        // tasks to continue asap & not be blocked by a set of long renders for example.
        // Note: we preferentially use more constrained (i.e., ones that are more likely to be wanted to be used, such as the main one; not constrained in terms
        // of what is able to use the semaphore) semaphores always; this ensures that we don't try to get too far into too many tasks at once such that they all
        // slow down / queue repeatedly; it tries to limit slowdown / queueing to happening fewer times overall, even if for a bit longer, and to reduce
        // slowdown of already-running things by minimizing number of extra tasks above normal, while keeping the benefits of getting quicker things done
        // quickly.

        var processesSemaphore = ProcessesSemaphore;
        if (processesSemaphore.Wait(0, cancellationToken: default))
            return processesSemaphore;

        // If the process is not fully long-lived, try to enter the cheap long-lived extra semaphore without waiting.
        if (lifetime is not ProcessLifetime.LongLived && _cheapLongLivedProcessesSemaphore.Wait(0, cancellationToken: default))
            return _cheapLongLivedProcessesSemaphore;

        // If the process is medium-lived or short-lived, try to enter the medium-lived extra semaphore without waiting.
        if (lifetime is ProcessLifetime.MediumLived or ProcessLifetime.ShortLived && _mediumLivedProcessesSemaphore.Wait(0, cancellationToken: default))
            return _mediumLivedProcessesSemaphore;

        // If the process is short-lived, try to enter the short-lived extra semaphore without waiting.
        if (lifetime is ProcessLifetime.ShortLived && _shortLivedProcessesSemaphore.Wait(0, cancellationToken: default))
            return _shortLivedProcessesSemaphore;

        // Notify that we could not get a process slot immediately and have to start queueing.
        if (queueingCallback is not null)
            await queueingCallback(true).ConfigureAwait(false);

        // We always want to report as dequeued when we exit the method, even if throwing.
        try
        {
            // Otherwise, wait asynchronously for availability on the process's own tier semaphore.
            // Note: short/medium-lived processes have their own semaphores to avoid being blocked by long-running ones, but if the process is not actually
            // short/medium-lived, the queue to run such processes quickly may get starved as there's only one slot available per tier for quick running.
            var semaphore = lifetime switch
            {
                ProcessLifetime.ShortLived => _shortLivedProcessesSemaphore,
                ProcessLifetime.MediumLived => _mediumLivedProcessesSemaphore,
                ProcessLifetime.CheapLongLived => _cheapLongLivedProcessesSemaphore,
                _ => processesSemaphore,
            };

            if (runAsynchronously)
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            else
                semaphore.Wait(cancellationToken);

            // If we entered an extra tier semaphore but a slot is available in a longer tier (main first, then cheap long, then medium over short), switch to
            // that one.
            try
            {
                if (semaphore != processesSemaphore && processesSemaphore.Wait(0, cancellationToken: default))
                {
                    semaphore.Release();
                    semaphore = processesSemaphore;
                }
                else if ((semaphore == _mediumLivedProcessesSemaphore || semaphore == _shortLivedProcessesSemaphore) &&
                    _cheapLongLivedProcessesSemaphore.Wait(0, cancellationToken: default))
                {
                    semaphore.Release();
                    semaphore = _cheapLongLivedProcessesSemaphore;
                }
                else if (semaphore == _shortLivedProcessesSemaphore && _mediumLivedProcessesSemaphore.Wait(0, cancellationToken: default))
                {
                    semaphore.Release();
                    semaphore = _mediumLivedProcessesSemaphore;
                }
            }
            catch
            {
                semaphore.Release();
                throw;
            }

            // Return the semaphore we acquired.
            return semaphore;
        }
        finally
        {
            // We successfully acquired a semaphore slot, so notify that we are dequeued if applicable.
            if (queueingCallback is not null)
                await queueingCallback(false).ConfigureAwait(false);
        }
    }

    private static void KillProcessSafely(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore exceptions from killing the process.
        }
    }

#if BOOST_LONG_RUNNING_PROCESS_PRIORITY
    /// <summary>
    /// Gets the duration a process must have been running for before its priority is boosted.
    /// </summary>
    private static TimeSpan LongRunningProcessPriorityBoostDelay => TimeSpan.FromMinutes(1);

    private static void BoostLongRunningProcessPriority(Process process)
    {
        try
        {
            if (process.HasExited)
                return;

            // Note: only boost if we would actually be raising the priority - the enum values are not ordered by priority, so they must be checked explicitly.
            if (process.PriorityClass is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Normal)
                process.PriorityClass = ProcessPriorityClass.AboveNormal;
        }
        catch
        {
            // Ignore exceptions - the process may have exited or been disposed in the meantime. This is only a best-effort "optimization" for testing, so it is
            // not a problem if it does not work.
        }
    }
#endif

    private static async ValueTask RedirectStreamAsync(StreamReader reader, TextWriter writer, CancellationToken cancellationToken)
    {
        // Rent a buffer that we can use for reading/writing:
        char[] buffer = ArrayPool<char>.Shared.Rent(4096);

        // Perform the redirection:
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        // Return the buffer:
        ArrayPool<char>.Shared.Return(buffer);
    }

    private static async ValueTask<int> RunProcessAsyncImpl(
        IAbsoluteFilePath fileName,
        IEnumerable<string> arguments,
        TextWriter? standardOutputWriter,
        TextWriter? standardErrorWriter,
        ProcessLifetime lifetime,
        bool runAsynchronously,
        Func<bool, ValueTask>? queueingCallback,
        CancellationToken cancellationToken)
    {
        Process? process = null;
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var semaphore = await JoinProcessSemaphoreAsync(lifetime, runAsynchronously, queueingCallback, cancellationToken).ConfigureAwait(false);
            Task redirectTask;

            try
            {
                process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = fileName.PathExport,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    },
                };

                foreach (string argument in arguments) process.StartInfo.ArgumentList.Add(argument);

                process.Start();

                // Set processor affinity if specified
                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                {
                    if (VideoProcessor.ProcessorAffinity is { } affinity)
                    {
                        process.ProcessorAffinity = affinity;
                    }
                }

                if (VideoProcessor.ProcessPriorityClass is { } priorityClass)
                {
                    process.PriorityClass = priorityClass;
                }

#if BOOST_LONG_RUNNING_PROCESS_PRIORITY
                // Boost the priority of the process once it has been running for a while. This is useful in testing environments, since some test cases may be
                // much more expensive than others (e.g., those working with 65k resolution video), and it is better for all tests if they just hurry up and
                // finish, rather than wasting resources for minutes at a time only to then time out and have higher chance to cause a test to run out of
                // memory (second part is mainly relevant for running locally).
                using var priorityBoostTimer = new Timer(
                    static state => BoostLongRunningProcessPriority((Process)state!),
                    process,
                    LongRunningProcessPriorityBoostDelay,
                    Timeout.InfiniteTimeSpan);
#endif

                // The output streams must be read while the process runs: a process that fills the buffer of a pipe nobody reads (64 KiB on Linux and macOS)
                // blocks until it is read, and on Windows processes will not exit until their output streams are read. A stream without a writer is read and
                // discarded.
                redirectTask = Task.WhenAll(
                    Task.Run(
                        async () => await RedirectStreamAsync(process.StandardOutput, standardOutputWriter ?? TextWriter.Null, cancellationToken)
                            .ConfigureAwait(false),
                        cancellationToken),
                    Task.Run(
                        async () => await RedirectStreamAsync(process.StandardError, standardErrorWriter ?? TextWriter.Null, cancellationToken)
                            .ConfigureAwait(false),
                        cancellationToken));

                try
                {
                    if (runAsynchronously)
                    {
                        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else if (cancellationToken == CancellationToken.None)
                    {
                        process.WaitForExit();
                    }
                    else
                    {
                        using var registration = cancellationToken.Register(() => KillProcessSafely(process));
                        process.WaitForExit();
                        cancellationToken.ThrowIfCancellationRequested(); // In case we exited due to cancellation.
                    }
                }
                catch (OperationCanceledException)
                {
                    KillProcessSafely(process);
                    throw;
                }
            }
            finally
            {
                semaphore.Release();
            }

            await redirectTask.ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            return process.ExitCode;
        }
        finally
        {
            process?.Dispose();
        }
    }

    // Note about queueingCallback: true means queued, false means dequeued - not called when never queued, and always called with false, even when throwing.
    // - Throwing from queueingCallback results in undefined behavior.
    // - If runAsynchronously is false, the callback should not yield (not a correctness issue though, just means we run on the thread pool instead).

    /// <summary>
    /// Runs a process for its exit code only: what it writes to standard output and standard error is read and discarded.
    /// </summary>
    public static ValueTask<int> RunProcessForExitCodeAsync(
        IAbsoluteFilePath fileName,
        IEnumerable<string> arguments,
        ProcessLifetime lifetime = ProcessLifetime.LongLived,
        Func<bool, ValueTask>? queueingCallback = null,
        CancellationToken cancellationToken = default)
    {
        return RunProcessAsyncImpl(
            fileName,
            arguments,
            standardOutputWriter: null,
            standardErrorWriter: null,
            lifetime,
            runAsynchronously: true,
            queueingCallback,
            cancellationToken);
    }

    public static async ValueTask<(string Output, string Error, int ReturnCode)> RunProcessToStringAsync(
        IAbsoluteFilePath fileName,
        IEnumerable<string> arguments,
        ProcessLifetime lifetime = ProcessLifetime.LongLived,
        Func<bool, ValueTask>? queueingCallback = null,
        CancellationToken cancellationToken = default,
        bool runAsynchronously = true)
    {
        using StringWriter standardOutputWriter = new();
        using StringWriter standardErrorWriter = new();

        int returnCode = await RunProcessAsyncImpl(
            fileName,
            arguments,
            standardOutputWriter,
            standardErrorWriter,
            lifetime,
            runAsynchronously,
            queueingCallback,
            cancellationToken).ConfigureAwait(false);

        return (standardOutputWriter.ToString(), standardErrorWriter.ToString(), returnCode);
    }

    public static async ValueTask<string> RunProcessToStringWithErrorHandlingAsync(
        IAbsoluteFilePath fileName,
        IEnumerable<string> arguments,
        ProcessLifetime lifetime = ProcessLifetime.LongLived,
        Func<bool, ValueTask>? queueingCallback = null,
        CancellationToken cancellationToken = default,
        bool runAsynchronously = true)
    {
        using StringWriter standardOutputWriter = new();
        using TailStringWriter standardErrorWriter = new(MaxKeptStandardErrorLength);

        int returnCode = await RunProcessAsyncImpl(
            fileName,
            arguments,
            standardOutputWriter,
            standardErrorWriter,
            lifetime,
            runAsynchronously,
            queueingCallback,
            cancellationToken).ConfigureAwait(false);

        if (returnCode != 0)
        {
#if DEBUG || CUSTOM_HWACCEL_MODE
            StringBuilder sb = new();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Process exited with code {returnCode}.");
            sb.AppendLine(CultureInfo.InvariantCulture, $"ExecutablePath: {fileName.PathExport}");
            sb.AppendLine("Arguments: " + string.Join(" ", arguments));
            sb.AppendLine("StandardError:");
            sb.AppendLine(standardErrorWriter.ToString());
            sb.AppendLine("StandardOutput:");
            sb.AppendLine(standardOutputWriter.ToString());
            string msg = sb.ToString();
#else
            string msg = string.Create(CultureInfo.InvariantCulture, $"Process exited with code {returnCode}.");
#endif
            var err = new InvalidOperationException(msg);
            err.Data["ReturnCode"] = returnCode;
            err.Data["ExecutablePath"] = fileName.PathExport;
            err.Data["Arguments"] = arguments;
            err.Data["StandardError"] = standardErrorWriter.ToString();
            err.Data["StandardOutput"] = standardOutputWriter.ToString();
            throw err;
        }

        return standardOutputWriter.ToString();
    }

    public static async ValueTask RunProcessWithErrorHandlingAsync(
        IAbsoluteFilePath fileName,
        IEnumerable<string> arguments,
        TextWriter? standardOutputWriter,
        ProcessLifetime lifetime = ProcessLifetime.LongLived,
        bool runAsynchronously = true,
        Func<bool, ValueTask>? queueingCallback = null,
        CancellationToken cancellationToken = default)
    {
        using TailStringWriter standardErrorWriter = new(MaxKeptStandardErrorLength);

        int returnCode = await RunProcessAsyncImpl(
            fileName,
            arguments,
            standardOutputWriter,
            standardErrorWriter,
            lifetime,
            runAsynchronously,
            queueingCallback,
            cancellationToken).ConfigureAwait(false);

        if (returnCode != 0)
        {
#if DEBUG || CUSTOM_HWACCEL_MODE
            StringBuilder sb = new();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Process exited with code {returnCode}.");
            sb.AppendLine(CultureInfo.InvariantCulture, $"ExecutablePath: {fileName.PathExport}");
            sb.AppendLine("Arguments: " + string.Join(" ", arguments));
            sb.AppendLine("StandardError:");
            sb.AppendLine(standardErrorWriter.ToString());
            string msg = sb.ToString();
#else
            string msg = string.Create(CultureInfo.InvariantCulture, $"Process exited with code {returnCode}.");
#endif
            var err = new InvalidOperationException(msg);
            err.Data["ReturnCode"] = returnCode;
            err.Data["ExecutablePath"] = fileName.PathExport;
            err.Data["Arguments"] = arguments;
            err.Data["StandardError"] = standardErrorWriter.ToString();
            throw err;
        }
    }

    /// <summary>
    /// A text writer that keeps only the last characters written to it, up to a maximum length.
    /// </summary>
    private sealed class TailStringWriter(int maxLength) : TextWriter
    {
        private readonly StringBuilder _builder = new();

        public override Encoding Encoding => Encoding.Unicode;

        public override void Write(char value)
        {
            _builder.Append(value);
            TrimIfNeeded();
        }

        public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

        public override void Write(ReadOnlySpan<char> buffer)
        {
            if (buffer.Length > maxLength)
                buffer = buffer[^maxLength..];

            _builder.Append(buffer);
            TrimIfNeeded();
        }

        public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override string ToString() => _builder.Length > maxLength ? _builder.ToString(_builder.Length - maxLength, maxLength) : _builder.ToString();

        // Trimming back to the maximum length only once twice that is reached moves each character at most once on average.
        private void TrimIfNeeded()
        {
            if (_builder.Length >= 2 * maxLength)
                _builder.Remove(0, _builder.Length - maxLength);
        }
    }
}
