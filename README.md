# SysWard Windows agent

The SysWard Windows agent runs as a Windows service. It reports installed software, available updates, and reboot status to SysWard. It applies selected Windows updates through Windows Update Agent and supports targeted Chocolatey package upgrades. It also inventories machine-wide WinGet installations and selected NuGet dependencies and .NET tools.

The x64 test matrix covers Windows 11 25H2 and 26H2 and Windows Server 2019, 2022, and 2025. Check the [SysWard Go agent](https://github.com/sysward/sysward-agent) for Linux and other Unix-like systems.

## Build and test

Run these commands on Windows with the .NET 10 SDK.

```powershell
dotnet test .\SysWard.sln -c Release
dotnet publish .\SysWard.csproj -c Release -r win-x64 --self-contained -o .\publish
Compress-Archive -Path .\publish\* -DestinationPath .\sysward-win-x64.zip
```

## Install

Download `install-sysward.ps1` from the [Windows agent releases](https://github.com/sysward/windows-agent-source/releases). Windows Authenticode covers the attached agent ZIP, installer and updater scripts, and update public key. Verify the installer in an elevated Windows PowerShell session before running it. Set `$expectedPublisher` to the publisher identity from your SysWard distribution instructions and `SYSWARD_API_KEY` to your organization's SysWard enrollment key.

```powershell
$signature = Get-AuthenticodeSignature -FilePath .\install-sysward.ps1
if ($signature.Status -ne 'Valid' -or !$signature.TimeStamperCertificate -or
    [string]::IsNullOrWhiteSpace($expectedPublisher) -or
    $signature.SignerCertificate.Subject -cne $expectedPublisher) {
    throw 'The installer signature or publisher could not be verified.'
}
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\install-sysward.ps1 -ServerUrl https://sysward.com
```

For an appliance, set `-ServerUrl` to its SysWard HTTPS address. Stable installations default to the `latest/download` address. To test a signed prerelease, pass its versioned asset base with `-UpdateUrl`. The original 1.0.7 canary predates the Authenticode installer and signed channel metadata.

The installer runs the service as LocalSystem. The updater checks at startup and every 30 minutes. It verifies the release manifest against the installed RSA public key and checks the package SHA-256 before replacing the service. It restores the previous service if the replacement fails to start or check in. For an existing installation, rerun the installer to replace its updater scripts and switch its update URL. You can also use `scripts\install.ps1` with a ZIP you built locally and omit both update options to install without automatic updates.

To remove the service and update task, verify the same signed installer and run it with `-Uninstall`. The installer retains enrollment settings and logs.

## Publish releases

Run **Build Windows candidate** on `main` with a new version. Save the workflow run ID, the x64 ZIP, and the SHA-256 in its candidate receipt. Use those exact bytes for QA.

Run **Publish Windows release** on `main` with the run ID, approved digest, and `canary`. A separate GitHub reviewer must approve the `windows-release` deployment. The job authenticates to Microsoft Artifact Signing and AWS with OIDC, verifies the timestamped installer signature and expected publisher, signs the channel manifest with KMS, and publishes the approved ZIP and signed installer.

After qualifying the exact ZIP in the Windows release matrix and confirming an unattended canary upgrade and fresh check-in, run **Publish Windows release** with the same run ID and digest and select `stable`. Supply the lab's signed `qa_receipt` and `qa_signature`. Stable publishing verifies that receipt against the checked-in lab public key and verifies the immutable canary ZIP digest before signing a stable manifest.

Configure an Artifact Signing account and public-trust certificate profile before releasing. Set `WINDOWS_AZURE_CLIENT_ID`, `WINDOWS_AZURE_TENANT_ID`, `WINDOWS_AZURE_SUBSCRIPTION_ID`, `WINDOWS_SIGNING_ENDPOINT`, `WINDOWS_SIGNING_ACCOUNT`, `WINDOWS_SIGNING_CERTIFICATE_PROFILE`, and `WINDOWS_INSTALLER_PUBLISHER` in the release environment. The last value is the certificate's exact subject. Bind both cloud roles to the original repository, the `windows-release` environment, and `.github/workflows/windows-release.yml` dispatched on `main`.

Use the deployment workflow for normal KMS signing. For emergency recovery, record the incident and approved ZIP digest, temporarily grant the recovery operator `kms:Sign` on the release key for the approved algorithm, and remove that grant after signing. Retain the KMS policy change and signing events from CloudTrail with the approved release record.

## NuGet inventory

Add a `NuGetArtifacts` list to the installed agent's `agent.json` and restart the service. Give each selection a unique ID and the full local path to a `packages.lock.json`, `project.assets.json`, or runtime `.deps.json` file. To inventory a .NET tool directory, set `Kind` to `tool-path` and point the entry at that directory. Use an empty list to clear the selection. See **Installed packages → NuGet dependencies** on the Windows agent's dashboard.

## License

This repository is source-available. See [LICENSE.md](LICENSE.md) for the commercial-use restriction.

## Add a second signature to Windows updates

The current channel uses the exact line `unenrolled` in `scripts/manifest-key.txt`.
It keeps the existing Authenticode installer and RSA manifest signature.
An enrolled installer adds a trusted ML-DSA-65 key and verifier.
The updater requires both signatures on the same manifest before it downloads the ZIP.
The manifest covers the Windows version, channel and ZIP digest.
The new signature does not replace Authenticode or the lab approval for stable releases.

### Prepare trust

Use an offline Unix computer with Go 1.27 and the reviewed source.
Keep an independent 32-byte random seed in an owner-only file.
Set `SEED_PATH` to that file on the offline machine.
Never send the seed to GitHub.

```sh
cd scripts/manifest
go build -o sign-windows ./sign
./sign-windows -seed "$SEED_PATH" -public
```

Authenticate the public output through an independent channel.
Put only that public line in `scripts/manifest-key.txt` before you build the candidate.
Keep a trusted installer and the current key available for recovery.
The installer includes the verifier and public key in its Authenticode payload.
The offline signer stays outside the installer.

### Sign a candidate

On the offline machine, review the candidate version and approved ZIP digest.
Set `VERSION` and `ZIP_SHA256` to those values.
Run the signer from the preceding step.

```sh
./sign-windows -seed "$SEED_PATH" -version "$VERSION" -sha256 "$ZIP_SHA256" -channel canary
```

Use the Base64 output for `manifest_signature` in **Publish Windows release**.
The workflow tests it against the exact bytes from the RSA signing step.
After lab qualification, sign again with `-channel stable`.
A canary signature cannot authorize the stable channel.

### Enroll or recover a machine

Compare the same active agents before and after every installation or rollback.
Use the signed installer to enroll each machine.
A ZIP update alone leaves the installed verifier unchanged.
An older updater continues to require only RSA until enrollment.
Do not claim fleet coverage from publication alone.

If a signature fails, keep the installed service and review the channel and both signatures.
If the verifier or key is missing, restore it with the trusted enrolled installer.
For a code rollback, publish a higher version with the approved earlier code and both signatures.
Keep the original key active until you coordinate a new signed installation.
This release supports one active ML-DSA-65 key at a time.
