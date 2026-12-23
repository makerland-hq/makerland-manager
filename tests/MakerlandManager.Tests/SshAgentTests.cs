using MakerlandManager.Core.Ssh;

namespace MakerlandManager.Tests;

public class SshAgentTests
{
    private const string Description = """
        (stdin):1:
                Type: ecdsa-sha2-nistp256-cert-v01@openssh.com user certificate
                Public key: ECDSA-CERT SHA256:abc
                Signing CA: ECDSA SHA256:def (using ecdsa-sha2-nistp256)
                Key ID: "someone@example.com (3df59553)"
                Serial: 1
                Valid: from 2026-12-14T12:23:44 to 2026-12-14T20:23:44
                Principals: 
                        example\someone
                        someone
                Critical Options: (none)
                Extensions: 
                        permit-pty
        """;

    [Fact]
    public void ParsesACertificate()
    {
        var certificate = SshAgent.Parse(Description)!;

        Assert.Equal("someone@example.com (3df59553)", certificate.KeyId);
        Assert.Equal(["example\\someone", "someone"], certificate.Principals);
        Assert.Equal(TimeSpan.FromHours(8), certificate.ValidTo - certificate.ValidFrom);
        Assert.Equal("ECDSA SHA256:def", certificate.SigningCa);
    }

    [Fact]
    public void IgnoresWhatIsNotACertificate() => Assert.Null(SshAgent.Parse("not a certificate"));
}
