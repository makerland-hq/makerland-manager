using System.CommandLine;
using System.CommandLine.Invocation;

namespace MakerlandManager.Cli;

internal static class Commands
{
    /// <summary>Runs one command line and returns its exit code.</summary>
    public static Task<int> RunAsync(string[] args)
    {
        var parsed = Root().Parse(args);
        if (parsed is { Errors.Count: > 0, Action: ParseErrorAction })
        {
            return Task.FromResult(Fail.With(ExitCode.Usage, string.Join(Environment.NewLine, parsed.Errors.Select(e => e.Message))));
        }

        // Ctrl+C lets a step that is making something finish, so what was made can be reported.
        return parsed.InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = TimeSpan.FromMinutes(2) });
    }

    private static RootCommand Root()
    {
        var output = new Option<string>("--output", "-o")
        {
            Description = "Output format: json, table, tsv or yaml. JSON when output is redirected.",
            Recursive = true,
        };
        output.AcceptOnlyFromAmong("json", "table", "tsv", "yaml");

        var query = new Option<string>("--query")
        {
            Description = "A JMESPath query applied to the result.",
            Recursive = true,
        };

        var root = new RootCommand("Makerland Manager: list, describe and deploy Hyper-V VMs over SSH.")
        {
            Options = { output, query, Session.SshUser },
        };
        root.Subcommands.Add(Group("account", "The SSH agent and its certificate.",
            AccountCommand.Show(output, query)));
        root.Subcommands.Add(Group("host", "Hyper-V hosts.",
            ReadCommands.HostList(output, query)));
        root.Subcommands.Add(Group("cluster", "Failover clusters.",
            ReadCommands.ClusterList(output, query)));
        root.Subcommands.Add(Group("vm", "Virtual machines.",
            ReadCommands.VmList(output, query),
            ReadCommands.VmShow(output, query),
            CreateCommand.Build(output, query),
            VmCommands.Start(),
            VmCommands.Stop(),
            VmCommands.Restart(),
            VmCommands.Finish(),
            VmCommands.Delete()));
        root.Subcommands.Add(Group("image", "Images in the libraries.",
            ReadCommands.ImageList(output, query),
            VmCommands.Import()));
        return root;
    }

    private static Command Group(string name, string description, params Command[] commands)
    {
        var group = new Command(name, description);
        foreach (var command in commands)
        {
            group.Subcommands.Add(command);
        }

        return group;
    }
}
