[CmdletBinding()]
param([Parameter(Mandatory)][string]$RequestPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$folder = Split-Path -Parent $RequestPath
$log = Join-Path $folder 'update.log'
$request = $null
$lock = $null
$originalExited = $false
try {
    $request = Get-Content -Raw -LiteralPath $RequestPath | ConvertFrom-Json
    $process = Get-Process -Id $request.processId -ErrorAction SilentlyContinue
    if ($process -and $process.StartTime.ToUniversalTime().ToString('O') -eq $request.processStarted) {
        if (-not $process.WaitForExit(120000)) { throw 'Video Trimmer did not exit. The update was not installed.' }
    }
    $originalExited = $true

    # Deny writes/deletion while verifying and installing the downloaded file.
    $lock = [IO.File]::Open($request.msiPath, 'Open', 'Read', 'Read')
    if ($lock.Length -ne $request.size) { throw 'The installer size changed after downloading.' }
    $hashAlgorithm = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($hashAlgorithm.ComputeHash($lock)).Replace('-', '') }
    finally { $hashAlgorithm.Dispose() }
    if ($hash -ine $request.sha256) { throw 'The installer checksum changed after downloading.' }
    if ($request.requireSignature) {
        $signature = Get-AuthenticodeSignature -LiteralPath $request.msiPath
        if ($signature.Status -ne 'Valid' -or -not $signature.SignerCertificate -or
            $signature.SignerCertificate.Thumbprint -ine ($request.signerThumbprint -replace '\s', '')) {
            throw 'The MSI is not signed by the configured trusted publisher.'
        }
    }

    $arguments = '/i "{0}" /passive /norestart MSIINSTALLPERUSER=1 /L*v "{1}"' -f $request.msiPath, (Join-Path $folder 'msi.log')
    $installer = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $arguments -PassThru -Wait
    if ($installer.ExitCode -notin @(0, 3010)) { throw "MSI upgrade failed with exit code $($installer.ExitCode). See msi.log in $folder" }
    $lock.Dispose()
    $lock = $null
    Remove-Item -LiteralPath $request.msiPath -Force
    Remove-Item -LiteralPath $RequestPath -Force
    # Exactly one explicit relaunch; the MSI never starts the application.
    if (Test-Path -LiteralPath $request.executable) { Start-Process -FilePath $request.executable }
}
catch {
    $_ | Out-String | Add-Content -LiteralPath $log
    $shell = New-Object -ComObject WScript.Shell
    $null = $shell.Popup("The update could not be installed. Windows Installer will attempt rollback if installation began.`n`n$($_.Exception.Message)`n`nDetails: $log", 0, 'Video Trimmer Update', 16)
    if ($originalExited -and $request -and (Test-Path -LiteralPath $request.executable)) { Start-Process -FilePath $request.executable }
    exit 1
}
finally {
    if ($lock) { $lock.Dispose() }
}
