# MSI Releases

All editable release settings live in `PublishSettings.props`. Keep
`PublishUpgradeCode` unchanged after shipping. The app imports that file; the
installer imports it before explicitly importing the WiX SDK selected by
`PublishWixVersion` (currently 5.0.2). There is no app project reference.

Prerequisites: Windows, PowerShell 5.1+, the app's .NET SDK/MAUI workloads, NuGet
access for WiX restore, and Windows SDK SignTool when signing is enabled.

## Build

From the repository root:

```powershell
dotnet build .\VideoTrimmerMaui.csproj -c Release
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Wix\Build-Installer.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Wix\Build-Installer.ps1 -Version 1.2.3
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Wix\Build-Installer.ps1 -SkipPublish -Version 1.2.3
```

The parent Release hook calls this script. Every app MSBuild evaluation and
publish passes `BuildMsi=false` to prevent recursion. `-Version` maps to
`PublishVersion`; versions must have three numeric parts within MSI limits
255.255.65535. Settings are read from the **evaluated app project** using
`dotnet msbuild -getProperty`, not by parsing XML.

Fresh builds remove only the dedicated `publish` child of `PublishOutputRoot`
(default `artifacts/publish`) before publishing Release/win-x64 with .NET and
Windows App SDK self-contained. Reparse points are rejected. The entire publish
tree is included recursively with WiX 5 `Files`, including ffmpeg, native
dependencies, runtime files, resources, and nested folders. No Velopack artifacts
from an earlier payload survive cleanup. `-SkipPublish` does not delete or
republish anything: the caller is responsible for supplying a fresh complete
payload built with the requested version and settings.

Outputs by default:

- `artifacts/msi/<PublishMsiFileName>` (currently `VideoTrimmer-<version>-x64.msi`).
- `artifacts/msi/update.json`, generated after signing and MSI inspection.

The manifest contains `version`, `msiUrl`, `sha256`, `size`, `upgradeCode`,
`releaseNotes`, and `minSupportedVersion`. Its URL is exactly
`<PublishRepositoryUrl>/releases/download/v<VERSION>/<PublishMsiFileName>`.
Optional properties `PublishReleaseNotes` and `PublishMinSupportedVersion` can
be edited in the shared props. No build step uploads or publishes a release remotely.

## Signing

Set `PublishSignArtifacts=true` and `PublishSignerThumbprint` in the shared
settings, with the matching code-signing certificate/private key available in
the current user's certificate store. SignTool is discovered on PATH or in the
Windows 10 SDK x64 tools. All payload `.exe`/`.dll` files are signed before
packaging, and the MSI is signed before hashing. SHA-256 is used with the
configured RFC 3161 `PublishTimestampUrl` when provided. Missing thumbprints,
tools, certificates, or signing failures stop the build. No certificate secrets
are stored in these scripts. Unsigned local builds work with the default flag.

## Inspect

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Wix\Inspect-Msi.ps1 -MsiPath .\artifacts\msi\VideoTrimmer-1.2.3-x64.msi -Version 1.2.3
```

Inspection uses WindowsInstaller COM `OpenDatabase(..., 0)` in READONLY mode;
it never installs the MSI or opens an install session. It checks product name,
version, stable UpgradeCode, per-user scope, x64 summary, LocalAppData directory
hierarchy, embedded cabinets, HKCU registration, and actual File table entries
for the application, ffmpeg, .NET runtime, and Windows App SDK. This is a static
database check, not a runtime smoke test or signature trust verification.

## Installation

Install as the intended user, without elevation. The destination is
`%LOCALAPPDATA%\Programs\<PublishInstallFolderName>`. MSI owns HKCU
`<PublishRegistryKey>\InstallLocation` and `Version`; these are installed state,
not merely evidence that a payload was published. Start menu and desktop
shortcuts follow their respective flags in the shared props. Major upgrades
replace older versions and block downgrades; increment the three-part version
for each release. Old-product removal is scheduled inside the rollback transaction.
Registry state is removed on uninstall. Keep the install-folder name and executable
name stable after shipping so automatic updates can relaunch the same path.

Example quiet installation for an operator to run separately:

```powershell
msiexec.exe /i ".\artifacts\msi\VideoTrimmer-1.2.3-x64.msi" /qn /norestart /L*v "$env:TEMP\VideoTrimmer-install.log"
```

Close the app before upgrading. No custom action kills it or launches it;
Restart Manager automatic shutdown/restart is disabled. Windows Installer can
report files in use or require a reboot. These build/inspection scripts never
run msiexec, launch the app, or modify an installed product.

For installer-only validation against an existing payload (does not build app):

```powershell
dotnet build .\Wix\VideoTrimmer.Installer.wixproj -c Release -p:BuildMsi=false -p:PublishVersion=1.2.3 -p:PublishDirectory=C:\Applications\VideoTrimmerMaui\artifacts\publish
```

WiX ICE38/ICE64/ICE91 are suppressed for recursively generated file-keyed
components in the per-user tree. Explicit installation/shortcut state uses HKCU
registry key paths. ICE03 is also suppressed because self-contained runtime
resource DLLs contain neutral/pseudo locale metadata or long language lists
that fail MSI's legacy language-column rules. Other MSI validation remains
enabled; the inspection script independently verifies key MSI tables.
