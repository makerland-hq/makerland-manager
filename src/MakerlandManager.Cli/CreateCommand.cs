using System.CommandLine;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Settings;
using Proof.Notes;

namespace MakerlandManager.Cli;

internal static class CreateCommand
{
    public static Command Build(Option<string> output, Option<string> query)
    {
        var spec = new Option<string>("--spec")
        {
            Description = "A YAML file with the VM's settings, as the app's Save as vm.yaml writes it, or - for standard input.",
            Required = true,
        };
        var name = new Option<string>("--name") { Description = "The VM's name, in place of the spec's." };
        var image = new Option<string>("--image") { Description = "The image's path in the library, in place of the spec's." };
        var cluster = new Option<string>("--cluster") { Description = "The cluster to run the VM on, in place of the spec's target and its affinity. Not with --host." };
        var host = new Option<string>("--host") { Description = "The host to run the VM on, unclustered, in place of the spec's target. An FQDN needs no settings. Not with --cluster." };
        var allowed = new Option<string[]>("--allowed-host")
        {
            Description = "A host of the cluster the VM may run on, in place of the spec's; repeat it for more. The VM never runs on any other, and stays down while these are.",
        };
        var preferred = new Option<string[]>("--preferred-host") { Description = "A host of the cluster to run the VM on when it's up, in place of the spec's; repeat it for more, best first." };
        var dryRun = new Option<bool>("--dry-run")
        {
            Description = "Check the spec, print the VM's notes with secrets left out, and check the host if there is one to check. Changes nothing.",
        };

        var command = new Command("create", """
            Deploy a VM from a library image.

            The admin password comes from MM_ADMIN_PASSWORD, and a domain join's from MM_DOMAIN_PASSWORD; when they are
            unset and the spec isn't on standard input, mm asks for them.

            Examples:
              mm vm create --spec web01.yaml
              mm vm create --spec web.yaml --name web02 --cluster lab-cl01
              mm vm create --spec web01.yaml --allowed-host hv01 --allowed-host hv02 --preferred-host hv02
              mm vm create --spec web01.yaml --dry-run
            """)
        {
            spec, name, image, cluster, host, allowed, preferred, dryRun,
        };
        command.Validators.Add(result =>
        {
            if (result.GetValue(cluster) is not null && result.GetValue(host) is not null)
            {
                result.AddError("Give --cluster or --host, not both.");
            }
        });

        command.SetAction(async (result, cancellationToken) =>
        {
            try
            {
                return await RunAsync(new Arguments(
                    result.GetValue(spec)!, result.GetValue(name), result.GetValue(image), result.GetValue(cluster), result.GetValue(host),
                    result.GetValue(allowed) ?? [], result.GetValue(preferred) ?? [],
                    result.GetValue(Session.SshUser), result.GetValue(dryRun), result.GetValue(output), result.GetValue(query)), cancellationToken);
            }
            catch (Exception e)
            {
                return Fail.With(e);
            }
        });
        return command;
    }

    private sealed record Arguments(string Spec, string? Name, string? Image, string? Cluster, string? Host, string[] Allowed, string[] Preferred, string? SshUser, bool DryRun, string? Output, string? Query);

    private static async Task<int> RunAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        VmSpec vm;
        try
        {
            vm = SpecFile.Read(arguments.Spec == "-" ? await Console.In.ReadToEndAsync(cancellationToken) : await File.ReadAllTextAsync(arguments.Spec, cancellationToken));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or YamlDotNet.Core.YamlException)
        {
            return Fail.With(ExitCode.Usage, $"Couldn't read the spec: {e.Message}");
        }

        vm.Name = arguments.Name ?? vm.Name;
        vm.Image = arguments.Image ?? vm.Image;
        vm.Target = TargetOf(vm.Target, arguments.Cluster, arguments.Host, arguments.Allowed, arguments.Preferred);

        var interactive = arguments.Spec != "-" && !Console.IsInputRedirected;
        var secrets = new VmSecrets
        {
            AdminPassword = vm.Provision ? await SecretAsync("MM_ADMIN_PASSWORD", "Admin password", interactive, cancellationToken) : "",
            DomainPassword = vm.Provision && vm.Os == GuestOs.Windows && vm.DomainJoin ? await SecretAsync("MM_DOMAIN_PASSWORD", "Domain join password", interactive, cancellationToken) : "",
        };

