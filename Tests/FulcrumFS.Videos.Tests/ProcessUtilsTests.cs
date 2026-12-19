using System.Globalization;
using PrefixClassName.MsTest;
using Shouldly;
using Singulink.IO;

namespace FulcrumFS.Videos;

/// <summary>
/// Tests for <see cref="ProcessUtils"/> with a child process that writes far more than a pipe buffer (64 KiB on Linux and macOS) to both of its output
/// streams. The streams must be read while the process runs, or it blocks on the first full pipe and never exits.
/// </summary>
[PrefixTestClass]
public sealed class ProcessUtilsTests
{
    // 6000 numbered lines with 50 more characters each: about 340 KB.
    private const int LineCount = 6000;

    private static readonly string Padding = new('x', 50);

    private static readonly string ExpectedOutput = string.Concat(Enumerable.Range(1, LineCount)
        .Select(i => string.Create(CultureInfo.InvariantCulture, $"{i} {Padding}{Environment.NewLine}")));

    public TestContext TestContext { get; set; }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RunProcessToString_LargeOutput_Completes()
    {
        var (fileName, arguments) = GetChildProcess(exitCode: 0);

        var (output, error, returnCode) = await ProcessUtils.RunProcessToStringAsync(fileName, arguments, cancellationToken: TestContext.CancellationToken);

        returnCode.ShouldBe(0);
        output.ShouldBe(ExpectedOutput);
        error.ShouldBe(ExpectedOutput);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RunProcessToStringWithErrorHandling_LargeOutputAndFailure_KeepsTailOfError()
    {
        var (fileName, arguments) = GetChildProcess(exitCode: 3);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ProcessUtils.RunProcessToStringWithErrorHandlingAsync(fileName, arguments, cancellationToken: TestContext.CancellationToken));

        ex.Data["ReturnCode"].ShouldBe(3);
        ex.Data["StandardOutput"].ShouldBe(ExpectedOutput);
        ex.Data["StandardError"].ShouldBe(ExpectedOutput[^ProcessUtils.MaxKeptStandardErrorLength..]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RunProcessWithErrorHandling_LargeOutputAndFailure_KeepsTailOfError()
    {
        var (fileName, arguments) = GetChildProcess(exitCode: 3);
        using var outputWriter = new StringWriter();

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ProcessUtils.RunProcessWithErrorHandlingAsync(fileName, arguments, outputWriter, cancellationToken: TestContext.CancellationToken));

        ex.Data["ReturnCode"].ShouldBe(3);
        ex.Data["StandardError"].ShouldBe(ExpectedOutput[^ProcessUtils.MaxKeptStandardErrorLength..]);
        outputWriter.ToString().ShouldBe(ExpectedOutput);
    }

    // Gets a shell command that writes ExpectedOutput to standard output and then to standard error, and exits with the specified code.
    private static (IAbsoluteFilePath FileName, string[] Arguments) GetChildProcess(int exitCode)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = FilePath.ParseAbsolute(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
            string loop = $"for /l %i in (1,1,{LineCount}) do @";

            return (cmd, ["/d", "/c", $"({loop}echo %i {Padding}) & ({loop}(echo %i {Padding})1>&2) & exit {exitCode}"]);
        }

        string lines = $"i=1; while [ $i -le {LineCount} ]; do echo \"$i {Padding}\"; i=$((i+1)); done";

        return (FilePath.ParseAbsolute("/bin/sh"), ["-c", $"lines() {{ {lines}; }}; lines; lines >&2; exit {exitCode}"]);
    }
}
