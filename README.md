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

Set `SYSWARD_API_KEY` in the current session using your organization's SysWard enrollment key. Run the installer from an elevated PowerShell session.

```powershell
.\scripts\install.ps1 -PackagePath .\sysward-win-x64.zip -ServerUrl https://sysward.com
```

The installer runs the service as LocalSystem. To enable automatic agent updates, supply the HTTPS release channel with `-UpdateUrl` and its trusted RSA public key with `-SigningKeyPath`. The updater verifies the signed manifest and package hash before replacing the service. It restores the previous service if the replacement fails to start or check in.

To remove the service and update task, run `.\scripts\install.ps1 -Uninstall`. The installer retains enrollment settings and logs.

## NuGet inventory

Add a `NuGetArtifacts` list to the installed agent's `agent.json` and restart the service. Give each selection a unique ID and the full local path to a `packages.lock.json`, `project.assets.json`, or runtime `.deps.json` file. To inventory a .NET tool directory, set `Kind` to `tool-path` and point the entry at that directory. Use an empty list to clear the selection. See **Installed packages → NuGet dependencies** on the Windows agent's dashboard.

## License

This repository is source-available. See [LICENSE.md](LICENSE.md) for the commercial-use restriction.
