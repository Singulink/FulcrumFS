using System.Text.Json;
using Microsoft.Extensions.Options;

namespace FulcrumFS.Remote.Host;

/// <summary>
/// The program that runs the FulcrumFS service, or a command for its operator (see <see cref="HostCommands"/>).
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (HostCommands.TryRun(args, Console.Out, Console.Error, out int exitCode))
            return exitCode;

        try
        {
            var app = Create(args);

            await using (app.ConfigureAwait(false))
            {
                await StartAsync(app).ConfigureAwait(false);
                await app.WaitForShutdownAsync().ConfigureAwait(false);
            }

            return 0;
        }
        catch (Exception ex) when (GetProblems(ex) is { } problems)
        {
            // What the operator has to change says more without the stack trace.
            await Console.Error.WriteLineAsync("The service cannot start:").ConfigureAwait(false);

            foreach (string problem in problems)
                await Console.Error.WriteLineAsync($"- {problem}").ConfigureAwait(false);

            await Console.Error.WriteLineAsync(
                $"The file appsettings.json is read from the current directory, '{Environment.CurrentDirectory}', unless --contentRoot names another one.")
                .ConfigureAwait(false);

            return HostCommands.ErrorExitCode;
        }
    }

    private static WebApplication Create(string[] args)
    {
        try
        {
            return RemoteHost.Create(args);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Such as a directory of the configuration that does not exist, or a file of it that the account has no right to read.
            throw new RemoteHostException($"A file or directory that the service needs for its start cannot be used: {ex.Message}");
        }
    }

    private static async Task StartAsync(WebApplication app)
    {
        try
        {
            await app.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not RemoteHostException)
        {
            // Such as an address that is in use. The host of the application has logged the whole exception.
            throw new RemoteHostException(ex.Message);
        }
    }

    // Returns the lines that say what is wrong, or null for a failure that is not one of the configuration.
    private static IEnumerable<string>? GetProblems(Exception exception)
    {
        return exception switch {
            OptionsValidationException ex => ex.Failures,
            RemoteHostException => [exception.Message],

            // Of a file of the configuration. The message of the reader of JSON is left out: it can repeat a part of the file, which can be a key.
            InvalidDataException { InnerException: FormatException { InnerException: JsonException json } } =>
                [$"{exception.Message} It is not valid JSON at line {json.LineNumber + 1}, position {json.BytePositionInLine + 1}."],
            InvalidDataException { InnerException: FormatException inner } => [$"{exception.Message} {inner.Message} The case of a name does not matter."],
            InvalidDataException { InnerException: { } inner } => [$"{exception.Message} {inner.Message}"],

            // Of the arguments. The message repeats the argument, with its value.
            FormatException => ["An argument is not a setting. The forms are --name value and --name=value."],

            _ => null,
        };
    }
}
