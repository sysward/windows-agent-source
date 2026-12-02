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

Download and extract `sysward-windows-installer.zip` from the [Windows agent releases](https://github.com/sysward/windows-agent-source/releases). Open an elevated Windows PowerShell session in the extracted directory. Set `SYSWARD_API_KEY` in that session using your organization's SysWard enrollment key.

```powershell
$package = Get-ChildItem .\sysward-*-win-x64.zip
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 `
  -PackagePath $package.FullName -ServerUrl https://sysward.com `
  -UpdateUrl https://github.com/sysward/windows-agent-source/releases/latest/download `
  -SigningKeyPath .\release-public-key.xml
```

For an appliance, set `-ServerUrl` to its SysWard HTTPS address. To test a prerelease, use its versioned asset base, such as `https://github.com/sysward/windows-agent-source/releases/download/v1.0.7-canary`. Use the `latest/download` address for stable installations.

The installer runs the service as LocalSystem. The updater checks at startup and every 30 minutes. It verifies the release manifest against the installed RSA public key and checks the package SHA-256 before replacing the service. It restores the previous service if the replacement fails to start or check in. For an existing installation, rerun the installer to replace its updater scripts and switch its update URL. You can also use `scripts\install.ps1` with a ZIP you built locally and omit both update options to install without automatic updates.

To remove the service and update task, run `.\install.ps1 -Uninstall`. The installer retains enrollment settings and logs.

## Publish releases

Run **Build Windows candidate** on `main` with a new version. Save the workflow run ID, the x64 ZIP, and the SHA-256 in its candidate receipt. Use those exact bytes for QA.

Run **Publish Windows release** on `main` with the run ID, approved digest, and `canary`. The GitHub `windows-release` environment authorizes the job to use the short-lived AWS signing role. The job verifies the candidate digest, signs its manifest with KMS, and publishes the versioned ZIP, metadata, and installer bundle as a prerelease.

After qualifying the exact ZIP in the Windows release matrix and confirming an unattended canary upgrade and fresh check-in, run **Publish Windows release** with the same run ID and digest and select `stable`. The workflow checks the published canary ZIP digest before promoting the build.

## NuGet inventory

Add a `NuGetArtifacts` list to the installed agent's `agent.json` and restart the service. Give each selection a unique ID and the full local path to a `packages.lock.json`, `project.assets.json`, or runtime `.deps.json` file. To inventory a .NET tool directory, set `Kind` to `tool-path` and point the entry at that directory. Use an empty list to clear the selection. See **Installed packages → NuGet dependencies** on the Windows agent's dashboard.

## License

This repository is source-available. See [LICENSE.md](LICENSE.md) for the commercial-use restriction.
