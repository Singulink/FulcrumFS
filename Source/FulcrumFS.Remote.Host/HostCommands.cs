namespace FulcrumFS.Remote.Host;

/// <summary>
/// The commands of the program. The first argument is the name of the command, and without one the program runs the service.
/// </summary>
internal static class HostCommands
{
    /// <summary>
    /// The exit code of a program or a command that failed.
    /// </summary>
    public const int ErrorExitCode = 1;

    private const string Usage = """
        Without a command the program runs the service. Arguments that begin with -- are settings, as the file appsettings.json has them. A change of a
        setting takes effect when the service is started again, and so does the removal of a key.

        Settings of the program:
          --urls <address>          The address to listen on, such as https://*:5001. Without one it is http://localhost:5000.
          --AllowWithoutTls true    Lets the service listen without TLS on an address that other machines reach, for a proxy that ends TLS.
          --contentRoot <directory> The directory that appsettings.json is in, if it is not the current one.

        Commands:
          new-key <id> <right>...   Makes an access key, with the rights backup-read or backup-write, and prints it with its entry for the configuration.
          help                      Shows this text.
        """;

    /// <summary>
    /// Runs the command that the arguments name.
    /// </summary>
    /// <param name="args">The arguments of the program.</param>
    /// <param name="output">Gets what the command prints.</param>
    /// <param name="error">Gets what went wrong.</param>
    /// <param name="exitCode">The exit code of the command.</param>
    /// <returns><see langword="false"/> if the arguments name no command, so the program is to run the service.</returns>
    public static bool TryRun(string[] args, TextWriter output, TextWriter error, out int exitCode)
    {
        exitCode = 0;

        switch (args)
        {
            case ["new-key", var id, .. var rights]:
                exitCode = CreateKey(id, rights, output, error);
                return true;

            case ["help" or "--help" or "-h", ..]:
                output.WriteLine(Usage);
                return true;

            // Settings come in the forms --name value, --name=value, /name value and name=value.
            case [] or [['-' or '/', ..], ..]:
            case [var first, ..] when first.Contains('='):
                return false;

            case ["new-key"]:
                error.WriteLine("The ID of the key is missing.");
                break;

            default:
                // It is not repeated, since it can be a key that was put in the wrong place.
                error.WriteLine("There is no command with the name that was given.");
                break;
        }

        error.WriteLine();
        error.WriteLine(Usage);
        exitCode = ErrorExitCode;

        return true;
    }

    private static int CreateKey(string id, string[] rights, TextWriter output, TextWriter error)
    {
        RemoteServerKey key;

        try
        {
            key = RemoteServerKey.Create(id, rights);
        }
        catch (ArgumentException ex)
        {
            error.WriteLine(ex.Message);
            return ErrorExitCode;
        }

        output.WriteLine("The key, for the client. It is secret, and it cannot be shown again:");
        output.WriteLine(key.Key);
        output.WriteLine();
        output.WriteLine("The entry for \"Keys\" of an area in the configuration of the service, which has to be started again:");
        output.WriteLine(key.ConfigurationEntry);

        return 0;
    }
}
