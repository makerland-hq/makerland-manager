namespace MakerlandManager.Core.Ssh;

/// <summary>Whether what the SSH agent holds can reach the hosts. Plain keys pass, as they may be enough.</summary>
public static class SignInPolicy
{
    public static bool NeedsSignIn(SshAgentStatus? status) => Problem(status) is not null;

    /// <summary>Why no host can be reached, or null when one may be.</summary>
    public static string? Problem(SshAgentStatus? status) => status?.State switch
    {
        SshAgentState.NoAgent => OperatingSystem.IsWindows()
            ? "The OpenSSH Authentication Agent service isn't running, so no host can be reached. Set it to start automatically in Services, then try again."
            : "No SSH agent is running, so no host can be reached.",
        SshAgentState.NoKeys => "The SSH agent has no certificate. Sign in, then try again.",
        SshAgentState.CertificateExpired => "The SSH certificate has expired. Sign in, then try again.",
        _ => null,
    };
}
