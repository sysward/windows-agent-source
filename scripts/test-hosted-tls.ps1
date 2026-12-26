# Run the published check-in client's TLS policy without loading an enrollment or submitting a report.
param(
    [Parameter(Mandatory=$true)][string]$PublishedDirectory,
    [switch]$Hosted
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PublishedDirectory).Path
foreach ($name in 'RestSharp.dll','SysWard.dll','RestSharp.Serializers.NewtonsoftJson.dll','Newtonsoft.Json.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $root $name) -PathType Leaf)) { throw "Missing $name" }
}
$work = Join-Path ([IO.Path]::GetTempPath()) ('sysward-tls-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -Type Directory -Path $work
try {
    Push-Location $work
    try {
        @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="RestSharp"><HintPath>RestSharp.dll</HintPath></Reference>
  </ItemGroup>
</Project>
'@ | Set-Content -Encoding UTF8 Probe.csproj
        '<configuration><packageSources><clear /></packageSources></configuration>' | Set-Content -Encoding UTF8 NuGet.Config
        Copy-Item -LiteralPath (Join-Path $root 'RestSharp.dll') -Destination .
        @'
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RestSharp;

var assembly = Assembly.LoadFrom(Path.Combine(args[0], "SysWard.dll"));
var factory = assembly.GetType("SysWard.SysWard", true).GetMethod("CreateClient",
    BindingFlags.Static | BindingFlags.NonPublic) ?? throw new InvalidOperationException();
RestClient Client(string endpoint) => (RestClient)factory.Invoke(null, new object[] {endpoint});

static string Field(string text, string key) {
    string prefix = key + "=";
    return text.Split('\n').Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..].TrimEnd('\r');
}

static string Classify(string trace) => (Field(trace, "tls"), Field(trace, "kex")) switch {
    ("TLSv1.3", "X25519MLKEM768" or "SecP256r1MLKEM768" or "SecP384r1MLKEM1024") => "hybrid",
    ("TLSv1.3" or "TLSv1.2", "X25519" or "P-256" or "P-384" or "P-521") => "classical",
    _ => throw new InvalidDataException("Unrecognized TLS evidence.")
};
if (Classify("tls=TLSv1.3\nkex=X25519MLKEM768\n") != "hybrid" ||
    Classify("tls=TLSv1.3\nkex=X25519\n") != "classical") throw new Exception();
foreach (string bad in new[]{"tls=TLSv1.3", "tls=TLSv1.3\nkex=unknown",
    "tls=TLSv1.3\nkex=X25519\nkex=X25519MLKEM768", "tls=TLSv1.2\nkex=X25519MLKEM768"}) {
    try { Classify(bad); }
    catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { continue; }
    throw new Exception("Accepted ambiguous evidence.");
}

using var key = RSA.Create(2048);
var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var names = new SubjectAlternativeNameBuilder();
names.AddIpAddress(IPAddress.Loopback);
request.CertificateExtensions.Add(names.Build());
using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
// Schannel needs a key container while the loopback server runs.
// Import the fixture in memory with automatic cleanup on disposal.
using var cert = X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pfx), null,
    X509KeyStorageFlags.UserKeySet);
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var probe = Task.Run(async () => {
    using var tcp = await listener.AcceptTcpClientAsync(timeout.Token);
    using var stream = new SslStream(tcp.GetStream());
    try {
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {ServerCertificate=cert}, timeout.Token);
        if (await stream.ReadAsync(new byte[1], timeout.Token) > 0)
            throw new InvalidOperationException("Application data reached an untrusted listener.");
    } catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException) {}
});
using (var client = Client("https://" + listener.LocalEndpoint)) {
    var failed = await client.ExecuteAsync(new RestRequest("/"), timeout.Token);
    await probe;
    Exception cause = failed.ErrorException;
    while (cause != null && cause is not System.Security.Authentication.AuthenticationException)
        cause = cause.InnerException;
    if (failed.IsSuccessful || cause == null) throw new Exception("Missing TLS rejection.");
}
Console.WriteLine("The published client rejected the untrusted certificate.");
if (args.Length == 2 && args[1] == "hosted") {
    var uri = new Uri("https://sysward.com/cdn-cgi/trace");
    using var client = Client(uri.GetLeftPart(UriPartial.Authority));
    var response = await client.ExecuteAsync(new RestRequest(uri.AbsolutePath));
    if (response.StatusCode != HttpStatusCode.OK || response.ResponseUri != uri || response.Content == null)
        throw new Exception("The hosted TLS probe did not return a direct response.");
    var label = Classify(response.Content);
    Console.WriteLine($"Hosted probe {Field(response.Content, "tls")} {Field(response.Content, "kex")} {label}");
}
'@ | Set-Content -Encoding UTF8 Program.cs
        dotnet build Probe.csproj --configuration Release --nologo --disable-build-servers --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw 'TLS probe build failed.' }
        $mode = if ($Hosted) { 'hosted' } else { 'offline' }
        dotnet ./bin/Release/net10.0-windows/Probe.dll $root $mode
        if ($LASTEXITCODE -ne 0) { throw 'TLS probe failed.' }
    } finally { Pop-Location }
} finally { Remove-Item -LiteralPath $work -Recurse -Force }
