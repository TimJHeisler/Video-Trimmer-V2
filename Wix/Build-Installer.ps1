[CmdletBinding()]
param(
    [switch] $SkipPublish,
    [string] $Version
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$appProject = Join-Path $projectRoot 'VideoTrimmerMaui.csproj'
$wixProject = Join-Path $PSScriptRoot 'VideoTrimmer.Installer.wixproj'

function Invoke-DotNet([string[]] $Arguments) {
    & dotnet @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE): $($Arguments -join ' ')" }
}

$names = @(
    'PublishProductName', 'PublishVersion', 'PublishUpgradeCode', 'PublishExecutableName',
    'PublishRepositoryUrl', 'PublishTargetFramework', 'PublishRuntimeIdentifier',
    'PublishSelfContained', 'PublishWindowsAppSDKSelfContained', 'PublishOutputRoot',
    'PublishMsiFileName', 'PublishSignArtifacts', 'PublishSignerThumbprint',
    'PublishTimestampUrl', 'PublishReleaseNotes', 'PublishMinSupportedVersion'
)
$evaluation = @('msbuild', $appProject, '-nologo', '-p:Configuration=Release', '-p:BuildMsi=false', "-getProperty:$($names -join ',')")
if ($Version) { $evaluation += "-p:PublishVersion=$Version" }
$raw = & dotnet @evaluation
if ($LASTEXITCODE -ne 0) { throw 'Cannot evaluate app publish settings.' }
$settings = ($raw -join "`n" | ConvertFrom-Json).Properties
foreach ($name in $names | Where-Object { $_ -notin @('PublishSignerThumbprint', 'PublishReleaseNotes', 'PublishMinSupportedVersion', 'PublishTimestampUrl') }) {
    if ([string]::IsNullOrWhiteSpace($settings.$name)) { throw "$name is empty. The app must import Wix\PublishSettings.props." }
}
$Version = $settings.PublishVersion
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'PublishVersion must be a three-part MSI version (major.minor.build).' }
$parts = $Version.Split('.')
if ([long]$parts[0] -gt 255 -or [long]$parts[1] -gt 255 -or [long]$parts[2] -gt 65535) { throw 'MSI version limits are 255.255.65535.' }
if ($settings.PublishRuntimeIdentifier -ne 'win-x64' -or $settings.PublishSelfContained -ne 'true' -or $settings.PublishWindowsAppSDKSelfContained -ne 'true') {
    throw 'The MSI requires win-x64 with both self-contained settings true.'
}
if ([IO.Path]::GetFileName($settings.PublishMsiFileName) -ne $settings.PublishMsiFileName -or $settings.PublishMsiFileName -notlike '*.msi') {
    throw 'PublishMsiFileName must be a filename ending in .msi, not a path.'
}
$outputRoot = $settings.PublishOutputRoot
if (-not [IO.Path]::IsPathRooted($outputRoot)) { $outputRoot = Join-Path $projectRoot $outputRoot }
$outputRoot = [IO.Path]::GetFullPath($outputRoot).TrimEnd('\', '/')
$payload = Join-Path $outputRoot 'publish'
$msiDirectory = Join-Path $outputRoot 'msi'
$msiPath = Join-Path $msiDirectory $settings.PublishMsiFileName

# Refuse symlink/junction traversal before deleting, signing, or creating artifacts.
foreach ($path in @($outputRoot, $payload, $msiDirectory)) {
    $ancestor = $path
    while ($ancestor) {
        if (Test-Path -LiteralPath $ancestor) {
            if ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing reparse point: $ancestor" }
        }
        $ancestor = [IO.Path]::GetDirectoryName($ancestor)
    }
}
$sign = $settings.PublishSignArtifacts -eq 'true'
$signTool = $null
if ($sign) {
    if ([string]::IsNullOrWhiteSpace($settings.PublishSignerThumbprint)) { throw 'PublishSignArtifacts=true requires PublishSignerThumbprint.' }
    $command = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($command) { $signTool = $command.Source }
    if (-not $signTool) {
        $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
        $candidates = @(Get-ChildItem -Path (Join-Path $sdkBin '*\x64\signtool.exe') -File -ErrorAction SilentlyContinue | Sort-Object FullName -Descending)
        if ($candidates.Count) { $signTool = $candidates[0].FullName }
    }
    if (-not $signTool) { throw 'Signing requested but signtool.exe was not found on PATH or in the Windows SDK.' }
}

if (-not $SkipPublish) {
    if (Test-Path -LiteralPath $payload) {
        $item = Get-Item -LiteralPath $payload -Force
        if (-not $item.PSIsContainer -or $item.Name -ne 'publish' -or $item.Parent.FullName.TrimEnd('\') -ne $outputRoot) { throw "Unsafe payload cleanup path: $payload" }
        $links = @(Get-ChildItem -LiteralPath $payload -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })
        if ($links.Count) { throw 'Refusing to remove a payload containing reparse points.' }
        Remove-Item -LiteralPath $payload -Recurse -Force
    }
    Invoke-DotNet -Arguments @('publish', $appProject, '-c', 'Release', '-f', $settings.PublishTargetFramework,
        '-r', $settings.PublishRuntimeIdentifier, '--self-contained', 'true',
        '-p:WindowsAppSDKSelfContained=true', '-p:BuildMsi=false', "-p:PublishVersion=$Version", '-o', $payload)
}
if (-not (Test-Path -LiteralPath (Join-Path $payload $settings.PublishExecutableName) -PathType Leaf)) { throw "App executable missing from $payload" }
$links = @(Get-ChildItem -LiteralPath $payload -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })
if ($links.Count) { throw 'Payload must not contain reparse points.' }

function Sign-Artifact([string] $Path) {
    $arguments = @('sign', '/sha1', ($settings.PublishSignerThumbprint -replace '\s', ''), '/fd', 'SHA256')
    if ($settings.PublishTimestampUrl) { $arguments += @('/tr', $settings.PublishTimestampUrl, '/td', 'SHA256') }
    & $signTool @arguments $Path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Signing failed: $Path" }
}
if ($sign) {
    foreach ($file in Get-ChildItem -LiteralPath $payload -Recurse -File | Where-Object { $_.Extension -in @('.exe', '.dll') }) {
        Sign-Artifact $file.FullName
    }
}

Invoke-DotNet -Arguments @('build', $wixProject, '-c', 'Release', '-p:BuildMsi=false', "-p:PublishVersion=$Version", "-p:PublishDirectory=$payload", "-p:PublishOutputRoot=$outputRoot/")
if (-not (Test-Path -LiteralPath $msiPath -PathType Leaf)) { throw "Expected MSI not produced: $msiPath" }
if ($sign) { Sign-Artifact $msiPath }
& (Join-Path $PSScriptRoot 'Inspect-Msi.ps1') -MsiPath $msiPath -Version $Version

$releaseNotes = $settings.PublishReleaseNotes
if ([string]::IsNullOrWhiteSpace($releaseNotes)) { $releaseNotes = "$($settings.PublishProductName) $Version release." }
$minimum = $settings.PublishMinSupportedVersion
if ([string]::IsNullOrWhiteSpace($minimum)) { $minimum = '0.0.0' }
$manifest = [ordered]@{
    version = $Version
    msiUrl = "$($settings.PublishRepositoryUrl.TrimEnd('/'))/releases/download/v$Version/$($settings.PublishMsiFileName)"
    sha256 = (Get-FileHash -LiteralPath $msiPath -Algorithm SHA256).Hash.ToLowerInvariant()
    size = (Get-Item -LiteralPath $msiPath).Length
    upgradeCode = ([guid]$settings.PublishUpgradeCode).ToString('D').ToUpperInvariant()
    releaseNotes = $releaseNotes
    minSupportedVersion = $minimum
}
$manifestPath = Join-Path $msiDirectory 'update.json'
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
Write-Host "MSI: $msiPath"
Write-Host "Update manifest: $manifestPath"
