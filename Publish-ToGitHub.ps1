[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Container })]
    [string]$RepositoryPath,
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')]
    [string]$Version,
    [switch]$Commit,
    [switch]$Push,
    [switch]$TagRelease
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$source = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\', '/')
$repository = (Resolve-Path -LiteralPath $RepositoryPath).Path.TrimEnd('\', '/')
$destination = Join-Path $repository 'VideoTrimmerMaui'
$workflowRelative = '.github/workflows/video-trimmer-release.yml'

function Confirm-Step([string]$Message) {
    return (Read-Host "$Message [y/N]") -match '^(y|yes)$'
}

function Invoke-Git([string[]]$Arguments) {
    $output = & git -C $repository @Arguments
    if ($LASTEXITCODE -ne 0) { throw "git failed ($LASTEXITCODE): $($Arguments -join ' ')" }
    return $output
}

function Assert-NoReparsePoint([string]$Path) {
    $ancestor = [IO.Path]::GetFullPath($Path)
    while ($ancestor) {
        if ((Test-Path -LiteralPath $ancestor) -and
            ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing symlink/junction traversal: $ancestor"
        }
        $ancestor = [IO.Path]::GetDirectoryName($ancestor)
    }
}

function Get-PublishSettings([string]$App) {
    $raw = & dotnet msbuild $App -nologo -p:Configuration=Release -p:BuildMsi=false '-getProperty:PublishVersion,PublishRepositoryUrl,PublishBuildMsi,PublishOutputRoot,PublishMsiFileName'
    if ($LASTEXITCODE -ne 0) { throw 'Cannot evaluate app publish settings.' }
    $settings = ($raw -join "`n" | ConvertFrom-Json).Properties
    foreach ($name in @('PublishVersion', 'PublishRepositoryUrl', 'PublishBuildMsi', 'PublishOutputRoot', 'PublishMsiFileName')) {
        if ([string]::IsNullOrWhiteSpace($settings.$name)) { throw "Missing $name. The app must import Wix/PublishSettings.props." }
    }
    if ($settings.PublishBuildMsi -ine 'true') { throw 'The Release MSI hook must be enabled in the shared publish settings.' }
    return $settings
}

if ($Push -and -not $Commit) { throw '-Push requires -Commit.' }
if ($TagRelease -and (-not $Commit -or -not $Push)) { throw '-TagRelease requires both -Commit and -Push.' }
foreach ($tool in @('git', 'dotnet')) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool is required." }
}
Assert-NoReparsePoint $source
Assert-NoReparsePoint $repository
if ($source -ieq $repository -or $source.StartsWith("$repository\", [StringComparison]::OrdinalIgnoreCase) -or
    $repository.StartsWith("$source\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Use a separate, existing checkout outside the source tree; source and repository must not contain each other.'
}
$top = Invoke-Git -Arguments @('rev-parse', '--show-toplevel')
if ([IO.Path]::GetFullPath($top).TrimEnd('\', '/') -ine $repository) { throw 'RepositoryPath must be the checkout root.' }
if (@(Invoke-Git -Arguments @('status', '--porcelain=v1', '--untracked-files=all')).Count) {
    throw 'Checkout must be completely clean, including the index and untracked files, before copying. Commit or move your work first.'
}
$branch = Invoke-Git -Arguments @('symbolic-ref', '--quiet', '--short', 'HEAD')
$sourceSettings = Get-PublishSettings (Join-Path $source 'VideoTrimmerMaui.csproj')
if ($sourceSettings.PublishRepositoryUrl -notmatch '^https://github\.com/([^/]+/[^/]+?)/?$') { throw 'PublishRepositoryUrl must be a GitHub HTTPS repository URL.' }
$expectedRepository = $Matches[1]
$origin = Invoke-Git -Arguments @('remote', 'get-url', 'origin')
if ($origin -notmatch '^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([^/]+/[^/]+?)(?:\.git)?/?$' -or
    $Matches[1] -ine $expectedRepository) { throw "origin must be exactly $expectedRepository on github.com (HTTPS or SSH)." }
# Git can use a separate push URL. Validate it as strictly as the fetch URL.
$pushUrls = @(Invoke-Git -Arguments @('remote', 'get-url', '--push', '--all', 'origin'))
if ($pushUrls.Count -ne 1 -or $pushUrls[0] -notmatch '^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([^/]+/[^/]+?)(?:\.git)?/?$' -or
    $Matches[1] -ine $expectedRepository) { throw 'origin must have exactly one push URL matching PublishRepositoryUrl.' }

[xml]$sourceProps = Get-Content -Raw -LiteralPath (Join-Path $source 'Wix/PublishSettings.props')
if ($sourceSettings.PublishVersion -cne [string]$sourceProps.Project.PropertyGroup.PublishVersion) { throw 'Evaluated version differs from the shared props version.' }
if (-not $Version) { $Version = $sourceSettings.PublishVersion }
if ($Version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') { throw 'Version must be stable major.minor.patch.' }
$parts = $Version.Split('.')
if ([long]$parts[0] -gt 255 -or [long]$parts[1] -gt 255 -or [long]$parts[2] -gt 65535) { throw 'MSI version limits are 255.255.65535.' }

# Enumerate explicitly: no mirror/delete operation, no nested workflows, no generated or secret files.
$excludedDirectories = @('.git', '.github', '.vs', 'bin', 'obj', 'artifacts', 'TestResults', '.idea', '.vscode', 'node_modules', 'secrets', '.secrets', '.ssh', '.aws', '.azure', '.gnupg')
$excludedFiles = @('*.user', '*.suo', '*.pfx', '*.p12', '*.p8', '*.key', '*.pem', '*.snk', '*.pvk', '*.cer', '*.crt', '*.ppk', '*.jks', '*.keystore', '*.publishsettings', '*.pubxml', '*.pubxml.*', '.env', '.env.*', '*secret*', '*credential*', 'id_rsa*', 'id_ed25519*', 'id_ecdsa*', 'id_dsa*', 'NuGet.Config')
$files = [Collections.Generic.List[IO.FileInfo]]::new()
function Find-CopyFiles([string]$Directory) {
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
        if ($item.PSIsContainer -and $item.Name -in $excludedDirectories) { continue }
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Source contains a reparse point: $($item.FullName)" }
        if ($item.PSIsContainer) { Find-CopyFiles $item.FullName; continue }
        $excluded = $false
        foreach ($pattern in $excludedFiles) { if ($item.Name -like $pattern) { $excluded = $true; break } }
        if (-not $excluded) { $files.Add($item) }
    }
}
Find-CopyFiles $source
$workflowSource = Join-Path $source '.github/workflows/release.yml'
Assert-NoReparsePoint $workflowSource
if (-not (Test-Path -LiteralPath $workflowSource -PathType Leaf)) { throw 'Source release workflow is missing.' }
$intended = [Collections.Generic.List[string]]::new()
# Preflight every target before overwriting any file.
foreach ($file in $files) {
    $relative = $file.FullName.Substring($source.Length + 1)
    Assert-NoReparsePoint (Join-Path $destination $relative)
    $intended.Add(('VideoTrimmerMaui/' + $relative.Replace('\', '/')))
}
$workflowTarget = Join-Path $repository $workflowRelative
Assert-NoReparsePoint $workflowTarget
$intended.Add($workflowRelative)
Write-Host "Copying $($files.Count) files to $destination (no deletions). Review the resulting diff for secrets before committing."
foreach ($file in $files) {
    $target = Join-Path $destination $file.FullName.Substring($source.Length + 1)
    New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($target)) | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $target -Force
}
New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($workflowTarget)) | Out-Null
Copy-Item -LiteralPath $workflowSource -Destination $workflowTarget -Force
if ($Version -cne $sourceSettings.PublishVersion) {
    $propsPath = Join-Path $destination 'Wix/PublishSettings.props'
    [xml]$props = Get-Content -Raw -LiteralPath $propsPath
    $props.Project.PropertyGroup.SelectSingleNode('PublishVersion').InnerText = $Version
    $props.Save($propsPath)
}
$app = Join-Path $destination 'VideoTrimmerMaui.csproj'
$settings = Get-PublishSettings $app
if ($settings.PublishVersion -cne $Version -or $settings.PublishRepositoryUrl -cne $sourceSettings.PublishRepositoryUrl) { throw 'Copied publish settings do not match the requested release.' }

Write-Host 'Validating Release/MSI build and non-UI tests; no installation or app launch.'
& dotnet build $app -c Release -p:BuildMsi=true
if ($LASTEXITCODE -ne 0) { throw 'Release/MSI build failed. No commit was made.' }
$outputRoot = $settings.PublishOutputRoot
if (-not [IO.Path]::IsPathRooted($outputRoot)) { $outputRoot = Join-Path $destination $outputRoot }
& (Join-Path $destination 'Wix/Inspect-Msi.ps1') -MsiPath (Join-Path $outputRoot "msi/$($settings.PublishMsiFileName)") -Version $Version
foreach ($tool in @('ffmpeg', 'ffprobe')) {
    & $tool -version | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$tool is required on PATH for tests." }
}
& dotnet run --project (Join-Path $destination 'Tests/VideoProcessor.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Processing regression tests failed. No commit was made.' }
& dotnet run --project (Join-Path $destination 'Tests/Updater/Updater.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Offline updater validation failed. No commit was made.' }

Invoke-Git -Arguments @('log', '--oneline', '-10') | Out-Host
Invoke-Git -Arguments @('status', '--short') | Out-Host
Invoke-Git -Arguments @('diff', '--') | Out-Host
Invoke-Git -Arguments @('diff', '--check') | Out-Host
if (-not $Commit) {
    Write-Host 'Copy and validation complete. Nothing staged, committed, pushed, or tagged. Review untracked files too; commit manually or restore a clean checkout before rerunning.'
    return
}
if (-not (Confirm-Step 'Stage only copied app files and the root workflow for review?')) { return }
if (@(Invoke-Git -Arguments @('diff', '--cached', '--name-only')).Count) { throw "Index changed during validation; refusing to stage over someone else's work." }
foreach ($path in $intended) {
    # Honor destination ignore rules; never force-add ignored files.
    & git -C $repository check-ignore --quiet -- $path
    $ignoreExit = $LASTEXITCODE
    if ($ignoreExit -eq 0) { continue }
    if ($ignoreExit -ne 1) { throw "git check-ignore failed: $path" }
    Invoke-Git -Arguments @('--literal-pathspecs', 'add', '--', $path) | Out-Host
}
$staged = @(Invoke-Git -Arguments @('diff', '--cached', '--name-only'))
foreach ($path in $staged) { if ($path -notin $intended) { throw "Unexpected staged file: $path" } }
Invoke-Git -Arguments @('status', '--short') | Out-Host
Invoke-Git -Arguments @('diff', '--cached', '--') | Out-Host
Invoke-Git -Arguments @('diff', '--cached', '--check') | Out-Host
if (-not $staged.Count) { Write-Host 'No copied changes to commit. No push or tag performed.'; return }
if (-not (Confirm-Step 'Commit exactly the staged diff shown above (check for secrets)?')) { return }
Invoke-Git -Arguments @('commit', '-m', "Release MSI automation for $Version") | Out-Host
if (-not $Push) { return }
if (-not (Confirm-Step "Push branch $branch to origin/$branch?")) {
    Write-Host 'Push declined. No tag will be created or pushed.'
    return
}
Invoke-Git -Arguments @('push', 'origin', "HEAD:refs/heads/$branch") | Out-Host
if (-not $TagRelease) { return }
if (@(Invoke-Git -Arguments @('status', '--porcelain=v1', '--untracked-files=no')).Count) { throw 'Tracked files changed during validation; refusing to tag.' }
$tag = "v$Version"
if (-not (Confirm-Step "Create annotated tag $tag?")) { return }
Invoke-Git -Arguments @('tag', '-a', $tag, '-m', "$Version MSI release") | Out-Host
if (-not (Confirm-Step "Push $tag to origin? This authorizes GitHub Actions to publish a public release.")) {
    Write-Host "Tag $tag remains local only."
    return
}
Invoke-Git -Arguments @('push', 'origin', "refs/tags/$tag") | Out-Host
