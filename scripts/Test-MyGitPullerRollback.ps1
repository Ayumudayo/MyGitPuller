param(
    [Parameter(Mandatory = $true)]
    [string]$Root
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Test-PathExistsFailClosed {
    param(
        [Parameter(Mandatory = $true)]
        [string]$LiteralPath,

        [Parameter(Mandatory = $true)]
        [string]$Description
    )

    try {
        $null = Get-Item -LiteralPath $LiteralPath -Force -ErrorAction Stop
        return $true
    }
    catch [System.Management.Automation.ItemNotFoundException] {
        return $false
    }
    catch {
        throw "Rollback blocked: unable to verify whether $Description exists: $LiteralPath"
    }
}

function Get-RequiredJsonProperty {
    param(
        [Parameter(Mandatory = $true)]
        [pscustomobject]$InputObject,

        [Parameter(Mandatory = $true)]
        [string]$Name,

        [Parameter(Mandatory = $true)]
        [string]$SourcePath
    )

    $properties = @(
        $InputObject.PSObject.Properties |
            Where-Object { $_.Name -ieq $Name }
    )
    if ($properties.Count -ne 1) {
        throw "Rollback blocked: required property '$Name' is missing or duplicated: $SourcePath"
    }

    return $properties[0]
}

function Test-IsJsonInteger {
    param([object]$Value)

    if ($null -eq $Value) {
        return $false
    }

    return $Value.GetType().FullName -in @(
        'System.Byte',
        'System.SByte',
        'System.Int16',
        'System.UInt16',
        'System.Int32',
        'System.UInt32',
        'System.Int64',
        'System.UInt64'
    )
}

function Test-IsWindowsReservedName {
    param([string]$Segment)

    $baseName = $Segment.Split('.')[0].ToUpperInvariant()
    if ($baseName -in @('CON', 'PRN', 'AUX', 'NUL', 'CONIN$', 'CONOUT$', 'CLOCK$')) {
        return $true
    }

    return $baseName -match '^(COM|LPT)([1-9]|[¹²³])$'
}

function Resolve-RecordedExcludedPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RelativePath,

        [Parameter(Mandatory = $true)]
        [string]$LibraryRoot,

        [Parameter(Mandatory = $true)]
        [string]$LibraryRootPrefix,

        [Parameter(Mandatory = $true)]
        [string]$ManifestPath
    )

    if ([string]::IsNullOrWhiteSpace($RelativePath) `
        -or [System.IO.Path]::IsPathRooted($RelativePath) `
        -or $RelativePath -match '^[A-Za-z]:' `
        -or $RelativePath.StartsWith('//', [System.StringComparison]::Ordinal) `
        -or $RelativePath.Contains('\')) {
        throw "Rollback blocked: manifest contains a non-normalized relative path '$RelativePath': $ManifestPath"
    }

    $segments = $RelativePath.Split('/')
    foreach ($segment in $segments) {
        if ([string]::IsNullOrEmpty($segment) `
            -or $segment -eq '.' `
            -or $segment -eq '..' `
            -or $segment.EndsWith(' ', [System.StringComparison]::Ordinal) `
            -or $segment.EndsWith('.', [System.StringComparison]::Ordinal) `
            -or $segment -match '[<>:"|?*\x00-\x1F]' `
            -or (Test-IsWindowsReservedName -Segment $segment)) {
            throw "Rollback blocked: manifest contains an invalid normalized path '$RelativePath': $ManifestPath"
        }
    }

    try {
        $platformRelativePath = $RelativePath.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
        $fullPath = [System.IO.Path]::GetFullPath((Join-Path $LibraryRoot $platformRelativePath))
    }
    catch {
        throw "Rollback blocked: manifest path could not be resolved '$RelativePath': $ManifestPath"
    }

    if (-not $fullPath.StartsWith($LibraryRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Rollback blocked: manifest path escapes the library root '$RelativePath': $ManifestPath"
    }

    return $fullPath
}

try {
    $rootItem = Get-Item -LiteralPath $Root -Force -ErrorAction Stop
}
catch {
    throw "Rollback blocked: unable to access the library root: $Root"
}

if (-not $rootItem.PSIsContainer) {
    throw "Rollback blocked: the library root is not a directory: $($rootItem.FullName)"
}

$normalizedRoot = [System.IO.Path]::GetFullPath($rootItem.FullName)
$rootPath = [System.IO.Path]::GetPathRoot($normalizedRoot)
if (-not [string]::Equals($normalizedRoot, $rootPath, [System.StringComparison]::OrdinalIgnoreCase)) {
    $normalizedRoot = $normalizedRoot.TrimEnd([char[]]@('\', '/'))
}
$normalizedRootPrefix = if ($normalizedRoot.EndsWith([System.IO.Path]::DirectorySeparatorChar)) {
    $normalizedRoot
}
else {
    $normalizedRoot + [System.IO.Path]::DirectorySeparatorChar
}
$configPath = Join-Path $normalizedRoot '.mygitpuller\config.json'
$rollbackManifestPath = Join-Path $normalizedRoot '.mygitpuller\rollback-exclusions-v1.json'
$legacyCachePath = Join-Path $normalizedRoot '.git_repo_cache.json'

if (Test-PathExistsFailClosed -LiteralPath $configPath -Description 'the configuration file') {
    try {
        $config = Get-Content -LiteralPath $configPath -Raw -ErrorAction Stop |
            ConvertFrom-Json -ErrorAction Stop
        if ($null -eq $config -or $config -isnot [pscustomobject]) {
            throw 'The configuration root must be a JSON object.'
        }
    }
    catch {
        throw "Rollback blocked: unable to read a valid configuration file: $configPath"
    }

    $excludedPathsProperty = @(
        $config.PSObject.Properties |
            Where-Object { $_.Name -ieq 'excludedPaths' } |
            Select-Object -First 1
    )
    if ($excludedPathsProperty.Count -gt 0) {
        $excludedPathsValue = $excludedPathsProperty[0].Value
        $excludedPathEntries = @($excludedPathsValue)
        if ($null -ne $excludedPathsValue -and $excludedPathEntries.Count -gt 0) {
            throw "Rollback blocked: move every excludedPaths directory outside the library root, then clear excludedPaths: $configPath"
        }
    }
}

if (Test-PathExistsFailClosed -LiteralPath $rollbackManifestPath -Description 'the rollback exclusion manifest') {
    try {
        $rollbackManifest = Get-Content -LiteralPath $rollbackManifestPath -Raw -ErrorAction Stop |
            ConvertFrom-Json -ErrorAction Stop
        if ($null -eq $rollbackManifest -or $rollbackManifest -isnot [pscustomobject]) {
            throw 'The manifest root must be a JSON object.'
        }

        $schemaVersionProperty = Get-RequiredJsonProperty `
            -InputObject $rollbackManifest `
            -Name 'schemaVersion' `
            -SourcePath $rollbackManifestPath
        $schemaVersion = $schemaVersionProperty.Value
        if (-not (Test-IsJsonInteger -Value $schemaVersion) -or $schemaVersion -ne 1) {
            throw "Unsupported manifest schema version: $schemaVersion"
        }

        $recordedExcludedPathsProperty = Get-RequiredJsonProperty `
            -InputObject $rollbackManifest `
            -Name 'excludedPaths' `
            -SourcePath $rollbackManifestPath
        $recordedExcludedPaths = $recordedExcludedPathsProperty.Value
        if ($recordedExcludedPaths -isnot [System.Array] -or $recordedExcludedPaths.Count -eq 0) {
            throw 'Manifest excludedPaths must be a non-empty JSON array.'
        }
    }
    catch {
        throw "Rollback blocked: unable to read a valid rollback exclusion manifest: $rollbackManifestPath"
    }

    $previousRelativePath = $null
    foreach ($recordedExcludedPath in @($recordedExcludedPaths)) {
        if ($recordedExcludedPath -isnot [string]) {
            throw "Rollback blocked: rollback manifest contains a non-string excluded path: $rollbackManifestPath"
        }

        if ($null -ne $previousRelativePath `
            -and [string]::Compare(
                $previousRelativePath,
                $recordedExcludedPath,
                [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            throw "Rollback blocked: rollback manifest paths are not sorted and unique: $rollbackManifestPath"
        }

        $recordedFullPath = Resolve-RecordedExcludedPath `
            -RelativePath $recordedExcludedPath `
            -LibraryRoot $normalizedRoot `
            -LibraryRootPrefix $normalizedRootPrefix `
            -ManifestPath $rollbackManifestPath
        if (Test-PathExistsFailClosed -LiteralPath $recordedFullPath -Description "recorded excluded path '$recordedExcludedPath'") {
            throw "Rollback blocked: recorded excluded path still exists under the library root: $recordedFullPath"
        }

        $previousRelativePath = $recordedExcludedPath
    }
}

if (Test-PathExistsFailClosed -LiteralPath $legacyCachePath -Description 'the legacy repository cache') {
    throw "Rollback blocked: move the exact legacy cache filename before launching the old binary: $legacyCachePath"
}

Write-Output "Rollback preflight passed: current exclusions are empty, every recorded excluded path is absent, and the exact legacy cache filename is absent under '$normalizedRoot'."
