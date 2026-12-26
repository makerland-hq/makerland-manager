using System.Management.Automation;
using System.Management.Automation.Runspaces;
using MakerlandManager.Core.Ssh;

namespace MakerlandManager.Core.Hosts;

/// <summary>A PowerShell session on one Hyper-V host.</summary>
public interface IHostSession : IAsyncDisposable
{
    string Host { get; }

    /// <summary>
    /// Runs <paramref name="script"/>, whose <c>param()</c> block takes <paramref name="parameters"/>, in a scope of its
    /// own: nothing it defines outlives it.
    /// </summary>
    /// <exception cref="HostCommandException">
    /// The script wrote an error or threw, or the session closed, before or during the call; then
    /// <see cref="HostCommandException.Disconnected"/> is set.
    /// </exception>
    Task<IReadOnlyList<PSObject>> InvokeAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="InvokeAsync"/>, for a script that uses the FailoverClusters module, which has to run in Windows
    /// PowerShell: through PowerShell 7 its objects lose their nested properties and can't be piped between its cmdlets.
    /// </summary>
    Task<IReadOnlyList<PSObject>> InvokeClusterAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default) =>
        InvokeAsync(script, parameters, cancellationToken);
}

public interface IHostSessions
{
    Task<IHostSession> OpenAsync(string host, CancellationToken cancellationToken = default);

    /// <summary>Checks, without reaching any host, that the user still holds what signs them in.</summary>
    /// <exception cref="SignInRequiredException">They don't.</exception>
    Task CheckSignInAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>The user has to sign in again before any host can be reached.</summary>
public sealed class SignInRequiredException(string message) : Exception(message);

public sealed class HostCommandException(string host, string message, Exception? inner = null, bool disconnected = false)
    : Exception($"{host}: {message}", inner)
{
    public string Host { get; } = host;

    /// <summary>The session is gone; a new one may work.</summary>
    public bool Disconnected { get; } = disconnected;
}

/// <summary>
/// PowerShell remoting over SSH, as <c>Enter-PSSession -HostName</c> does it: the system's <c>ssh</c> authenticates,
/// with whatever keys or certificates its agent holds.
/// </summary>
public sealed class SshHostSessions(Func<string?> userName, TimeProvider? time = null) : IHostSessions
{
    public SshHostSessions(string? userName = null, TimeProvider? time = null)
        : this(() => userName, time)
    {
    }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether <c>ssh</c> may ask on the console, as about an unknown host key. Without it such a connection fails at once.
    /// </summary>
    public bool AllowPrompts { get; init; } = true;

    /// <summary>The agent's status, from <see cref="SshAgent.GetStatusAsync"/> unless another reader is given.</summary>
    public Func<CancellationToken, Task<SshAgentStatus>>? ReadAgent { get; init; }

    public async Task CheckSignInAsync(CancellationToken cancellationToken = default)
    {
        var status = ReadAgent is { } read ? await read(cancellationToken) : await SshAgent.GetStatusAsync(time, cancellationToken);
        if (SignInPolicy.Problem(status) is { } problem)
        {
            throw new SignInRequiredException(problem);
        }
    }

    public async Task<IHostSession> OpenAsync(string host, CancellationToken cancellationToken = default)
    {
        if (!HostRef.IsValidAddress(host))
        {
            throw new HostCommandException(host, $"\"{host}\" isn't a host name or an IP address.");
        }

        // A link that dies silently, as when a laptop sleeps, ends the session in a minute rather than hanging it.
        var options = new System.Collections.Hashtable { ["ServerAliveInterval"] = "15", ["ServerAliveCountMax"] = "4" };
        if (!AllowPrompts)
        {
            options["BatchMode"] = "yes";
        }

        var connection = new SSHConnectionInfo(userName(), host, keyFilePath: null, port: 0, subsystem: null, (int)ConnectTimeout.TotalMilliseconds, options);
        var runspace = RunspaceFactory.CreateRunspace(connection);
        try
        {
            await Task.Run(runspace.Open, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            runspace.Dispose();
            throw new HostCommandException(host, $"Couldn't open a PowerShell session over SSH: {e.Message}", e, disconnected: true);
        }

        return new SshHostSession(host, runspace);
    }

    private sealed class SshHostSession(string host, Runspace runspace) : IHostSession
    {
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

        // A runspace runs one pipeline at a time. The gate is never disposed: a caller may still be queued on it.
        private readonly SemaphoreSlim gate = new(1, 1);
        private readonly CancellationTokenSource closing = new();
        private int disposed;

        public string Host => host;

        public async Task<IReadOnlyList<PSObject>> InvokeAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing.Token);
            try
            {
                return await RunAsync(script, parameters, linked.Token);
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw Closed();
            }
            catch (ObjectDisposedException e)
            {
                throw Closed(e);
            }
        }

        public Task<IReadOnlyList<PSObject>> InvokeClusterAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default) =>
            InvokeAsync(InWindowsPowerShell, new Dictionary<string, object?>
            {
                ["Script"] = script,
                ["Parameters"] = new System.Collections.Hashtable((parameters ?? new Dictionary<string, object?>()).ToDictionary()),
            }, cancellationToken);

        // The child process ends with the call.
        private const string InWindowsPowerShell = """
            param([string]$Script, [hashtable]$Parameters)
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            if ($PSVersionTable.PSEdition -ne 'Core') { return & ([scriptblock]::Create($Script)) @Parameters }
            $windows = New-PSSession -UseWindowsPowerShell
            try {
                Invoke-Command -Session $windows -ArgumentList $Script, $Parameters -ScriptBlock {
                    param([string]$Script, [hashtable]$Parameters)
                    $ProgressPreference = 'SilentlyContinue'
                    & ([scriptblock]::Create($Script)) @Parameters
                }
            } finally {
                Remove-PSSession $windows
            }
            """;

        private HostCommandException Closed(Exception? inner = null) =>
            new(host, "The session was closed.", inner, disconnected: true);

        private async Task<IReadOnlyList<PSObject>> RunAsync(string script, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var shell = PowerShell.Create();
                shell.Runspace = runspace;
                shell.AddScript(script, useLocalScope: true);
                foreach (var (name, value) in parameters ?? new Dictionary<string, object?>())
                {
                    shell.AddParameter(name, value);
                }

                await using var stop = cancellationToken.Register(() => shell.BeginStop(null, null));
                PSDataCollection<PSObject> output;
                try
                {
                    output = await shell.InvokeAsync();
                }
                catch (Exception e) when (e is RuntimeException or System.Management.Automation.Remoting.PSRemotingTransportException or InvalidRunspaceStateException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new HostCommandException(host, e.Message, e, disconnected: runspace.RunspaceStateInfo.State != RunspaceState.Opened);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (shell.Streams.Error.FirstOrDefault() is { } error)
                {
                    throw new HostCommandException(host, error.Exception?.Message ?? error.ToString(), error.Exception);
                }

                return output.ToList();
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>Stops the call in flight, if any, and fails the calls queued behind it, then closes the runspace.</summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }

            await closing.CancelAsync();
            var drained = await gate.WaitAsync(DrainTimeout);
            await Task.Run(runspace.Dispose);
            if (drained)
            {
                gate.Release();
            }
        }
    }
}
