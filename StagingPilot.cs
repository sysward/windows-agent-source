using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RestSharp;
using RestSharp.Serializers.NewtonsoftJson;

namespace SysWard;

// This entry point replaces Program.cs only in a dedicated pilot build.
// It cannot install a service, run jobs or read the installed enrollment.
internal static class StagingPilot
{
    private const string Origin = "https://staging.sysward.com";
    private static X509Certificate2? root;

    public static int Main(string[] args)
    {
        if (args.Length != 0 || !Console.IsInputRedirected) return 2;
        var key = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 512 || key.Any(char.IsControl)) return 2;

        // Suppress diagnostic payloads, the machine UID and job contents.
        Console.SetOut(TextWriter.Null);
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "staging-ca.pem");
            using var ca = X509Certificate2.CreateFromPem(File.ReadAllText(path));
            root = ca;
            if (SysWard.TestConnection(new AgentConfiguration(Origin, key)))
            {
                Console.Error.WriteLine("Staging accepted the ping, report and jobs request.");
                return 0;
            }
        }
        catch (Exception)
        {
            // Do not emit request data from exception messages.
        }
        Console.Error.WriteLine("The Windows staging probe failed.");
        return 1;
    }

    internal static RestClient CreateClient(string baseUrl)
    {
        if (baseUrl != Origin || root == null) throw new InvalidOperationException();
        var options = new RestClientOptions(Origin)
        {
            FollowRedirects = false,
            Timeout = TimeSpan.FromSeconds(30)
        };
        return new RestClient(new HttpClient(CreateHandler(root)), options, disposeHttpClient: true,
            configureSerialization: s => s.UseNewtonsoftJson());
    }

    internal static SocketsHttpHandler CreateHandler(X509Certificate2 ca)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            CustomTrustStore = { ca },
            ApplicationPolicy = { new Oid("1.3.6.1.5.5.7.3.1") },
            RevocationMode = X509RevocationMode.Online,
            RevocationFlag = X509RevocationFlag.ExcludeRoot,
            UrlRetrievalTimeout = TimeSpan.FromSeconds(5)
        };
        return handler;
    }
}
