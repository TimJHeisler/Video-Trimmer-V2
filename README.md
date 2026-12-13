# Video Trimmer

Video Trimmer is a Windows desktop app for trimming videos, combining clips, and mixing or replacing audio. It processes files locally with FFmpeg and supports hardware encoding on compatible NVIDIA GPUs.

The app uses .NET 10, MAUI 10.0.20, and XAML. It targets `net10.0-windows10.0.19041.0` and runs unpackaged (`WindowsPackageType=None`).

## Requirements

- Windows 10 version 1809 or newer, or Windows 11.
- .NET 10 SDK, the `maui-windows` workload, and Windows SDK 10.0.19041.0 or newer.

## Build and Run

For a Windows Debug build, run these commands from the folder containing `VideoTrimmerMaui.csproj`.

```powershell
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
dotnet build .\VideoTrimmerMaui.csproj -c Debug -p:BuildMsi=false
```

The build restores the project's NuGet dependencies and produces the app under `bin\Debug`. The environment variable disables background workload update notifications for the current PowerShell session. `maui-windows` is a one-time setup requirement for the selected SDK. On a fresh Windows development setup, install it with `dotnet workload install maui-windows` if the SDK reports that the workload is missing.

In Visual Studio, open `VideoTrimmerMaui.slnx`, select **Debug** and **Windows Machine**, and build or run the project. From PowerShell, use `dotnet build VideoTrimmerMaui.csproj -t:Run -c Debug` or start the built executable.

## Features

- **Trim Video** and **Combine Video** workspaces with light and dark themes.
- Start/end frame previews, debounced integer-second sliders, synchronized HH/MM/SS fields, and video duration.
- Choose **Original** to trim without re-encoding, or export in GoPro 5.3K, 1080p, vertical, square, or 720p format. Choose Fit, Fill, or Stretch and one of three quality levels.
- Choose files with Windows pickers or drag files and folders from Explorer. The app sorts added clips by filename, removes duplicates, and requires a common file extension.
- Playback-order clip list with explicit Move up / Move down and Remove selected actions.
- Compatible clips merge at their source resolution without re-encoding the video. When replacing audio, only the video streams need to match.
- Incompatible clips normalize to the selected resolution, frame rate, and quality. Supports H.264/HEVC, GPU/CPU choices, Auto CPU fallback, bounded parallel jobs, transport-stream cleanup, and silent audio for clips without audio.
- Loop background music at 0–200% volume, mix it with the source audio or replace the soundtrack, and optionally open the merged file when finished.
- Shared output folder (configured in Trim Video), initially `C:\temp`, progress, cancellation, and restart.
- Single-instance startup: launching again activates the existing window. Restart resets the workspace in the same window.
- Per-user WiX 5 MSI packaging and an `update.json` manifest for GitHub Releases. Quiet daily update checks and a manual Check for updates action work only from the MSI-installed copy.
- The window starts centered in the available desktop area, up to 1280 × 840 logical pixels. Previews and the clip list resize with the window. The Dark mode switch remembers your preference.

FFmpeg pipes are drained asynchronously to prevent deadlocks. Closing, restarting, or cancelling stops only processes owned by this app, rather than killing unrelated FFmpeg sessions. Temporary files and incomplete exports are cleaned up; output filenames are collision-resistant.

## FFmpeg

The project includes `ffmpeg.exe` in its root folder. MSBuild copies it beside the application during build and publish.

`ffprobe.exe` is optional. If supplied in the project root, MSBuild copies it beside the application too. The service also checks `C:\Program Files\ffmpeg\bin` and PATH. Without FFprobe, duration/audio detection falls back to FFmpeg and multiple clips are normalized instead of using compatibility-based fast copy.

Before distributing FFmpeg, review the bundled build's license and redistribution requirements.

## Verification

```powershell
dotnet build VideoTrimmerMaui.csproj -c Release
dotnet run --project Tests/VideoProcessor.Tests.csproj -c Release
```

The console regression suite links the processing engine directly, requires FFmpeg and FFprobe, generates its own media, and cleans up temporary assets. See `Tests/README.md` for coverage and hardware limitations.

The regression suite is non-UI. Building or inspecting the MSI does not test application startup or run an installation. GPU-runtime-failure fallback, high-resolution exports, installation, and updates need separate operator testing.

Unhandled Windows UI exceptions are logged to `%LOCALAPPDATA%\VideoTrimmerMaui\errors.log`.

## Publishing Releases

### Settings and Integration

`Wix/PublishSettings.props` is the single release-version and publish-settings source. It defines product identity, repository URL, MSI filename, output directory, WiX version, runtime/self-contained settings, install location, shortcuts, update policy, and signing. Keep `PublishUpgradeCode` unchanged after shipping. Stable versions use `major.minor.patch`, within MSI limits `255.255.65535`; tags must be exactly `v` followed by that version. Do not override the version in CI or edit the app project to release a new version.

The app imports these settings and invokes `Wix/Build-Installer.ps1` after every Release build by default. Nested publish builds use `BuildMsi=false` to prevent recursion. For a compile-only Release build use `-p:BuildMsi=false`. Debug builds never package an MSI. The WiX SDK is pinned to 5.0.2 in the properties file; no global WiX installation is required.

The MSI updater uses the installed HKCU registration, checks at startup at most once daily and through **Check for updates**, and consumes the published `update.json`. Loose development builds never update themselves. Downloads are restricted to MSI assets in the configured GitHub repository/version, with size, SHA-256, MSI UpgradeCode, ProductVersion, and per-user scope verification. Downloads require user approval and can be cancelled. Video processing is disabled while downloading or confirming installation. No update is automatically applied on startup.

