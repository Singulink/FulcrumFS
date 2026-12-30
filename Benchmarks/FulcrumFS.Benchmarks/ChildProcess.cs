using System.Diagnostics;
using System.Globalization;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// Runs a build of this program and waits for it.
/// </summary>
internal static class ChildProcess
{
    /// <summary>
    /// Gets the executable of this build.
    /// </summary>
    public static string OwnExecutable
    {
        get {
            string path = Environment.ProcessPath ?? throw new UsageException("The path of the running program is not known.");

            if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                throw new UsageException("The program starts itself again, so it has to be run as its own executable and not through 'dotnet <dll>'.");

            return path;
        }
    }

    /// <summary>
    /// Runs an executable and returns <see langword="null"/> if it succeeded, or else what it wrote to its standard error.
    /// </summary>
    public static async Task<string?> RunAsync(string executable, IEnumerable<string> arguments, TimeSpan timeLimit, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"'{executable}' could not be started.");

        // Both are read while the process runs, since a process whose output is not read stops once the pipe is full.
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeLimit);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();

            return string.Create(CultureInfo.InvariantCulture, $"It was stopped after {timeLimit.TotalMinutes:N0} minutes.");
        }

        await output;
        string errorText = (await error).Trim();

        if (process.ExitCode is 0)
            return null;

        return errorText.Length > 0 ? errorText : $"It ended with exit code {process.ExitCode}.";
    }
}
