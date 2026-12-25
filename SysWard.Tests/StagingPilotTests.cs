using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SysWard.Tests;

public class StagingPilotTests
{
#if STAGING_PILOT
    [Fact]
    public void PilotHasNoServiceEntryPoint()
    {
        Assert.Equal(typeof(StagingPilot), typeof(AgentConfiguration).Assembly.EntryPoint?.DeclaringType);
        Assert.Throws<InvalidOperationException>(() => StagingPilot.CreateClient("https://sysward.com"));
    }

    [Fact]
    public void PilotUsesOnlyItsOwnRootAndOnlineRevocation()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Lab", key, HashAlgorithmName.SHA256);
        using var root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var handler = StagingPilot.CreateHandler(root);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
        var policy = Assert.IsType<X509ChainPolicy>(handler.SslOptions.CertificateChainPolicy);
        Assert.Equal(X509ChainTrustMode.CustomRootTrust, policy.TrustMode);
        Assert.Equal(root, Assert.Single(policy.CustomTrustStore.Cast<X509Certificate2>()));
        Assert.Equal(X509RevocationMode.Online, policy.RevocationMode);
        Assert.Equal(X509RevocationFlag.ExcludeRoot, policy.RevocationFlag);
        Assert.Equal(X509VerificationFlags.NoFlag, policy.VerificationFlags);
        Assert.Equal("1.3.6.1.5.5.7.3.1", Assert.Single(policy.ApplicationPolicy.Cast<Oid>()).Value);
    }
#else
    [Fact]
    public void OrdinaryAgentExcludesPilot()
    {
        var agent = typeof(AgentConfiguration).Assembly;
        Assert.Equal("SysWard", agent.GetName().Name);
        Assert.Null(agent.GetType("SysWard.StagingPilot"));
    }
#endif
}
