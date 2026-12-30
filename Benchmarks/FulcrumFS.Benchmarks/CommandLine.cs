using System.Globalization;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// The command and the options that the program was started with.
/// </summary>
internal sealed class CommandLine
{
    public const string CompareCommand = "compare";
    public const string RunCommand = "run";
    public const string ListCommand = "list";

    /// <summary>
    /// The command that the program starts itself with to leave transactions unfinished. It is not for users.
    /// </summary>
    public const string LeaveUnfinishedCommand = "leave-unfinished";

    public const string Usage = """
        Usage:
          FulcrumFS.Benchmarks compare --root <directory> --baseline <executable> [--repetitions <n>] [--quick] [--scenario <name>]... [--note <text>]
              Runs the scenarios with this build and with the baseline build alternately, and writes a report to <root>/results.
          FulcrumFS.Benchmarks run --root <directory> [--quick] [--scenario <name>]...
              Runs the scenarios with this build only.
          FulcrumFS.Benchmarks list
              Lists the scenarios of this build.

        Options:
          --root <directory>       The directory to work in, on the volume to measure: one that is empty, does not exist, or was used by this program before.
          --baseline <executable>  The executable of the build with -p:FulcrumFSBaseline=true.
          --repetitions <n>        How many times each scenario is run with each version. The default is 2.
          --quick                  Uses small counts, to try the program out. The numbers mean nothing.
          --scenario <name>        Runs only this scenario, by its name (add-small) or with a level of concurrency (add-small-c32). Can be repeated.
          --note <text>            A line for the report, such as the kind of storage.
        """;

    private CommandLine(string command) => Command = command;

    public string Command { get; }

    public string? Root { get; private set; }

    public string? Baseline { get; private set; }

    public int Repetitions { get; private set; } = 2;

    public bool IsQuick { get; private set; }

    public List<string> Scenarios { get; } = [];

    public string? Note { get; private set; }

    /// <summary>
    /// Gets the file that the results of <see cref="RunCommand"/> or the answer of <see cref="ListCommand"/> are written to for the process that started this
    /// one, which then has taken the root already.
    /// </summary>
    public string? Json { get; private set; }

    public string? Repo { get; private set; }

    public int Count { get; private set; }

    /// <summary>
    /// Reads the arguments of the program.
    /// </summary>
    /// <exception cref="UsageException">The arguments are not valid.</exception>
    public static CommandLine Parse(string[] args)
    {
        if (args is not [string command, ..] || command is not (CompareCommand or RunCommand or ListCommand or LeaveUnfinishedCommand))
            throw new UsageException(Usage);

        var commandLine = new CommandLine(command);

        for (int i = 1; i < args.Length; i++)
        {
            string option = args[i];

            switch (option)
            {
                case "--root":
                    commandLine.Root = GetValue();
                    break;
                case "--baseline":
                    commandLine.Baseline = GetValue();
                    break;
                case "--repetitions":
                    commandLine.Repetitions = GetCount();
                    break;
                case "--quick":
                    commandLine.IsQuick = true;
                    break;
                case "--scenario":
                    commandLine.Scenarios.Add(GetValue());
                    break;
                case "--note":
                    commandLine.Note = GetValue();
                    break;
                case "--json":
                    commandLine.Json = GetValue();
                    break;
                case "--repo":
                    commandLine.Repo = GetValue();
                    break;
                case "--count":
                    commandLine.Count = GetCount();
                    break;
                default:
                    throw new UsageException($"'{option}' is not an option.\n\n{Usage}");
            }

            string GetValue() => ++i < args.Length ? args[i] : throw new UsageException($"'{option}' needs a value.\n\n{Usage}");

            int GetCount()
            {
                if (int.TryParse(GetValue(), NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count > 0)
                    return count;

                throw new UsageException($"'{option}' needs a whole number above zero.");
            }
        }

        return commandLine;
    }

    public string GetRequired(string? value, string option) => value ?? throw new UsageException($"'{Command}' needs {option}.\n\n{Usage}");
}