        byte[]? initScript = null;
        if (vm.Provision && vm.InitScript is { Length: > 0 } script)
        {
            try
            {
                initScript = await File.ReadAllBytesAsync(script, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail.With(ExitCode.Usage, $"Couldn't read the init script: {e.Message}");
            }
        }

        var problems = Validation.Check(vm, secrets);
        if (problems.Count > 0)
        {
            return Fail.With(ExitCode.Usage, string.Join(Environment.NewLine, problems.Select(p => $"{p.Section}: {p.Message}")));
        }

        string notes;
        try
        {
            notes = FirstBoot.Notes(vm, secrets, null, initScript);
        }
        catch (VmMetadataException e)
        {
            return Fail.With(ExitCode.Usage, e.Message);
        }

        var settings = ClientSettings.Load();
        await using var session = new Session(settings ?? new ClientSettings(), arguments.SshUser);
        if (arguments.DryRun)
        {
            Console.Write(FirstBoot.RedactedNotes(vm, secrets, null, initScript));
            Console.Error.WriteLine($"Notes: {notes.Length:N0} of {VmMetadataBlockBuilder.MaxNotesLength:N0} characters.");
            if (settings is null && !NamesAddress(vm.Target))
            {
                return 0;
            }
        }

        if (await FindHostAsync(session, vm, cancellationToken) is not { } host)
        {
            return ExitCode.NotFound;
        }

        var deployer = new HyperVDeployer(session.Hosts);
        var request = new DeployRequest(vm, secrets, host, initScript);
        try
        {
            if (arguments.DryRun)
            {
                Console.Error.WriteLine(await deployer.CheckAsync(request, cancellationToken));
                return 0;
            }

            var deployed = await deployer.DeployAsync(request, new StepPrinter(), cancellationToken);
            var value = DeploymentSummary.Of(deployed, vm);
            return Output.Write(arguments.Output ?? "json", arguments.Query, value, [value],
                new("Name", v => v.Name), new("Host", v => v.Host), new("MAC", v => v.Mac), new("Provisioning", v => v.Provisioning), new("Id", v => v.Id));
        }
        catch (DeployException e)
        {
            var message = $"{DeployPlan.Title(e.Step)}: {SignIn.Explain(e.InnerException as SignInRequiredException) ?? e.Message}";
            return Fail.With(
                e.InnerException is SignInRequiredException ? ExitCode.SignInRequired : e.Canceled ? ExitCode.Canceled : ExitCode.Failed,
                e.Leftovers is { Any: true } leftovers ? $"{message}{Environment.NewLine}{leftovers}" : message);
        }
    }

    /// <summary>The spec's target with what the command line gives in its place.</summary>
    internal static VmTarget TargetOf(VmTarget target, string? cluster, string? host, string[] allowed, string[] preferred)
    {
        target = cluster is not null ? VmTarget.OnCluster(cluster) : host is not null ? VmTarget.OnHost(host) : target;
        return allowed.Length + preferred.Length == 0 ? target : target with
        {
            Affinity = NodeAffinity.Of(allowed.Length > 0 ? allowed : target.AllowedHosts, preferred.Length > 0 ? preferred : target.PreferredHosts),
        };
    }

    /// <summary>Whether the target is a host by a name that can be connected to as it is.</summary>
    private static bool NamesAddress(VmTarget target) => target.IsHost && target.Name.Contains('.');

    /// <summary>The host to make the VM on; null after saying why there isn't one.</summary>
    private static async Task<HostRef?> FindHostAsync(Session session, VmSpec vm, CancellationToken cancellationToken)
    {
        if (NamesAddress(vm.Target))
        {
            return HostRef.At(vm.Target.Name);
        }

        if (session.Settings.Hosts.Count == 0)
        {
            Fail.With(ExitCode.NotFound, $"The settings name no hosts to find {vm.Target.Name} by. Add one, or give a host's FQDN.");
            return null;
        }

        var kind = vm.Target.IsCluster ? "cluster" : "host";
        var targets = await session.Inventory.GetTargetsAsync(cancellationToken);
        if (targets.FirstOrDefault(t => t.Is(vm.Target)) is not { } target)
        {
            Fail.With(ExitCode.NotFound, $"No {kind} named {vm.Target.Name}. Those that answered: {string.Join(", ", targets.Where(t => t.IsCluster == vm.Target.IsCluster).Select(t => t.Name))}.");
            return null;
        }

        var options = await session.Inventory.GetOptionsAsync(target, cancellationToken);
        if (options.BuildHost(vm.Target, options.Libraries.FirstOrDefault(l => l.IsAt(vm.Library)), out var problem) is not { } best)
        {
            Fail.With(ExitCode.NotFound, problem!);
            return null;
        }

        return best;
    }

    /// <summary>Prints each step as it goes, in order: unlike <see cref="Progress{T}"/>, on the thread that reports it.</summary>
    private sealed class StepPrinter : IProgress<StepUpdate>
    {
        private string last = "";

        public void Report(StepUpdate update)
        {
            var took = update.Took is { } t ? $" ({t.TotalSeconds:0} s)" : "";
            var line = update.State switch
            {
                StepState.Done => $"✓ {DeployPlan.Title(update.Step)}{took}: {update.Detail}",
                StepState.Failed => $"✗ {DeployPlan.Title(update.Step)}{took}: {update.Detail}",
                StepState.Running when update.Detail.Length > 0 => $"… {DeployPlan.Title(update.Step)}: {update.Detail}",
                _ => last,
            };
            if (line != last)
            {
                Console.Error.WriteLine(line);
                last = line;
            }
        }
    }

    private static async Task<string> SecretAsync(string variable, string prompt, bool interactive, CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value)
        {
            return value;
        }

        if (!interactive)
        {
            return "";
        }

        Console.Error.Write($"{prompt}: ");
        var text = new System.Text.StringBuilder();
        while (true)
        {
            // ReadKey can't be canceled, so Ctrl+C leaves it behind for the exit to end.
            var key = await Task.Run(() => Console.ReadKey(intercept: true), CancellationToken.None).WaitAsync(cancellationToken);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return text.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
    }
}
