using System.Diagnostics;
using System.Globalization;
using FulcrumFS.Benchmarks.Adapters;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// Leaves a repository as a process does that ends in the middle of its transactions.
/// </summary>
internal static class UnfinishedTransactions
{
    private const string ReadyLine = "ready";

    /// <summary>
    /// Starts this program again to add files in transactions that it does not end, and returns when that process is gone.
    /// </summary>
    public static async Task LeaveInNewProcessAsync(string directory, int fileCount)
    {
        var startInfo = new ProcessStartInfo(ChildProcess.OwnExecutable) { RedirectStandardOutput = true, UseShellExecute = false };
        startInfo.ArgumentList.Add(CommandLine.LeaveUnfinishedCommand);
        startInfo.ArgumentList.Add("--repo");
        startInfo.ArgumentList.Add(directory);
        startInfo.ArgumentList.Add("--count");
        startInfo.ArgumentList.Add(fileCount.ToString(CultureInfo.InvariantCulture));

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The process could not be started.");
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (output.Trim() is not ReadyLine)
            throw new InvalidOperationException($"The process that leaves transactions unfinished failed with exit code {process.ExitCode}.");
    }

    /// <summary>
    /// Adds files to a repository, each in a transaction that is not ended, and kills this process.
    /// </summary>
    public static async Task LeaveAndDieAsync(string directory, int fileCount)
    {
        byte[] content = ScenarioContext.CreateContent(ScenarioContext.SmallFileLength);
        var repo = await ScenarioContext.OpenRepoAsync(directory);

        await ScenarioContext.RunSetUpAsync(
            fileCount, _ => repo.AddWithoutEndingAsync(new MemoryStream(content, writable: false), FileProcessingPipeline.Empty));

        await Console.Out.WriteLineAsync(ReadyLine);
        await Console.Out.FlushAsync();

        // Nothing is disposed and no handler of the end of the process runs.
        using var process = Process.GetCurrentProcess();
        process.Kill();

        await Task.Delay(Timeout.Infinite);
    }
}
