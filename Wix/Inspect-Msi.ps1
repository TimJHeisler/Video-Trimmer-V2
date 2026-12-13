[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $MsiPath,
    [string] $Version
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$arguments = @('msbuild', (Join-Path $PSScriptRoot 'VideoTrimmer.Installer.wixproj'), '-nologo', '-p:BuildMsi=false',
    '-getProperty:PublishProductName,PublishVersion,PublishUpgradeCode,PublishExecutableName,PublishRegistryKey,PublishInstallFolderName')
if ($Version) { $arguments += "-p:PublishVersion=$Version" }
$raw = & dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw 'Cannot evaluate installer settings.' }
$settings = ($raw -join "`n" | ConvertFrom-Json).Properties
$MsiPath = (Resolve-Path -LiteralPath $MsiPath).Path
$installer = $null
$database = $null

function Read-MsiRows([string] $Sql, [int] $Columns) {
    $view = $database.OpenView($Sql)
    try {
        [void]$view.Execute()
        while ($null -ne ($record = $view.Fetch())) {
            try {
                $values = @()
                for ($i = 1; $i -le $Columns; $i++) { $values += $record.StringData($i) }
                ,$values
            }
            finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) }
        }
    }
    finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    }
}

try {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    # msiOpenDatabaseModeReadOnly = 0. Never open an install session.
    $database = $installer.OpenDatabase($MsiPath, 0)
    $properties = @{}
    foreach ($row in (Read-MsiRows 'SELECT `Property`, `Value` FROM `Property`' 2)) { $properties[$row[0]] = $row[1] }
    foreach ($pair in @(
        @('ProductName', $settings.PublishProductName),
        @('ProductVersion', $settings.PublishVersion)
    )) {
        if ($properties[$pair[0]] -ne $pair[1]) { throw "$($pair[0]): expected '$($pair[1])', got '$($properties[$pair[0]])'." }
    }
    if ([guid]$properties['UpgradeCode'] -ne [guid]$settings.PublishUpgradeCode) { throw 'UpgradeCode mismatch.' }
    if ($properties.ContainsKey('ALLUSERS') -and $properties['ALLUSERS'] -ne '') { throw 'MSI must be strictly per-user; ALLUSERS must be absent/empty.' }
    $sequence = @{}
    foreach ($row in (Read-MsiRows 'SELECT `Action`, `Sequence` FROM `InstallExecuteSequence`' 2)) { $sequence[$row[0]] = [int]$row[1] }
    if ($sequence['RemoveExistingProducts'] -le $sequence['InstallInitialize'] -or $sequence['RemoveExistingProducts'] -ge $sequence['InstallFinalize']) {
        throw 'Major upgrade removal must participate in the MSI rollback transaction.'
    }
    $files = @(Read-MsiRows 'SELECT `FileName` FROM `File`' 1 | ForEach-Object { ($_[0] -split '\|')[-1] })
    foreach ($required in @($settings.PublishExecutableName, 'Apply-Update.ps1', 'ffmpeg.exe', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll', 'Microsoft.UI.Xaml.dll')) {
        if ($files -notcontains $required) { throw "MSI File table is missing $required (payload must be fully self-contained)." }
    }
    if (-not ($files | Where-Object { $_ -like 'Microsoft.WindowsAppRuntime*' })) { throw 'MSI File table contains no Windows App SDK runtime files.' }
    $registry = @(Read-MsiRows 'SELECT `Root`, `Key`, `Name`, `Value` FROM `Registry`' 4)
    foreach ($entry in @(@('InstallLocation', '[INSTALLFOLDER]'), @('Version', '[ProductVersion]'))) {
        if (-not ($registry | Where-Object { $_[0] -eq '1' -and $_[1] -eq $settings.PublishRegistryKey -and $_[2] -eq $entry[0] -and $_[3] -eq $entry[1] })) {
            throw "Missing HKCU install registration: $($entry[0])."
        }
    }
    $directories = @{}
    foreach ($row in (Read-MsiRows 'SELECT `Directory`, `Directory_Parent`, `DefaultDir` FROM `Directory`' 3)) { $directories[$row[0]] = @($row[1], ($row[2] -split '\|')[-1]) }
    if ($directories['INSTALLFOLDER'][0] -ne 'UserProgramsFolder' -or $directories['INSTALLFOLDER'][1] -ne $settings.PublishInstallFolderName -or
        $directories['UserProgramsFolder'][0] -ne 'LocalAppDataFolder' -or $directories['UserProgramsFolder'][1] -ne 'Programs') { throw 'Unexpected install directory hierarchy.' }
    $media = @(Read-MsiRows 'SELECT `Cabinet` FROM `Media`' 1)
    if (-not $media.Count -or ($media | Where-Object { $_[0] -notlike '#*' })) { throw 'All payload cabinets must be embedded.' }
    $summary = $database.SummaryInformation(0)
    try {
        if ($summary.Property(7) -notlike 'x64;*') { throw 'MSI summary does not declare x64.' }
    }
    finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary) }
    Write-Host "Verified read-only MSI: $MsiPath"
    Write-Host "Product: $($properties['ProductName']) $($properties['ProductVersion']); per-user x64; $($files.Count) files; embedded cabinet; HKCU registration."
}
finally {
    if ($null -ne $database) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database) }
    if ($null -ne $installer) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer) }
}
