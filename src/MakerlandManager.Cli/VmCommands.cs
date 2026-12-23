using System.CommandLine;
using MakerlandManager.Core.Images;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Vms;

namespace MakerlandManager.Cli;

/// <summary>The commands that change hosts, other than <c>vm create</c>.</summary>
internal static class VmCommands
{
    private static Option<string> Name() => new("--name") { Description = "The VM's name.", Required = true };

    public static Command Start() => Change("start", "Start a VM.", [], "Started", (vms, vm, _, ct) => vms.StartAsync(vm, ct));

    public static Command Stop()
    {
        var off = new Option<bool>("--turn-off") { Description = "Cut the power instead of asking the guest to shut down." };
        return Change("stop", "Shut a VM down.", [off], "Stopped", (vms, vm, result, ct) => result.GetValue(off) ? vms.TurnOffAsync(vm, ct) : vms.ShutDownAsync(vm, ct));
    }

    public static Command Restart() => Change("restart", "Restart a VM's guest.", [], "Restarted", (vms, vm, _, ct) => vms.RestartAsync(vm, ct));

    public static Command Finish()
    {
        var outcome = new Option<string>("--result") { Description = "How provisioning went: complete or failed.", Required = true };
        outcome.AcceptOnlyFromAmong("complete", "failed");
        return Change("finish", "Record that provisioning finished, for a guest that couldn't report it. Clears the sensitive values in the VM's notes.",
            [outcome], "Finished provisioning of", (vms, vm, result, ct) => vms.FinishProvisioningAsync(vm, result.GetValue(outcome) == "complete", ct));
    }

    public static Command Delete()
    {
        var name = Name();
        var disks = new Option<bool>("--delete-disks") { Description = "Also delete its disks and folder. Disks outside its folder are always kept." };
        var yes = new Option<bool>("--yes", "-y") { Description = "Don't ask." };
        return Session.Command("delete", "Delete a VM that is off, and its clustered role.", [name, disks, yes], async (session, result, cancellationToken) =>
        {
            if (await session.FindVmAsync(result.GetValue(name)!, cancellationToken) is not { } vm)
            {
                return ExitCode.NotFound;
            }

            if (!result.GetValue(yes))
            {
                if (Console.IsInputRedirected)
                {
                    return Fail.With(ExitCode.Usage, "Pass --yes to delete without being asked.");
                }

                Console.Error.Write($"Delete {vm.Name} on {vm.Host}{(result.GetValue(disks) ? " and its disks" : ", keeping its disks")}? This can't be undone. [y/N] ");
                if ((await Task.Run(Console.ReadLine, CancellationToken.None).WaitAsync(cancellationToken))?.Trim().ToLowerInvariant() is not ("y" or "yes"))
                {
                    return Fail.With(ExitCode.Canceled, "Nothing was deleted.");
                }
            }

            var deleted = await new HyperVVmControl(session.Hosts).DeleteAsync(Ref(session, vm), result.GetValue(disks), cancellationToken);
            Console.Error.WriteLine($"Deleted {vm.Name} on {vm.Host}.");
            foreach (var kept in deleted.Kept)
            {
                Console.Error.WriteLine($"Kept {kept}");
            }

            return deleted.Failed.Count == 0 ? 0 : Fail.With(ExitCode.Failed, $"Left to remove by hand: {string.Join("; ", deleted.Failed)}");
        });
    }

    public static Command Import()
    {
        var file = new Argument<FileInfo>("file") { Description = "A .vhdx on this machine." };
        var library = new Option<string>("--library") { Description = "The image library to copy it to.", Required = true };
        return Session.Command("import", "Copy a VHDX to an image library, over SFTP.", [file, library], async (session, result, cancellationToken) =>
        {
            var wanted = result.GetValue(library)!;
            if (session.Settings.Libraries.FirstOrDefault(l => string.Equals(l.Name, wanted, StringComparison.OrdinalIgnoreCase)) is not { } to)
            {
                return Fail.With(ExitCode.NotFound, $"No library named {wanted}.");
            }

            await session.Hosts.CheckSignInAsync(cancellationToken);
            var host = await session.Inventory.FindReaderAsync(to, cancellationToken);
            var importer = new ImageImporter(session.Hosts, new SftpUpload(() => Session.User(session.Settings, result.GetValue(Session.SshUser))));
            var progress = Console.IsErrorRedirected ? null : new Progress<ImportProgress>(p => Console.Error.Write($"\r{p.Percent,3:0}% of {p.TotalBytes / (double)(1 << 30):0.0} GB"));
            await importer.ImportAsync(result.GetValue(file)!.FullName, to, host, progress, cancellationToken);
            Console.Error.WriteLine($"\rCopied {result.GetValue(file)!.Name} to {to.Name} through {host.Name}.");
            return 0;
        });
    }

    private static Command Change(string verb, string description, Option[] options, string done, Func<IVmControl, VmRef, ParseResult, CancellationToken, Task> change)
    {
        var name = Name();
        return Session.Command(verb, description, [name, .. options], async (session, result, cancellationToken) =>
        {
            if (await session.FindVmAsync(result.GetValue(name)!, cancellationToken) is not { } vm)
            {
                return ExitCode.NotFound;
            }

            await change(new HyperVVmControl(session.Hosts), Ref(session, vm), result, cancellationToken);
            Console.Error.WriteLine($"{done} {vm.Name} on {vm.Host}.");
            return 0;
        });
    }

    private static VmRef Ref(Session session, VmSummary vm) => new(vm.Id, vm.Name, session.Inventory.Find(vm.Host));
}
