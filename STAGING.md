# Run the Windows staging probe

The pilot build runs the connection test once against `https://staging.sysward.com`.
It uses the machine identity, pings the API, submits a report and requests the jobs list.
It never runs jobs or installs a service.
The ordinary agent excludes the pilot entry point.

Use a dedicated Windows QA guest with the .NET 10 SDK.
Keep the installed service and its enrollment unchanged.
Use the same private staging account for every observation.
Measure the original agent IDs before and after each deployment.

From the repository root, run the tests and build the probe in a new private directory.
Keep that directory separate from regular releases.

```powershell
dotnet test SysWard.Tests/SysWard.Tests.csproj
dotnet test SysWard.Tests/SysWard.Tests.csproj -p:StagingPilot=true
$dir = Join-Path $env:TEMP ([guid]::NewGuid().ToString("N"))
dotnet publish SysWard.csproj -p:StagingPilot=true -c Release -o $dir
```

Obtain the public staging CA certificate through the authenticated lab control plane.
Save only that certificate as `staging-ca.pem` beside `SysWard.StagingPilot.dll`.
Restrict write access to the operator.
Never import the certificate into Windows.

Before a live run, make sure that all staging proxies serve the pilot certificate.
Use the signed list and proxy probe in the web repository.
Run `dotnet SysWard.StagingPilot.dll` from the private directory without arguments.
Supply one staging API key through redirected standard input from the authorized test harness.
Keep the key out of command arguments, logs and files.

The probe uses the [TLS chain policy](https://learn.microsoft.com/en-us/dotnet/api/system.net.security.sslclientauthenticationoptions.certificatechainpolicy?view=net-10.0) for its own HTTP client.
It requires the staging root, hostname and online revocation status.
It refuses redirects.
Exit code 0 means that all three requests succeeded.
Exit code 1 indicates a certificate, connection or reporting failure.
Exit code 2 indicates incorrect arguments or input.
Use the server report timestamp to make sure that the original ID checked in.
