using System.CommandLine;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Settings;

namespace MakerlandManager.Cli;

/// <summary>What one command that reaches hosts uses: the settings, and connections that close when it ends.</summary>
internal sealed class Session : IAsyncDisposable
{
    private readonly HostPool pool;

    public Session(ClientSettings settings, string? sshUser = null)
    {
        Settings = settings;
        Hosts = new SshHostSessions(User(settings, sshUser));
        pool = new HostPool(Hosts);
        Inventory = new HyperVInventory(pool, settings);
    }

    public static readonly Option<string> SshUser = new("--ssh-user")
    {
        Description = "The user to sign in to hosts as. Defaults to MM_SSH_USER, then sshUser in the settings, then your own user name.",
        Recursive = true,
    };

    public ClientSettings Settings { get; }

    public SshHostSessions Hosts { get; }

    public HyperVInventory Inventory { get; }

    public static string? User(ClientSettings? settings, string? option) =>
        option is { Length: > 0 } ? option : (settings ?? new ClientSettings()).UserToSignInAs;

    /// <exception cref="InvalidDataException">There are no settings, or they aren't valid.</exception>
    public static Session Open(ParseResult result) =>
        new(ClientSettings.Load() ?? throw new InvalidDataException(
            $"No settings at {ClientSettings.DefaultPath}. Write one naming your hosts, such as {{ \"hosts\": [\"hv01.example.com\"] }}, or point MM_SETTINGS at one."),
            result.GetValue(SshUser));

    /// <summary>Reads every host, saying on stderr which didn't answer.</summary>
    public async Task<InventorySnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var snapshot = await Inventory.GetAsync(cancellationToken: cancellationToken);
        foreach (var host in snapshot.Clusters.SelectMany(c => c.Nodes).Concat(snapshot.StandaloneHosts).Where(h => !h.Online))
        {
            Console.Error.WriteLine($"{host.Name} is offline: {host.Error}");
        }

        return snapshot;
    }

    /// <summary>The one VM of that name, or null after saying why there isn't one.</summary>
    public async Task<VmSummary?> FindVmAsync(string name, CancellationToken cancellationToken)
    {
        var matches = (await ReadAsync(cancellationToken)).Vms
            .Where(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 1)
        {
            return matches[0];
        }

        Fail.With(ExitCode.NotFound, matches.Count == 0 ? $"No VM named {name}." : $"{matches.Count} VMs are named {name}, on {string.Join(", ", matches.Select(m => m.Host))}.");
        return null;
    }

    public ValueTask DisposeAsync() => pool.DisposeAsync();

    /// <summary>A command that opens a session, runs, and turns whatever goes wrong into an error and an exit code.</summary>
    public static Command Command(string name, string description, Symbol[] symbols, Func<Session, ParseResult, CancellationToken, Task<int>> run)
    {
        var command = new Command(name, description);
        foreach (var symbol in symbols)
        {
            switch (symbol)
            {
                case Option option: command.Options.Add(option); break;
                case Argument argument: command.Arguments.Add(argument); break;
            }
        }

        command.SetAction(async (result, cancellationToken) =>
        {
            try
            {
                await using var session = Open(result);
                return await run(session, result, cancellationToken);
            }
            catch (Exception e)
            {
                return Fail.With(e);
            }
        });
        return command;
    }
}
