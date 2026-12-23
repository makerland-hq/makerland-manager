using System.Diagnostics;
using System.Text;

namespace MakerlandManager.Core.Ssh;

public sealed record SignInResult(bool Succeeded, string? Error = null);

/// <summary>Runs the user's sign-in command, such as one that opens a browser and adds a certificate to the agent.</summary>
public interface ISignIn
{
    /// <summary>The command as the user wrote it, for showing.</summary>
    string Command { get; }

    Task<SignInResult> RunAsync(CancellationToken cancellationToken = default);
}

public sealed class SignInCommand(string command) : ISignIn
{
    /// <summary>Where a package manager puts tools, for an app started from the Dock with only the system PATH.</summary>
    private static readonly string[] ExtraPaths = OperatingSystem.IsWindows() ? [] : ["/opt/homebrew/bin", "/usr/local/bin"];

    public string Command => command;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(3);

    public async Task<SignInResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var words = Split(command);
        if (words.Count == 0)
        {
            return new SignInResult(false, "The sign-in command is empty.");
        }

        var start = new ProcessStartInfo(Resolve(words[0]))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var word in words.Skip(1))
        {
            start.ArgumentList.Add(word);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return new SignInResult(false, $"Couldn't run {words[0]}: {e.Message}");
        }

        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                return new SignInResult(false, $"Sign-in didn't finish within {Timeout.TotalMinutes:0} minutes.");
            }

            var said = await output + "\n" + await error;
            return process.ExitCode == 0
                ? new SignInResult(true)
                : new SignInResult(false, LastLine(said) ?? $"{words[0]} exited with {process.ExitCode}.");
        }
    }

    /// <summary>Splits a command line into words on spaces, keeping quoted runs whole.</summary>
    public static IReadOnlyList<string> Split(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        char? quote = null;
        var started = false;
        foreach (var c in line)
        {
            if (quote is not null)
            {
                if (c == quote)
                {
                    quote = null;
                }
                else
                {
                    word.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                (quote, started) = (c, true);
            }
            else if (char.IsWhiteSpace(c))
            {
                if (started)
                {
                    words.Add(word.ToString());
                    (word, started) = (new StringBuilder(), false);
                }
            }
            else
            {
                word.Append(c);
                started = true;
            }
        }

        if (started)
        {
            words.Add(word.ToString());
        }

        return words;
    }

    private static string Resolve(string file)
    {
        if (Path.IsPathRooted(file) || file.Contains(Path.DirectorySeparatorChar))
        {
            return file;
        }

        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return path.Concat(ExtraPaths).Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists) ?? file;
    }

    private static string? LastLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
}
