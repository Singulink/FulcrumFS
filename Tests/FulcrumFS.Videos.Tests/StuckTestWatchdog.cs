using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace FulcrumFS.Videos;

// Reports what a test is waiting on once it has run for far longer than any test should. A test that hangs is otherwise reported as timed out and
// nothing else: the processes it started are ended with it, and what it hung on is gone by then.
//
// A report names the processes that the test host started and are still running, what each of them is blocked in where the system says (Linux), who
// else holds the pipes that the test host reads, and the state of the thread pool and of the process slots. It goes to the test's own output, to
// standard error, and to a file that the CI workflow prints.
internal static class StuckTestWatchdog
{
    // Two reports say whether a process is working or blocked, by the processor time between them. More say nothing new.
    private const int MaxReports = 3;

    private static readonly TimeSpan _reportAfter = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan _reportEvery = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _lookEvery = TimeSpan.FromSeconds(20);

    private static readonly ConcurrentDictionary<TestContext, RunningTest> _running = new();
    private static readonly object _sync = new();
    private static Thread? _thread;

    public static string ReportFile { get; } = Path.Combine(
        Environment.GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } runnerTemp ? runnerTemp : Path.GetTempPath(), "fulcrumfs-stuck-tests.log");

    public static void Enter(TestContext context)
    {
        _running[context] = new RunningTest(Stopwatch.GetTimestamp());

        if (_thread is null)
        {
            lock (_sync)
            {
                // A thread of its own: a hang that has taken every thread of the pool would keep a timer from firing.
                _thread ??= new Thread(Watch) { IsBackground = true, Name = "Stuck test watchdog" };

                if (!_thread.IsAlive)
                    _thread.Start();
            }
        }
    }

    public static void Exit(TestContext context) => _running.TryRemove(context, out _);

    private static void Watch()
    {
        while (true)
        {
            Thread.Sleep(_lookEvery);

            foreach (var (context, test) in _running)
            {
                var elapsed = Stopwatch.GetElapsedTime(test.Began);

                if (elapsed < test.NextReportAfter || test.Reports >= MaxReports)
                    continue;

                test.NextReportAfter = elapsed + _reportEvery;
                test.Reports++;

                try
                {
                    Write(context, GetReport(context, elapsed));
                }
                catch (Exception ex)
                {
                    Write(context, $"Stuck test watchdog: the report could not be made: {ex}");
                }
            }
        }
    }

    private static void Write(TestContext context, string report)
    {
        try
        {
            context.WriteLine(report);
        }
        catch
        {
            // The test has ended meanwhile.
        }

        Console.Error.WriteLine(report);

        try
        {
            lock (_sync)
                File.AppendAllText(ReportFile, report + Environment.NewLine);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string GetReport(TestContext context, TimeSpan elapsed)
    {
        var report = new StringBuilder();

        report.AppendLine(CultureInfo.InvariantCulture, $"=== Stuck test: {context.TestDisplayName ?? context.TestName} has run for {elapsed:hh\\:mm\\:ss} ({DateTime.UtcNow:u})");

        ThreadPool.GetAvailableThreads(out int availableWorkers, out int availableIO);
        ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIO);
        report.AppendLine(CultureInfo.InvariantCulture, $"Thread pool: {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} pending items, {maxWorkers - availableWorkers} workers and {maxIO - availableIO} I/O threads busy");

        report.Append("Process slots free:");

        foreach (var field in typeof(ProcessUtils).GetFields(BindingFlags.Static | BindingFlags.NonPublic).Where(f => f.FieldType == typeof(SemaphoreSlim)))
            report.Append(CultureInfo.InvariantCulture, $" {field.Name}={(field.GetValue(null) is SemaphoreSlim semaphore ? semaphore.CurrentCount : "none")}");

        report.AppendLine();
        report.AppendLine(CultureInfo.InvariantCulture, $"Other tests running: {string.Join(", ", _running.Keys.Where(c => c != context).Select(c => c.TestDisplayName ?? c.TestName))}");

        if (OperatingSystem.IsLinux())
            AppendLinuxProcesses(report);
        else
            AppendProcesses(report);

        return report.ToString();
    }

    // Where the system does not say what a process is blocked in: the tools by name, with how long each has run and the processor time it has used. A
    // time that does not grow between two reports is a process that is blocked, and one that does is a process that is working.
    private static void AppendProcesses(StringBuilder report)
    {
        foreach (string name in (string[])["ffmpeg", "ffprobe"])
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    report.AppendLine(CultureInfo.InvariantCulture, $"Process {process.Id} ({name}): started {process.StartTime.ToUniversalTime():u}, processor time {process.TotalProcessorTime}, {process.Threads.Count} threads");
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    report.AppendLine(CultureInfo.InvariantCulture, $"Process {process.Id} ({name}): {ex.Message}");
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }

    private static void AppendLinuxProcesses(StringBuilder report)
    {
        int self = Environment.ProcessId;
        var all = new List<(int Id, int Parent, string Name, string Stat)>();

        foreach (string directory in Directory.EnumerateDirectories("/proc"))
        {
            // The line is "pid (name) state parent ...", and the name can hold spaces and brackets, so the fields are taken from the last bracket on.
            if (int.TryParse(Path.GetFileName(directory), CultureInfo.InvariantCulture, out int id) && ReadText($"{directory}/stat") is { } stat &&
                stat.LastIndexOf(')') is > 0 and var end && stat.IndexOf('(') is > 0 and var start)
            {
                string[] fields = stat[(end + 2)..].Split(' ');

                if (fields.Length > 1 && int.TryParse(fields[1], CultureInfo.InvariantCulture, out int parent))
                    all.Add((id, parent, stat[(start + 1)..end], stat[(end + 2)..]));
            }
        }

        // The processes that the test host started, and the ones those started.
        var children = new List<int> { self };

        for (int i = 0; i < children.Count; i++)
            children.AddRange(all.Where(p => p.Parent == children[i]).Select(p => p.Id));

        if (children.Count == 1)
            report.AppendLine("Processes started by the test host: none");

        foreach (int id in children)
        {
            var (_, _, name, stat) = all.First(p => p.Id == id);
            string[] fields = stat.Split(' ');

            // After the name: state, parent, ..., user time (field 12 here), system time, ..., thread count (field 18), ..., start time.
            report.AppendLine(CultureInfo.InvariantCulture, $"Process {id} ({name}){(id == self ? ", the test host" : null)}: state {fields[0]}, user ticks {fields.ElementAtOrDefault(11)}, system ticks {fields.ElementAtOrDefault(12)}, {fields.ElementAtOrDefault(17)} threads");

            if (id != self)
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"  Command line: {Shorten(ReadText($"/proc/{id}/cmdline")?.Replace('\0', ' '), 1500)}");

                foreach (int descriptor in (int[])[0, 1, 2])
                    report.AppendLine(CultureInfo.InvariantCulture, $"  Descriptor {descriptor}: {ReadLink($"/proc/{id}/fd/{descriptor}")}");
            }

            // What each thread is in: the number of the system call, and for a read or a write its first argument, which is the descriptor. On x64, 0
            // is read, 1 write, 7 poll, 202 futex (a wait on a lock or a condition), 232 epoll_wait, 61 wait4 and 230 clock_nanosleep.
            var calls = new Dictionary<string, int>();

            if (Directory.Exists($"/proc/{id}/task"))
            {
                foreach (string task in Directory.EnumerateDirectories($"/proc/{id}/task"))
                {
                    string[] call = (ReadText($"{task}/syscall") ?? "unreadable").Trim().Split(' ');
                    string key = $"{ReadText($"{task}/comm")?.Trim()}: {call[0]}{(call.Length > 1 && call[0] is "0" or "1" ? $" (descriptor {call[1]})" : null)}";

                    calls[key] = calls.GetValueOrDefault(key) + 1;
                }
            }

            foreach (var (call, count) in calls.OrderByDescending(c => c.Value).Take(40))
                report.AppendLine(CultureInfo.InvariantCulture, $"  {count} thread(s) of {call}");
        }

        // A read of a pipe ends when every writer has closed it. A pipe of a process that has ended, which another process still holds open, keeps
        // the read from ending: each pipe that the test host has open is listed with whoever else has it.
        if (!Directory.Exists($"/proc/{self}/fd"))
            return;

        var pipes = Directory.EnumerateFiles($"/proc/{self}/fd")
            .Select(f => (Descriptor: Path.GetFileName(f), Target: ReadLink(f)))
            .Where(f => f.Target.StartsWith("pipe:", StringComparison.Ordinal))
            .ToList();

        foreach (var pipe in pipes.GroupBy(p => p.Target))
        {
            var holders = new List<string>();

            foreach (var (id, _, name, _) in all.Where(p => p.Id != self))
            {
                try
                {
                    holders.AddRange(Directory.EnumerateFiles($"/proc/{id}/fd")
                        .Where(f => ReadLink(f) == pipe.Key)
                        .Select(f => string.Create(CultureInfo.InvariantCulture, $"{id} ({name}) as {Path.GetFileName(f)}")));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another user's process, or one that has ended.
                }
            }

            report.AppendLine(CultureInfo.InvariantCulture, $"Test host descriptor(s) {string.Join(", ", pipe.Select(p => p.Descriptor))} -> {pipe.Key}, also open in: {(holders.Count > 0 ? string.Join("; ", holders) : "nobody")}");
        }
    }

    private static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ReadLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget ?? "not a link";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unreadable";
        }
    }

    private static string? Shorten(string? value, int length) => value is { Length: var actual } && actual > length ? value[..length] + "..." : value;

    private sealed class RunningTest(long began)
    {
        public long Began { get; } = began;

        public TimeSpan NextReportAfter { get; set; } = _reportAfter;

        public int Reports { get; set; }
    }
}