The update helper is copied outside the installation directory, waits for this application's process to exit, rechecks size/hash and the configured signing policy, runs MSI with passive progress and no forced reboot, then explicitly reopens the application once. Logs remain under `%LOCALAPPDATA%\VideoTrimmerMaui\Updates\<request>`. Failed installs show a message and attempt to reopen the existing app. The helper never deliberately kills an application process. The MSI itself does not launch the app.

### Local Build

From this source directory, with .NET 10, `maui-windows`, Windows SDK, FFmpeg, and FFprobe available:

```powershell
dotnet build .\VideoTrimmerMaui.csproj -c Release -p:BuildMsi=true
dotnet run --project .\Tests\VideoProcessor.Tests.csproj -c Release
dotnet run --project .\Tests\Updater\Updater.Tests.csproj -c Release
```

The Release hook publishes the self-contained x64 application and builds the WiX 5 MSI. The installer script inspects it read-only and generates `update.json` after signing, including the exact download URL, SHA-256 hash, size, version, and upgrade identity. Outputs default to `artifacts/publish` and `artifacts/msi`; actual paths and filenames come from the props. See `Wix/README.md` for standalone installer build and inspection commands. None of these commands installs the MSI or launches the app.

### Copy to an Existing Checkout

Use a separate, clean existing checkout of the repository configured by `PublishRepositoryUrl`. The source directory and checkout must not contain each other. The script does not clone or change Git configuration. Both fetch and push URLs for `origin` must identify exactly the configured GitHub repository; standard HTTPS, `git@github.com:owner/repo.git`, and `ssh://git@github.com/owner/repo.git` forms are accepted.

Copy and validate only, without staging, committing, pushing, or tagging:

```powershell
.\Publish-ToGitHub.ps1 -RepositoryPath C:\Repos\VideoTrimmer
```

An optional `-Version 1.2.3` changes only the **destination** `VideoTrimmerMaui/Wix/PublishSettings.props`, never the source props or app project. Omit it to use the version already in the props. To authorize interactive commit, branch-push, and release-tag prompts in one run:

```powershell
.\Publish-ToGitHub.ps1 -RepositoryPath C:\Repos\VideoTrimmer -Version 1.2.3 -Commit -Push -TagRelease
```

The script requires a completely clean checkout and empty index before copying. It copies without mirroring or deleting destination files, preserves unrelated repository content, and rejects symlinks/junctions. It excludes `.git`, `.github`, `.vs`, `bin`, `obj`, `artifacts`, test outputs, common secret/credential files, user settings, and signing/private-key files. Source `.github/workflows/release.yml` is copied separately to the **repository root** as `.github/workflows/video-trimmer-release.yml`, not under the app subdirectory. Existing unrelated workflows are not deleted; review any older release workflows yourself to avoid duplicate publication.

Before any commit, the script verifies the Release/MSI build, read-only MSI inspection, and non-UI processing tests. It displays recent commits, status, and diffs, stages only individually copied files while honoring ignore rules, displays the staged diff, and asks explicitly before committing. It asks separately before branch push, tag creation, and tag push. Declining the branch push stops before tagging. Declining tag push leaves the tag local. Git/native failures stop execution. No workload installation or global Git changes are performed by this script.

**Security:** filename exclusions are not a secret scanner. Review all copied files, including untracked files and the full staged diff, before confirming a commit. Use existing Git authentication; never put tokens, certificates, or private keys in the source tree. A copy-only run leaves a dirty checkout intentionally: review/commit manually or restore a clean destination yourself before rerunning. Generated artifacts are never intentionally staged.

### GitHub Release

Pushing a stable version tag authorizes the root workflow to publish. It installs .NET 10, the `maui-windows` workload, and FFmpeg/FFprobe, then reads publish settings with `dotnet msbuild VideoTrimmerMaui/VideoTrimmerMaui.csproj -getProperty:... -p:BuildMsi=false`. It checks that the tag equals the props version and that the running GitHub repository equals the configured URL. It does not substitute the tag into the build version.

After non-UI tests and the Release/MSI build, the workflow inspects the MSI and validates the manifest's version, URL, hash, and size. GitHub CLI uploads the MSI and `update.json` to a **draft** release, verifies both uploaded assets and sizes, then publishes it as the latest stable release. Any upload/verification failure leaves the draft unpublished. Existing releases are not overwritten; inspect/remove an incomplete draft deliberately before retrying. The workflow uses the scoped Actions `github.token` with `contents: write`, not a committed token. No old package feed or delta packages are produced.

### Signing and Installation

Defaults are unsigned for local development. Before trusted distribution, set **both** `PublishSignArtifacts=true` and `PublishRequireSignedUpdates=true`, and set `PublishSignerThumbprint` to the trusted code-signing certificate. The matching certificate/private key must be securely available in the build user's certificate store, and Windows SDK SignTool must be available. The workflow does not provision signing secrets; a clean hosted runner cannot sign from a thumbprint alone. Configure secure certificate provisioning separately before enabling signing. Hash/size verification alone is not publisher authentication, and read-only MSI inspection is not signature trust verification.

Install the downloaded MSI as the intended user without elevation. It installs under `%LOCALAPPDATA%\Programs\<PublishInstallFolderName>` and registers installation state under HKCU. Shortcuts follow the props flags. Close the app before upgrading; MSI upgrades replace older MSI versions with the same upgrade identity and block downgrades. Installation does not automatically launch the application; start it deliberately from its shortcut. Build and inspection commands never run `msiexec` or launch the app.

MSI does **not** transparently migrate ClickOnce or Velopack installations. Uninstall the old distribution separately and review any settings/output-location migration before installing the MSI. Verify startup, manual update checks, signed-update policy, upgrade, and uninstall with the integrated app in a separate test environment before distributing it.
