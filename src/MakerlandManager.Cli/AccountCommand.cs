using System.CommandLine;
using MakerlandManager.Core.Ssh;

namespace MakerlandManager.Cli;

internal static class AccountCommand
{
    public static Command Show(Option<string> output, Option<string> query)
    {
        var command = new Command("show", "Show the SSH agent's keys and when the certificate expires.");
        command.SetAction(async (result, cancellationToken) =>
        {
            var status = await SshAgent.GetStatusAsync(cancellationToken: cancellationToken);
            var certificate = status.Best(DateTimeOffset.UtcNow) ?? status.Certificates.MaxBy(c => c.ValidTo);
            var value = new { state = status.State, keyCount = status.KeyCount, certificates = status.Certificates };
            var fields = new (string, object?)[]
            {
                ("State", status.State), ("Keys", status.KeyCount), ("Key ID", certificate?.KeyId),
                ("Principals", certificate is null ? null : string.Join(", ", certificate.Principals)),
                ("Expires", certificate?.ValidTo.ToLocalTime().ToString("yyyy-MM-dd HH:mm")), ("Issuer", certificate?.SigningCa),
            };
            var written = Output.Write(result.GetValue(output), result.GetValue(query), value, fields,
                new Column<(string, object?)>("Field", f => f.Item1), new Column<(string, object?)>("Value", f => f.Item2));
            return written != 0 ? written : SignInPolicy.NeedsSignIn(status) ? ExitCode.SignInRequired : 0;
        });
        return command;
    }
}
