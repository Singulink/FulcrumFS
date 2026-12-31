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
            var app = RemoteHost.Create(args);

            await using (app.ConfigureAwait(false))
                await app.RunAsync().ConfigureAwait(false);

            return 0;
        }
        catch (OptionsValidationException ex)
        {
            // What the operator has to change says more without the stack trace.
            await Console.Error.WriteLineAsync("The configuration of the service is not valid:").ConfigureAwait(false);

            foreach (string failure in ex.Failures)
                await Console.Error.WriteLineAsync($"- {failure}").ConfigureAwait(false);

            await Console.Error.WriteLineAsync($"The file appsettings.json is read from the current directory, '{Environment.CurrentDirectory}'.")
                .ConfigureAwait(false);

            return HostCommands.ErrorExitCode;
        }
    }
}
