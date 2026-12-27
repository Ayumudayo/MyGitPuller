[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [ValidateRange(1, 128)]
    [int]$Jobs = 6
)
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $project 'artifacts\release'
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
Push-Location -LiteralPath $project
try {
    foreach ($package in @('mygitpuller-cli', 'mygitpuller-gui')) {
        & cargo build --release --locked -p $package -j $Jobs
        if ($LASTEXITCODE) { throw "Cargo build failed for $package ($LASTEXITCODE)" }
    }
    $metadata = (& cargo metadata --locked --format-version 1 --no-deps) | ConvertFrom-Json
    if ($LASTEXITCODE) { throw 'Cargo metadata failed' }
    $null = [IO.Directory]::CreateDirectory($destination)
    foreach ($name in @('GitPuller.exe', 'MyGitPuller.exe')) {
        Copy-Item -LiteralPath (Join-Path $metadata.target_directory "release\$name") -Destination (Join-Path $destination $name) -Force
    }
    Copy-Item -LiteralPath (Join-Path $project 'pull.bat') -Destination (Join-Path $destination 'pull.bat') -Force
    Get-ChildItem -LiteralPath $destination -File | Select-Object Name, Length
} finally {
    Pop-Location
}
