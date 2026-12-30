using System.Globalization;

namespace FulcrumFS.Benchmarks;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // Numbers look the same on every machine.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        try
        {
            var commandLine = CommandLine.Parse(args);

            switch (commandLine.Command)
            {
                case CommandLine.CompareCommand:
                    return await CompareAsync(commandLine);

                case CommandLine.RunCommand:
                    return await RunAsync(commandLine);

                case CommandLine.ListCommand:
                    List(commandLine);
                    return 0;

                default:
                    await UnfinishedTransactions.LeaveAndDieAsync(commandLine.GetRequired(commandLine.Repo, "--repo"), commandLine.Count);
                    return 1;
            }
        }
        catch (UsageException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 2;
        }
        catch (OperationCanceledException)
        {
            await Console.Error.WriteLineAsync("Stopped.");
            return 1;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.ToString());
            return 1;
        }
    }

    private static async Task<int> CompareAsync(CommandLine commandLine)
    {
        using var stop = new CancellationTokenSource();

        // The first Ctrl+C ends the comparison in order: the report so far is kept and the work directory is deleted. A second one ends the process at once.
        Console.CancelKeyPress += (_, e) => {
            e.Cancel = !stop.IsCancellationRequested;
            stop.Cancel();
        };

        string rootPath = commandLine.GetRequired(commandLine.Root, "--root");
        string baseline = commandLine.GetRequired(commandLine.Baseline, "--baseline");

        using var root = BenchmarkRoot.Take(rootPath, commandLine.IsQuick);
        return await new Comparison(commandLine, root, baseline).RunAsync(stop.Token) ? 0 : 1;
    }

    private static async Task<int> RunAsync(CommandLine commandLine)
    {
        string rootPath = commandLine.GetRequired(commandLine.Root, "--root");
        bool isChild = commandLine.Json is not null;

        var infos = BuildInfo.Create().Scenarios;
        var selected = Scenarios.All.Where((_, i) => infos[i].IsSelected(commandLine.Scenarios)).ToList();

        if (selected.Count is 0)
            throw new UsageException("This build has no such scenario. 'list' shows the scenarios.");

        using var root = isChild ? BenchmarkRoot.Join(rootPath) : BenchmarkRoot.Take(rootPath, commandLine.IsQuick);

        try
        {
            var results = new List<ScenarioResult>();

            foreach (var scenario in selected)
            {
                var result = await ScenarioRunner.RunAsync(scenario, root, commandLine.IsQuick);
                results.Add(result);
                Console.WriteLine(Report.FormatLine(result));
            }

            if (isChild)
                JsonFile.Write(commandLine.Json!, results);
        }
        finally
        {
            // That of a child belongs to the process that started it, whose later passes use what is in it.
            if (!isChild)
                root.DeleteWorkDirectory();
        }

        return 0;
    }

    private static void List(CommandLine commandLine)
    {
        var info = BuildInfo.Create();

        if (commandLine.Json is not null)
        {
            JsonFile.Write(commandLine.Json, info);
            return;
        }

        Console.WriteLine($"{info.Target}: FulcrumFS {info.FulcrumFSVersion}");

        foreach (var scenario in info.Scenarios)
            Console.WriteLine($"  {scenario.Id,-26} {scenario.Description}");
    }
}
