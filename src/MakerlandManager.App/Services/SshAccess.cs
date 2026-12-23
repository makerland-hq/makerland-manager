using MakerlandManager.Core.Ssh;

namespace MakerlandManager.App.Services;

/// <summary>
/// What the SSH agent holds, and the user's sign-in command, shared by every window. Checks asked for while one runs
/// join it, and a sign-in asked for while one runs joins that. Events are raised on thread-pool threads.
/// </summary>
public sealed class SshAccess(Func<ISignIn?> currentSignIn, Func<CancellationToken, Task<SshAgentStatus>> readAgent) : IDisposable
{
    public SshAccess(ISignIn? signIn, Func<CancellationToken, Task<SshAgentStatus>> readAgent)
        : this(() => signIn, readAgent)
    {
    }

    private readonly Lock gate = new();
    private readonly CancellationTokenSource closing = new();
    private Task<SignInResult>? signingIn;
    private Task<SshAgentStatus>? checking;
    private long issued;
    private long applied;
    private SshAgentStatus? status;
    private volatile string? signInError;

    public event EventHandler? Changed;

    /// <summary>Raised after a sign-in that worked.</summary>
    public event EventHandler? SignedIn;

    public SshAgentStatus? Status
    {
        get
        {
            lock (gate)
            {
                return status;
            }
        }
    }

    public bool CanSignIn => currentSignIn() is not null;

    public string? SignInCommand => currentSignIn()?.Command;

    public bool IsSigningIn => signingIn is not null;

    /// <summary>Why the last sign-in failed, or null.</summary>
    public string? SignInError => signInError;

    public bool NeedsSignIn => SignInPolicy.NeedsSignIn(Status);

    /// <summary>Reads the agent, or joins the read already going.</summary>
    public Task<SshAgentStatus> CheckAsync()
    {
        lock (gate)
        {
            return checking ??= ReadAsync(++issued);
        }
    }

    /// <summary>Reads the agent anew, not joining a read that began before now.</summary>
    private Task<SshAgentStatus> CheckAgainAsync()
    {
        lock (gate)
        {
            return checking = ReadAsync(++issued);
        }
    }

    /// <remarks>A read that finishes after a later one began keeps its answer to itself, so status never goes back in time.</remarks>
    private async Task<SshAgentStatus> ReadAsync(long read)
    {
        await Task.Yield();
        SshAgentStatus result;
        try
        {
            result = await readAgent(closing.Token);
            lock (gate)
            {
                if (read > applied)
                {
                    applied = read;
                    status = result;
                }
            }
        }
        finally
        {
            lock (gate)
            {
                if (read == issued)
                {
                    checking = null;
                }
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    /// <summary>Runs the sign-in command, or joins the run already going, then reads the agent again.</summary>
    public Task<SignInResult> SignInAsync()
    {
        if (currentSignIn() is not { } signIn)
        {
            return Task.FromResult(new SignInResult(false, "No sign-in command is set in Settings."));
        }

        Task<SignInResult> run;
        var started = false;
        lock (gate)
        {
            if (signingIn is null)
            {
                signingIn = Task.Run(() => RunAsync(signIn), CancellationToken.None);
                started = true;
            }

            run = signingIn;
        }

        if (started)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return run;
    }

    private async Task<SignInResult> RunAsync(ISignIn command)
    {
        SignInResult result;
        try
        {
            result = await command.RunAsync(closing.Token);
        }
        catch (Exception e)
        {
            result = new SignInResult(false, e.Message);
        }

        signInError = result.Error;
        lock (gate)
        {
            signingIn = null;
        }

        await CheckAgainAsync();
        if (result.Succeeded)
        {
            SignedIn?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    /// <summary>Stops a sign-in or a read still running.</summary>
    public void Dispose() => closing.Cancel();
}
