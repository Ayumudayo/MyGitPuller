param(
    [switch]$KeepTemp
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot 'GitPuller.csproj'
$rollbackPreflightScript = Join-Path $repoRoot 'scripts\Test-MyGitPullerRollback.ps1'
$testRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("MyGitPullerTests-" + [System.Guid]::NewGuid().ToString('N'))
$lockRecoveryIntegrationSkipped = $false

function Invoke-Native {
    param(
        [Parameter(Mandatory = $true)]
        [string]$FilePath,

        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [string]$WorkingDirectory = (Get-Location).Path
    )

    Push-Location -LiteralPath $WorkingDirectory
    try {
        $previousErrorActionPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $output = & $FilePath @Arguments 2>&1
        $exitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
        Pop-Location
    }

    $text = ($output | Out-String).Trim()
    if ($exitCode -ne 0) {
        throw "Command failed ($exitCode): $FilePath $($Arguments -join ' ')`n$text"
    }

    return $text
}

function Assert-True {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function Assert-Equal {
    param(
        [string]$Expected,
        [string]$Actual,
        [string]$Message
    )

    if ($Expected.Trim() -ne $Actual.Trim()) {
        throw "$Message`nExpected: $Expected`nActual:   $Actual"
    }
}

function Get-GitInstallationRoot {
    param([string]$ExecutablePath)

    if ([string]::IsNullOrWhiteSpace($ExecutablePath)) {
        return $null
    }

    try {
        $normalizedPath = [System.IO.Path]::GetFullPath($ExecutablePath)
    }
    catch {
        return $null
    }

    foreach ($relativePath in @('cmd\git.exe', 'mingw64\bin\git.exe', 'usr\bin\git.exe')) {
        $suffix = '\' + $relativePath
        if ($normalizedPath.EndsWith($suffix, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $normalizedPath.Substring(0, $normalizedPath.Length - $suffix.Length)
        }
    }

    return $null
}

function Test-TrustedGitExecutablePath {
    param([string]$ExecutablePath)

    $imageRoot = Get-GitInstallationRoot $ExecutablePath
    if ($null -eq $imageRoot) {
        return $false
    }

    try {
        $imageVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($ExecutablePath)
        $imageHasGitProduct = $imageVersion.ProductName -ceq 'Git'
        $imageHasGitDescription = $imageVersion.FileDescription -ceq 'Git for Windows'
        $imageHasGitCompany = $imageVersion.CompanyName -ceq 'The Git Development Community'
        if (-not ($imageHasGitProduct -and $imageHasGitDescription -and $imageHasGitCompany)) {
            return $false
        }

        foreach ($pathEntry in [Environment]::GetEnvironmentVariable('PATH').Split([System.IO.Path]::PathSeparator, [System.StringSplitOptions]::RemoveEmptyEntries)) {
            $directory = $pathEntry.Trim().Trim('"')
            $candidate = Join-Path $directory 'git.exe'
            if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
                continue
            }

            $candidateRoot = Get-GitInstallationRoot $candidate
            if ($null -eq $candidateRoot) {
                continue
            }

            $candidateVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($candidate)
            $candidateHasGitProduct = $candidateVersion.ProductName -ceq 'Git'
            $candidateHasGitDescription = $candidateVersion.FileDescription -ceq 'Git for Windows'
            $candidateHasGitCompany = $candidateVersion.CompanyName -ceq 'The Git Development Community'
            $candidateMatchesImage = [string]::Equals($candidateRoot, $imageRoot, [System.StringComparison]::OrdinalIgnoreCase)
            if ($candidateHasGitProduct -and $candidateHasGitDescription -and $candidateHasGitCompany -and $candidateMatchesImage) {
                return $true
            }
        }
    }
    catch {
        return $false
    }

    return $false
}

function Test-KnownReadOnlyNoIndexDiffProcess {
    param([object]$Process)

    $isGitImage = $Process.Name -ceq 'git.exe'
    $hasCommandLine = -not [string]::IsNullOrWhiteSpace($Process.CommandLine)
    $hasTrustedImage = Test-TrustedGitExecutablePath $Process.ExecutablePath
    if (-not ($isGitImage -and $hasCommandLine -and $hasTrustedImage)) {
        return $false
    }

    $knownArguments = @(
        '-c diff.mnemonicPrefix=false',
        '-c diff.noprefix=false',
        '-c core.quotePath=false',
        '-c safe.bareRepository=explicit',
        '-c core.hooksPath=NUL',
        '-c core.fsmonitor=',
        'diff --no-ext-diff --no-textconv --color=never --src-prefix=a/ --dst-prefix=b/ --no-index --raw --numstat -z -- /dev/null -'
    ) -join ' '
    $pattern = '^(?:"[^"]*\\git\.exe"|git\.exe|"git"|git) ' + [regex]::Escape($knownArguments) + '$'
    return [regex]::IsMatch($Process.CommandLine, $pattern)
}

function Test-LockRecoveryProcessScanIsUncontended {
    param([string]$Phase)

    try {
        $activeGitProcesses = @(
            Get-CimInstance Win32_Process -ErrorAction Stop |
                Where-Object { $_.Name -match '^git(?:\.exe|-)' }
        )
    }
    catch {
        $script:lockRecoveryIntegrationSkipped = $true
        Write-Warning "$Phase lock-recovery integration check skipped because active Git processes could not be enumerated."
        return $false
    }

    $unclassifiedGitProcesses = @(
        $activeGitProcesses | Where-Object { -not (Test-KnownReadOnlyNoIndexDiffProcess $_) }
    )
    if ($unclassifiedGitProcesses.Count -gt 0) {
        $script:lockRecoveryIntegrationSkipped = $true
        $processIds = ($unclassifiedGitProcesses | ForEach-Object { $_.ProcessId }) -join ', '
        Write-Warning "$Phase lock-recovery integration check skipped because active Git processes could not be proven to be the known read-only no-index diff helper. PIDs: $processIds"
        return $false
    }

    return $true
}

try {
    New-Item -ItemType Directory -Path $testRoot | Out-Null

    $appOut = Join-Path $testRoot 'app'
    Invoke-Native 'dotnet' @('publish', $projectPath, '-c', 'Debug', '-o', $appOut, '--nologo') $repoRoot | Out-Null

    $gitPullerExe = Join-Path $appOut 'GitPuller.exe'
    Assert-True (Test-Path -LiteralPath $gitPullerExe) "Published GitPuller.exe was not found: $gitPullerExe"

    $rollbackPreflightRoot = Join-Path $testRoot 'rollback-preflight'
    $rollbackConfigDirectory = Join-Path $rollbackPreflightRoot '.mygitpuller'
    $rollbackConfigPath = Join-Path $rollbackConfigDirectory 'config.json'
    $rollbackManifestPath = Join-Path $rollbackConfigDirectory 'rollback-exclusions-v1.json'
    $rollbackCachePath = Join-Path $rollbackPreflightRoot '.git_repo_cache.json'
    $rollbackArguments = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', $rollbackPreflightScript,
        '-Root', $rollbackPreflightRoot
    )
    New-Item -ItemType Directory -Path $rollbackPreflightRoot | Out-Null
    Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null

    New-Item -ItemType Directory -Path $rollbackConfigDirectory | Out-Null
    Set-Content -LiteralPath $rollbackConfigPath -Value '{ "excludedPaths": [] }' -Encoding UTF8
    Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null

    Set-Content -LiteralPath $rollbackConfigPath -Value '{ "excludedPaths": ["Archive"] }' -Encoding UTF8
    $excludedRollbackFailure = $null
    try {
        Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null
    }
    catch {
        $excludedRollbackFailure = $_.Exception.Message
    }
    Assert-True ($excludedRollbackFailure -match 'excludedPaths') 'Rollback preflight did not block a configured exclusion.'

    Set-Content -LiteralPath $rollbackConfigPath -Value '{ "excludedPaths": [] }' -Encoding UTF8
    $configLock = [System.IO.File]::Open(
        $rollbackConfigPath,
        [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::ReadWrite,
        [System.IO.FileShare]::None)
    try {
        $unreadableConfigFailure = $null
        try {
            Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null
        }
        catch {
            $unreadableConfigFailure = $_.Exception.Message
        }
        Assert-True ($null -ne $unreadableConfigFailure) 'Rollback preflight did not fail closed for an unreadable configuration file.'
    }
    finally {
        $configLock.Dispose()
    }

    Set-Content -LiteralPath $rollbackCachePath -Value '[]' -Encoding UTF8
    $legacyCacheRollbackFailure = $null
    try {
        Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null
    }
    catch {
        $legacyCacheRollbackFailure = $_.Exception.Message
    }
    Assert-True ($legacyCacheRollbackFailure -match 'legacy cache') 'Rollback preflight did not block the exact legacy cache filename.'
    Remove-Item -LiteralPath $rollbackCachePath -Force

    $recordedExcludedDirectory = Join-Path $rollbackPreflightRoot 'Archive'
    New-Item -ItemType Directory -Path $recordedExcludedDirectory | Out-Null
    Set-Content -LiteralPath $rollbackManifestPath -Value @'
{
  "schemaVersion": 1,
  "excludedPaths": [
    "Archive"
  ]
}
'@ -Encoding UTF8
    $recordedPathFailure = $null
    try {
        Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null
    }
    catch {
        $recordedPathFailure = $_.Exception.Message
    }
    Assert-True ($recordedPathFailure -match 'recorded excluded path still exists') 'Rollback preflight passed while a recorded excluded directory remained under the root.'

    $movedRecordedDirectory = Join-Path $testRoot 'rollback-preflight-moved-Archive'
    $rollbackRootPrefix = [System.IO.Path]::GetFullPath($testRoot).TrimEnd([char[]]@('\', '/')) + [System.IO.Path]::DirectorySeparatorChar
    $resolvedRecordedSource = [System.IO.Path]::GetFullPath($recordedExcludedDirectory)
    $resolvedRecordedDestination = [System.IO.Path]::GetFullPath($movedRecordedDirectory)
    Assert-True ($resolvedRecordedSource.StartsWith($rollbackRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) 'Unsafe rollback fixture move source escaped the integration root.'
    Assert-True ($resolvedRecordedDestination.StartsWith($rollbackRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) 'Unsafe rollback fixture move destination escaped the integration root.'
    Move-Item -LiteralPath $recordedExcludedDirectory -Destination $movedRecordedDirectory
    Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null

    Set-Content -LiteralPath $rollbackManifestPath -Value '{not-json' -Encoding UTF8
    $malformedManifestFailure = $null
    try {
        Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null
    }
    catch {
        $malformedManifestFailure = $_.Exception.Message
    }
    Assert-True ($malformedManifestFailure -match 'valid rollback exclusion manifest') 'Rollback preflight did not fail closed for a malformed rollback manifest.'

    Set-Content -LiteralPath $rollbackManifestPath -Value @'
{
  "schemaVersion": 1,
  "excludedPaths": [
    "Archive"
  ]
}
'@ -Encoding UTF8
    $manifestLock = [System.IO.File]::Open(
        $rollbackManifestPath,
        [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::ReadWrite,
        [System.IO.FileShare]::None)
    try {
        $unreadableManifestFailure = $null
        try {
            Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null
        }
        catch {
            $unreadableManifestFailure = $_.Exception.Message
        }
        Assert-True ($unreadableManifestFailure -match 'valid rollback exclusion manifest') 'Rollback preflight did not fail closed for an unreadable rollback manifest.'
    }
    finally {
        $manifestLock.Dispose()
    }
    Invoke-Native 'powershell' $rollbackArguments $repoRoot | Out-Null

    $caseRoot = Join-Path $testRoot 'all-branches'
    $remotePath = Join-Path $caseRoot 'remote.git'
    $seedPath = Join-Path $caseRoot 'seed'
    $secondaryRemotePath = Join-Path $caseRoot 'secondary-remote.git'
    $secondarySeedPath = Join-Path $caseRoot 'secondary-seed'
    $unicodeBranch = -join @([char]0xAE30, [char]0xB2A5, '/', [char]0xD55C, [char]0xAE00)
    $scanRoot = Join-Path $caseRoot 'scan'
    $repoPath = Join-Path $scanRoot 'repo'

    New-Item -ItemType Directory -Path $caseRoot, $scanRoot | Out-Null

    Invoke-Native 'git' @('init', '--bare', $remotePath) $caseRoot | Out-Null
    Invoke-Native 'git' @('clone', $remotePath, $seedPath) $caseRoot | Out-Null
    Invoke-Native 'git' @('config', 'user.name', 'Test User') $seedPath | Out-Null
    Invoke-Native 'git' @('config', 'user.email', 'test@example.invalid') $seedPath | Out-Null
    Invoke-Native 'git' @('checkout', '-b', 'main') $seedPath | Out-Null

    Set-Content -LiteralPath (Join-Path $seedPath 'main.txt') -Value 'main' -Encoding UTF8
    Invoke-Native 'git' @('add', 'main.txt') $seedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'main commit') $seedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', 'main') $seedPath | Out-Null
    Invoke-Native 'git' @('symbolic-ref', 'HEAD', 'refs/heads/main') $remotePath | Out-Null

    Invoke-Native 'git' @('checkout', '-b', 'feature/alpha') $seedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $seedPath 'feature.txt') -Value 'feature' -Encoding UTF8
    Invoke-Native 'git' @('add', 'feature.txt') $seedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'feature commit') $seedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', 'feature/alpha') $seedPath | Out-Null

    Invoke-Native 'git' @('clone', '--branch', 'main', $remotePath, $repoPath) $scanRoot | Out-Null

    Invoke-Native 'git' @('init', '--bare', $secondaryRemotePath) $caseRoot | Out-Null
    Invoke-Native 'git' @('clone', $secondaryRemotePath, $secondarySeedPath) $caseRoot | Out-Null
    Invoke-Native 'git' @('config', 'user.name', 'Secondary Test User') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('config', 'user.email', 'secondary@example.invalid') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('checkout', '-b', 'main') $secondarySeedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $secondarySeedPath 'secondary-main.txt') -Value 'secondary main' -Encoding UTF8
    Invoke-Native 'git' @('add', 'secondary-main.txt') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'secondary main') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', 'main') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('symbolic-ref', 'HEAD', 'refs/heads/main') $secondaryRemotePath | Out-Null
    Invoke-Native 'git' @('checkout', '-b', 'release/secondary') $secondarySeedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $secondarySeedPath 'secondary-release.txt') -Value 'secondary release' -Encoding UTF8
    Invoke-Native 'git' @('add', 'secondary-release.txt') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'secondary release') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', 'release/secondary') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('tag', 'v-delete-me') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('push', 'origin', 'v-delete-me') $secondarySeedPath | Out-Null
    Invoke-Native 'git' @('-C', $repoPath, 'remote', 'add', 'upstream', $secondaryRemotePath) $scanRoot | Out-Null

    Invoke-Native 'git' @('tag', 'v-delete-me') $seedPath | Out-Null
    Invoke-Native 'git' @('push', 'origin', 'v-delete-me') $seedPath | Out-Null

    foreach ($n in 1..5) {
        Invoke-Native 'git' @('checkout', '-B', "batch/$n", 'main') $seedPath | Out-Null
        Set-Content -LiteralPath (Join-Path $seedPath "batch-$n.txt") -Value "batch $n" -Encoding UTF8
        Invoke-Native 'git' @('add', "batch-$n.txt") $seedPath | Out-Null
        Invoke-Native 'git' @('commit', '-m', "batch branch $n") $seedPath | Out-Null
        Invoke-Native 'git' @('push', '-u', 'origin', "batch/$n") $seedPath | Out-Null
    }

    Invoke-Native 'git' @('checkout', '-B', 'topic.with-dots', 'main') $seedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $seedPath 'topic.txt') -Value 'topic branch' -Encoding UTF8
    Invoke-Native 'git' @('add', 'topic.txt') $seedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'topic branch') $seedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', 'topic.with-dots') $seedPath | Out-Null

    Invoke-Native 'git' @('checkout', '-B', $unicodeBranch, 'main') $seedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $seedPath 'unicode.txt') -Value 'unicode branch' -Encoding UTF8
    Invoke-Native 'git' @('add', 'unicode.txt') $seedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'unicode branch') $seedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', $unicodeBranch) $seedPath | Out-Null

    $initialBranchList = Invoke-Native 'git' @('-C', $repoPath, 'branch', '--format=%(refname:short)') $scanRoot
    Assert-True ($initialBranchList -notmatch 'feature/alpha') 'Test setup unexpectedly created the feature branch locally.'

    Invoke-Native $gitPullerExe @('--root', $scanRoot, '--rescan', '-w', '1', '-t', '120', '--verbose-report') $scanRoot | Out-Null

    $remoteFeatureSha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', 'refs/remotes/origin/feature/alpha') $scanRoot
    $localFeatureSha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', 'refs/heads/feature/alpha') $scanRoot
    Assert-Equal $remoteFeatureSha $localFeatureSha 'Feature branch was not mirrored into a local branch.'
    $remoteTopicSha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', 'refs/remotes/origin/topic.with-dots') $scanRoot
    $localTopicSha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', 'refs/heads/topic.with-dots') $scanRoot
    Assert-Equal $remoteTopicSha $localTopicSha 'Branch with dot characters was not mirrored correctly.'
    $remoteUnicodeSha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', "refs/remotes/origin/$unicodeBranch") $scanRoot
    $localUnicodeSha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', "refs/heads/$unicodeBranch") $scanRoot
    Assert-Equal $remoteUnicodeSha $localUnicodeSha 'Unicode branch was not mirrored correctly.'
    $remoteSecondarySha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', 'refs/remotes/upstream/release/secondary') $scanRoot
    $localSecondarySha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', 'refs/heads/upstream/release/secondary') $scanRoot
    Assert-Equal $remoteSecondarySha $localSecondarySha 'Secondary-remote branch was not mirrored to its namespaced local branch.'
    $secondaryUpstreamRemote = Invoke-Native 'git' @('-C', $repoPath, 'config', '--get', 'branch.upstream/release/secondary.remote') $scanRoot
    $secondaryUpstreamMerge = Invoke-Native 'git' @('-C', $repoPath, 'config', '--get', 'branch.upstream/release/secondary.merge') $scanRoot
    Assert-Equal 'upstream' $secondaryUpstreamRemote 'Secondary-remote local branch did not retain the expected upstream remote.'
    Assert-Equal 'refs/heads/release/secondary' $secondaryUpstreamMerge 'Secondary-remote local branch did not retain the expected upstream merge ref.'
    $report = Get-Content -Raw -LiteralPath (Join-Path $scanRoot 'git_update_report.md')
    $updateRefLines = [regex]::Matches($report, 'git update-ref').Count
    Assert-True ($updateRefLines -le 2) 'Branch sync still runs update-ref once per branch instead of batching.'
    $localSnapshotLines = [regex]::Matches($report, 'git for-each-ref --format=%\(refname\)%00%\(objectname\)%00%\(upstream:short\)%00%\(HEAD\) refs/heads').Count
    Assert-True ($localSnapshotLines -eq 1) "Expected exactly one bulk local-ref snapshot, found $localSnapshotLines."
    Assert-True ($report -notmatch 'rev-parse --verify --quiet refs/heads/') 'Branch sync still performs per-branch local rev-parse queries.'
    Assert-True ($report -notmatch 'symbolic-ref --quiet --short HEAD') 'Branch sync still performs a separate current-branch query.'
    Assert-True ($report -notmatch 'for-each-ref --format=.?%\(refname:short\).? refs/heads') 'Branch sync still performs a second local-head enumeration.'
    Assert-True ($report -notmatch 'git submodule ') 'A repository without .gitmodules still entered the submodule phase.'

    $submoduleCaseRoot = Join-Path $testRoot 'submodule-contract'
    $submoduleRemotePath = Join-Path $submoduleCaseRoot 'module-remote.git'
    $submoduleSeedPath = Join-Path $submoduleCaseRoot 'module-seed'
    $superRemotePath = Join-Path $submoduleCaseRoot 'super-remote.git'
    $superSeedPath = Join-Path $submoduleCaseRoot 'super-seed'
    $submoduleScanRoot = Join-Path $submoduleCaseRoot 'scan'
    $superClonePath = Join-Path $submoduleScanRoot 'super-clone'
    $nestedSubmodulePath = Join-Path $superClonePath 'deps\lib space'
    New-Item -ItemType Directory -Path $submoduleCaseRoot, $submoduleScanRoot | Out-Null

    Invoke-Native 'git' @('init', '--bare', $submoduleRemotePath) $submoduleCaseRoot | Out-Null
    Invoke-Native 'git' @('clone', $submoduleRemotePath, $submoduleSeedPath) $submoduleCaseRoot | Out-Null
    Invoke-Native 'git' @('config', 'user.name', 'Submodule Test User') $submoduleSeedPath | Out-Null
    Invoke-Native 'git' @('config', 'user.email', 'submodule@example.invalid') $submoduleSeedPath | Out-Null
    Invoke-Native 'git' @('checkout', '-b', 'main') $submoduleSeedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $submoduleSeedPath 'module.txt') -Value 'module content' -Encoding UTF8
    Invoke-Native 'git' @('add', 'module.txt') $submoduleSeedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'module seed') $submoduleSeedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', 'main') $submoduleSeedPath | Out-Null
    Invoke-Native 'git' @('symbolic-ref', 'HEAD', 'refs/heads/main') $submoduleRemotePath | Out-Null

    Invoke-Native 'git' @('init', '--bare', $superRemotePath) $submoduleCaseRoot | Out-Null
    Invoke-Native 'git' @('clone', $superRemotePath, $superSeedPath) $submoduleCaseRoot | Out-Null
    Invoke-Native 'git' @('config', 'user.name', 'Superproject Test User') $superSeedPath | Out-Null
    Invoke-Native 'git' @('config', 'user.email', 'superproject@example.invalid') $superSeedPath | Out-Null
    Invoke-Native 'git' @('checkout', '-b', 'main') $superSeedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $superSeedPath 'root.txt') -Value 'superproject content' -Encoding UTF8
    Invoke-Native 'git' @('add', 'root.txt') $superSeedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'superproject seed') $superSeedPath | Out-Null
    Invoke-Native 'git' @('-c', 'protocol.file.allow=always', 'submodule', 'add', $submoduleRemotePath, 'deps/lib space') $superSeedPath | Out-Null
    Invoke-Native 'git' @('commit', '-am', 'add submodule with spaces') $superSeedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', 'main') $superSeedPath | Out-Null
    Invoke-Native 'git' @('symbolic-ref', 'HEAD', 'refs/heads/main') $superRemotePath | Out-Null

    Invoke-Native 'git' @('clone', '--no-recurse-submodules', $superRemotePath, $superClonePath) $submoduleScanRoot | Out-Null
    Invoke-Native 'git' @('-C', $superClonePath, 'config', 'fetch.recurseSubmodules', 'true') $submoduleScanRoot | Out-Null
    $previousGitAllowProtocol = $env:GIT_ALLOW_PROTOCOL
    try {
        $env:GIT_ALLOW_PROTOCOL = 'file'
        Invoke-Native $gitPullerExe @('--root', $submoduleScanRoot, '--rescan', '-w', '1', '-t', '120', '--current-branch-only', '--no-pull', '--verbose-report') $submoduleScanRoot | Out-Null
    }
    finally {
        if ($null -eq $previousGitAllowProtocol) {
            Remove-Item Env:GIT_ALLOW_PROTOCOL -ErrorAction SilentlyContinue
        }
        else {
            $env:GIT_ALLOW_PROTOCOL = $previousGitAllowProtocol
        }
    }

    $expectedSubmoduleSha = Invoke-Native 'git' @('-C', $superClonePath, 'rev-parse', 'HEAD:deps/lib space') $submoduleScanRoot
    $actualSubmoduleSha = Invoke-Native 'git' @('-C', $nestedSubmodulePath, 'rev-parse', 'HEAD') $submoduleScanRoot
    Assert-Equal $expectedSubmoduleSha $actualSubmoduleSha 'Initialized submodule did not converge to the superproject gitlink.'
    $submoduleReport = Get-Content -Raw -LiteralPath (Join-Path $submoduleScanRoot 'git_update_report.md')
    $submoduleStatusCount = [regex]::Matches($submoduleReport, 'git submodule status --recursive').Count
    Assert-True ($submoduleStatusCount -eq 2) "Expected exactly two recursive submodule status snapshots, found $submoduleStatusCount."
    $nonRecursiveFetch = 'git fetch --all --prune --prune-tags --tags --force --recurse-submodules=no'
    $nonRecursiveFetchCount = [regex]::Matches($submoduleReport, [regex]::Escape($nonRecursiveFetch)).Count
    Assert-True ($nonRecursiveFetchCount -eq 2) "Expected top-level and nested non-recursive fetches, found $nonRecursiveFetchCount."
    $firstSubmoduleStatus = $submoduleReport.IndexOf('git submodule status --recursive', [System.StringComparison]::Ordinal)
    $nestedFetch = $submoduleReport.LastIndexOf($nonRecursiveFetch, [System.StringComparison]::Ordinal)
    $lastSubmoduleStatus = $submoduleReport.LastIndexOf('git submodule status --recursive', [System.StringComparison]::Ordinal)
    Assert-True ($firstSubmoduleStatus -ge 0 -and $firstSubmoduleStatus -lt $nestedFetch -and $nestedFetch -lt $lastSubmoduleStatus) 'Submodule status/fetch/status ordering was not preserved.'

    Invoke-Native 'git' @('-C', $repoPath, 'tag', '-d', 'v-delete-me') $scanRoot | Out-Null
    Invoke-Native 'git' @('push', 'origin', ':refs/tags/v-delete-me') $seedPath | Out-Null
    Invoke-Native 'git' @('push', 'origin', ':refs/tags/v-delete-me') $secondarySeedPath | Out-Null
    Invoke-Native $gitPullerExe @('--root', $scanRoot, '--rescan', '-w', '1', '-t', '120') $scanRoot | Out-Null
    $deletedTag = & git -C $repoPath rev-parse --verify --quiet refs/tags/v-delete-me
    Assert-True ($LASTEXITCODE -ne 0) 'Deleted remote tag was not pruned locally.'

    Invoke-Native 'git' @('checkout', 'feature/alpha') $seedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $seedPath 'feature.txt') -Value 'remote feature update' -Encoding UTF8
    Invoke-Native 'git' @('add', 'feature.txt') $seedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'remote feature update') $seedPath | Out-Null
    Invoke-Native 'git' @('push', 'origin', 'feature/alpha') $seedPath | Out-Null

    Invoke-Native 'git' @('-C', $repoPath, 'config', 'user.name', 'Local Test User') $scanRoot | Out-Null
    Invoke-Native 'git' @('-C', $repoPath, 'config', 'user.email', 'local-test@example.invalid') $scanRoot | Out-Null
    Invoke-Native 'git' @('-C', $repoPath, 'checkout', 'feature/alpha') $scanRoot | Out-Null
    Set-Content -LiteralPath (Join-Path $repoPath 'feature.txt') -Value 'local divergent update' -Encoding UTF8
    Invoke-Native 'git' @('-C', $repoPath, 'add', 'feature.txt') $scanRoot | Out-Null
    Invoke-Native 'git' @('-C', $repoPath, 'commit', '-m', 'local divergent update') $scanRoot | Out-Null
    Invoke-Native 'git' @('-C', $repoPath, 'checkout', '-b', 'local-only') $scanRoot | Out-Null
    Set-Content -LiteralPath (Join-Path $repoPath 'local-only.txt') -Value 'local only' -Encoding UTF8
    Invoke-Native 'git' @('-C', $repoPath, 'add', 'local-only.txt') $scanRoot | Out-Null
    Invoke-Native 'git' @('-C', $repoPath, 'commit', '-m', 'local-only branch') $scanRoot | Out-Null

    Invoke-Native 'git' @('checkout', 'main') $seedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $seedPath 'main.txt') -Value 'remote main update' -Encoding UTF8
    Invoke-Native 'git' @('add', 'main.txt') $seedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'remote main update') $seedPath | Out-Null
    Invoke-Native 'git' @('push', 'origin', 'main') $seedPath | Out-Null

    Invoke-Native 'git' @('-C', $repoPath, 'checkout', 'main') $scanRoot | Out-Null
    Set-Content -LiteralPath (Join-Path $repoPath 'main.txt') -Value 'dirty local main' -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $repoPath 'untracked.tmp') -Value 'delete me' -Encoding UTF8

    $canTestAgedLockRecovery = Test-LockRecoveryProcessScanIsUncontended 'Aged-lock'
    $staleIndexLock = Join-Path $repoPath '.git\index.lock'
    if ($canTestAgedLockRecovery) {
        Set-Content -LiteralPath $staleIndexLock -Value 'stale lock' -Encoding UTF8
        (Get-Item -LiteralPath $staleIndexLock).LastWriteTimeUtc = [DateTime]::UtcNow.AddHours(-2)
    }

    Invoke-Native $gitPullerExe @('--root', $scanRoot, '--rescan', '-w', '1', '-t', '120') $scanRoot | Out-Null

    $remoteFeatureSha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', 'refs/remotes/origin/feature/alpha') $scanRoot
    $localFeatureSha = Invoke-Native 'git' @('-C', $repoPath, 'rev-parse', 'refs/heads/feature/alpha') $scanRoot
    Assert-Equal $remoteFeatureSha $localFeatureSha 'Diverged local feature branch was not force-synced to the remote branch.'
    $localOnlyExists = & git -C $repoPath rev-parse --verify --quiet refs/heads/local-only
    Assert-True ($LASTEXITCODE -ne 0) 'Local-only branch was not deleted during force mirror sync.'

    $mainContent = Get-Content -Raw -LiteralPath (Join-Path $repoPath 'main.txt')
    Assert-Equal 'remote main update' $mainContent 'Dirty tracked worktree content was not reset to the remote main branch.'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $repoPath 'untracked.tmp'))) 'Untracked worktree file was not removed.'
    if ($canTestAgedLockRecovery) {
        Assert-True (-not (Test-Path -LiteralPath $staleIndexLock)) 'Stale .git/index.lock was not removed.'
    }

    if (Test-LockRecoveryProcessScanIsUncontended 'Observed-failure') {
        $freshLock = Join-Path $repoPath '.git\index.lock'
        Set-Content -LiteralPath $freshLock -Value 'fresh lock' -Encoding UTF8
        Invoke-Native $gitPullerExe @('--root', $scanRoot, '--rescan', '-w', '1', '-t', '120', '--stale-lock-minutes', '999') $scanRoot | Out-Null
        Assert-True (-not (Test-Path -LiteralPath $freshLock)) 'A recent lock with no active owner was not removed after Git reported a lock conflict.'
        $observedLockReport = Get-Content -Raw -LiteralPath (Join-Path $scanRoot 'git_update_report.md')
        Assert-True ($observedLockReport -match 'Age-Gated Skips: 1') 'The preflight scan did not retain the recent lock under its configured age threshold.'
        Assert-True ($observedLockReport -match 'Removed Git lock file .*race-free deletion lease was held') 'The observed lock-conflict cleanup did not report its verified deletion.'
    }

    Invoke-Native $gitPullerExe @('--root', $scanRoot, '--rescan', '-w', '1', '-t', '120') $scanRoot | Out-Null
    Start-Sleep -Milliseconds 1100
    Invoke-Native $gitPullerExe @('--root', $scanRoot, '-w', '1', '-t', '120') $scanRoot | Out-Null
    $reports = Get-ChildItem -LiteralPath $scanRoot -Filter 'git_update_report*.md'
    Assert-True ($reports.Count -ge 2) 'Reports were overwritten instead of using per-run report paths.'

    $report = Get-Content -Raw -LiteralPath (Join-Path $scanRoot 'git_update_report.md')
    Assert-True ($report -notmatch '## Worker Execution Details') 'Default report should not include verbose worker summaries.'
    Assert-True ($report -match '### Git Commands') 'Default report did not include command purpose and elapsed details.'
    Invoke-Native $gitPullerExe @('--root', $scanRoot, '--rescan', '-w', '1', '-t', '120', '--verbose-report') $scanRoot | Out-Null
    $verboseReport = Get-Content -Raw -LiteralPath (Join-Path $scanRoot 'git_update_report.md')
    Assert-True ($verboseReport -match '## Worker Execution Details') 'Verbose report did not include worker execution summaries.'
    Assert-True ($verboseReport -match '\| Started \| Working Directory \| Category \| Purpose \| Duration \| Result \| Command \|') 'Verbose report did not include operation details.'
    $inventoryCaseRoot = Join-Path $testRoot 'strict-inventory'
    $inventoryRemotePath = Join-Path $inventoryCaseRoot 'remote.git'
    $inventorySeedPath = Join-Path $inventoryCaseRoot 'seed'
    $inventoryRoot = Join-Path $inventoryCaseRoot 'scan'
    $inventoryRepoOne = Join-Path $inventoryRoot 'RepoOne'
    $inventoryRepoTwo = Join-Path $inventoryRoot 'RepoTwo'
    $inventoryRepoThree = Join-Path $inventoryRoot 'RepoThree'
    $excludedRepo = Join-Path $inventoryRoot 'Excluded\HiddenRepo'
    New-Item -ItemType Directory -Path $inventoryCaseRoot, $inventoryRoot | Out-Null
    Invoke-Native 'git' @('init', '--bare', $inventoryRemotePath) $inventoryCaseRoot | Out-Null
    Invoke-Native 'git' @('clone', $inventoryRemotePath, $inventorySeedPath) $inventoryCaseRoot | Out-Null
    Invoke-Native 'git' @('config', 'user.name', 'Inventory Test User') $inventorySeedPath | Out-Null
    Invoke-Native 'git' @('config', 'user.email', 'inventory@example.invalid') $inventorySeedPath | Out-Null
    Invoke-Native 'git' @('checkout', '-b', 'main') $inventorySeedPath | Out-Null
    Set-Content -LiteralPath (Join-Path $inventorySeedPath 'main.txt') -Value 'inventory' -Encoding UTF8
    Invoke-Native 'git' @('add', 'main.txt') $inventorySeedPath | Out-Null
    Invoke-Native 'git' @('commit', '-m', 'inventory seed') $inventorySeedPath | Out-Null
    Invoke-Native 'git' @('push', '-u', 'origin', 'main') $inventorySeedPath | Out-Null
    Invoke-Native 'git' @('symbolic-ref', 'HEAD', 'refs/heads/main') $inventoryRemotePath | Out-Null
    Invoke-Native 'git' @('clone', $inventoryRemotePath, $inventoryRepoOne) $inventoryRoot | Out-Null
    Invoke-Native 'git' @('clone', $inventoryRemotePath, $inventoryRepoTwo) $inventoryRoot | Out-Null

    $cachePath = Join-Path $inventoryRoot '.git_repo_cache.json'
    @($inventoryRepoOne, $inventoryRepoOne) | ConvertTo-Json | Set-Content -LiteralPath $cachePath -Encoding UTF8
    $fastInventoryArgs = @('--root', $inventoryRoot, '-w', '2', '-t', '120', '--current-branch-only', '--no-init-submodules', '--no-pull')

    $strictRunOutput = Invoke-Native $gitPullerExe $fastInventoryArgs $inventoryRoot
    Assert-True ($strictRunOutput -match 'Found 2 repositories') 'Strict discovery still trusted the stale one-repository cache.'
    Assert-True (-not (Test-Path -LiteralPath $cachePath)) 'Successful strict discovery did not remove the authoritative legacy cache filename.'
    $legacyBackups = @(Get-ChildItem -LiteralPath $inventoryRoot -Filter '.git_repo_cache.json.legacy-v1.*.bak')
    Assert-True ($legacyBackups.Count -eq 1) 'Legacy cache was not renamed to exactly one versioned backup.'

    Invoke-Native 'git' @('clone', $inventoryRemotePath, $inventoryRepoThree) $inventoryRoot | Out-Null
    Set-Content -LiteralPath $cachePath -Value '{not-json' -Encoding UTF8
    $rescanCompatibilityOutput = Invoke-Native $gitPullerExe @($fastInventoryArgs + '--rescan') $inventoryRoot
    Assert-True ($rescanCompatibilityOutput -match 'Found 3 repositories') '--rescan compatibility mode did not perform the same strict full discovery.'
    Assert-True (-not (Test-Path -LiteralPath $cachePath)) 'Recreated corrupt legacy cache remained at the authoritative filename.'
    $legacyBackups = @(Get-ChildItem -LiteralPath $inventoryRoot -Filter '.git_repo_cache.json.legacy-v1.*.bak')
    Assert-True ($legacyBackups.Count -eq 2) 'A recreated legacy cache did not receive a unique second backup name.'
    Assert-True (@($legacyBackups | Where-Object { (Get-Content -Raw -LiteralPath $_.FullName) -match '\{not-json' }).Count -eq 1) 'Corrupt legacy cache contents were not preserved in a backup.'

    New-Item -ItemType Directory -Path (Split-Path -Parent $excludedRepo) | Out-Null
    Invoke-Native 'git' @('clone', $inventoryRemotePath, $excludedRepo) (Split-Path -Parent $excludedRepo) | Out-Null
    $excludedLock = Join-Path $excludedRepo '.git\index.lock'
    Set-Content -LiteralPath $excludedLock -Value 'must remain untouched' -Encoding UTF8
    $configDirectory = Join-Path $inventoryRoot '.mygitpuller'
    New-Item -ItemType Directory -Path $configDirectory | Out-Null
    $inventoryConfigPath = Join-Path $configDirectory 'config.json'
    @{ excludedPaths = @('Excluded') } | ConvertTo-Json | Set-Content -LiteralPath $inventoryConfigPath -Encoding UTF8
    $excludedRunOutput = Invoke-Native $gitPullerExe $fastInventoryArgs $inventoryRoot
    Assert-True ($excludedRunOutput -match 'Found 3 repositories') 'Configured exclusion was not applied to strict CLI discovery.'
    Assert-True (Test-Path -LiteralPath $excludedLock) 'Excluded repository was processed by the runner.'
    $inventoryRollbackManifestPath = Join-Path $configDirectory 'rollback-exclusions-v1.json'
    Assert-True (Test-Path -LiteralPath $inventoryRollbackManifestPath -PathType Leaf) 'Successful strict discovery with exclusions did not create the rollback manifest.'
    $inventoryRollbackManifest = Get-Content -Raw -LiteralPath $inventoryRollbackManifestPath | ConvertFrom-Json
    Assert-True ($inventoryRollbackManifest.schemaVersion -eq 1) 'Rollback manifest did not record schema version 1.'
    Assert-True (@($inventoryRollbackManifest.excludedPaths).Count -eq 1 -and $inventoryRollbackManifest.excludedPaths[0] -eq 'Excluded') 'Rollback manifest did not record the normalized exclusion.'

    $runnerMustNotStartSentinel = Join-Path $inventoryRepoTwo 'manifest-write-failure-must-survive.txt'
    Set-Content -LiteralPath $runnerMustNotStartSentinel -Value 'runner must not start' -Encoding UTF8
    $manifestBeforeWriteFailure = [System.IO.File]::ReadAllBytes($inventoryRollbackManifestPath)
    $inventoryManifestLock = [System.IO.File]::Open(
        $inventoryRollbackManifestPath,
        [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::ReadWrite,
        [System.IO.FileShare]::None)
    try {
        $manifestWriteFailure = $null
        try {
            Invoke-Native $gitPullerExe $fastInventoryArgs $inventoryRoot | Out-Null
        }
        catch {
            $manifestWriteFailure = $_.Exception.Message
        }
        Assert-True ($manifestWriteFailure -match 'Rollback exclusion manifest') 'Manifest persistence failure did not fail the CLI closed.'
        Assert-True (Test-Path -LiteralPath $runnerMustNotStartSentinel) 'The destructive runner started after rollback manifest persistence failed.'
    }
    finally {
        $inventoryManifestLock.Dispose()
    }
    $manifestAfterWriteFailure = [System.IO.File]::ReadAllBytes($inventoryRollbackManifestPath)
    Assert-True ([System.Convert]::ToBase64String($manifestBeforeWriteFailure) -eq [System.Convert]::ToBase64String($manifestAfterWriteFailure)) 'Manifest persistence failure modified the durable manifest.'

    $originUrl = Invoke-Native 'git' @('-C', $inventoryRepoOne, 'config', '--get', 'remote.origin.url') $inventoryRoot
    Invoke-Native 'git' @('-C', $inventoryRepoOne, 'config', '--unset-all', 'remote.origin.url') $inventoryRoot | Out-Null
    $scannerOriginConfig = Join-Path $inventoryRepoOne '.git\scanner-origin.inc'
    Invoke-Native 'git' @('config', '--file', $scannerOriginConfig, 'remote.origin.url', $originUrl) $inventoryRoot | Out-Null
    Invoke-Native 'git' @('-C', $inventoryRepoOne, 'config', '--add', 'include.path', 'scanner-origin.inc') $inventoryRoot | Out-Null
    $summaryPath = Join-Path $inventoryCaseRoot 'runner-inventory-summary.json'
    $previousSummaryPath = $env:MYGITPULLER_COMMAND_SUMMARY_PATH
    $previousTracePath = $env:MYGITPULLER_COMMAND_TRACE_PATH
    try {
        $env:MYGITPULLER_COMMAND_SUMMARY_PATH = $summaryPath
        Remove-Item Env:MYGITPULLER_COMMAND_TRACE_PATH -ErrorAction SilentlyContinue
        Invoke-Native $gitPullerExe $fastInventoryArgs $inventoryRoot | Out-Null
    }
    finally {
        if ($null -eq $previousSummaryPath) {
            Remove-Item Env:MYGITPULLER_COMMAND_SUMMARY_PATH -ErrorAction SilentlyContinue
        }
        else {
            $env:MYGITPULLER_COMMAND_SUMMARY_PATH = $previousSummaryPath
        }
        if ($null -eq $previousTracePath) {
            Remove-Item Env:MYGITPULLER_COMMAND_TRACE_PATH -ErrorAction SilentlyContinue
        }
        else {
            $env:MYGITPULLER_COMMAND_TRACE_PATH = $previousTracePath
        }
    }
    $summary = Get-Content -Raw -LiteralPath $summaryPath | ConvertFrom-Json
    Assert-True ($summary.MetricScope -eq 'runner+inventory') 'Command summary did not publish runner+inventory scope.'
    Assert-True ($summary.Categories.inventory -ge 1) 'Scanner Git fallback was not counted in the inventory command category.'
    Assert-True ($summary.AppGitInvocationCount -ge $summary.Categories.inventory) 'Inventory attempts were omitted from AppGitInvocationCount.'

    $movedInventoryRepository = Join-Path $inventoryCaseRoot 'RepoTwo-moved-outside-scan'
    $testRootPrefix = [System.IO.Path]::GetFullPath($testRoot).TrimEnd([char[]]@('\', '/')) + [System.IO.Path]::DirectorySeparatorChar
    $resolvedMoveSource = [System.IO.Path]::GetFullPath($inventoryRepoTwo)
    $resolvedMoveDestination = [System.IO.Path]::GetFullPath($movedInventoryRepository)
    Assert-True ($resolvedMoveSource.StartsWith($testRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) 'Unsafe repository move source escaped the integration test root.'
    Assert-True ($resolvedMoveDestination.StartsWith($testRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) 'Unsafe repository move destination escaped the integration test root.'
    Move-Item -LiteralPath $inventoryRepoTwo -Destination $movedInventoryRepository
    $movedRepositoryOutput = Invoke-Native $gitPullerExe $fastInventoryArgs $inventoryRoot
    Assert-True ($movedRepositoryOutput -match 'Found 2 repositories') 'A repository moved outside the library root remained in the fresh inventory.'

    @{ excludedPaths = @() } | ConvertTo-Json | Set-Content -LiteralPath $inventoryConfigPath -Encoding UTF8
    $inventoryRollbackArguments = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', $rollbackPreflightScript,
        '-Root', $inventoryRoot
    )
    $clearedButNotMovedFailure = $null
    try {
        Invoke-Native 'powershell' $inventoryRollbackArguments $repoRoot | Out-Null
    }
    catch {
        $clearedButNotMovedFailure = $_.Exception.Message
    }
    Assert-True ($clearedButNotMovedFailure -match 'recorded excluded path still exists') 'Clearing excludedPaths bypassed the durable rollback manifest while the excluded directory remained.'

    $movedExcludedDirectory = Join-Path $inventoryCaseRoot 'Excluded-moved-outside-scan'
    $resolvedExcludedMoveSource = [System.IO.Path]::GetFullPath((Split-Path -Parent $excludedRepo))
    $resolvedExcludedMoveDestination = [System.IO.Path]::GetFullPath($movedExcludedDirectory)
    Assert-True ($resolvedExcludedMoveSource.StartsWith($testRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) 'Unsafe excluded-directory move source escaped the integration test root.'
    Assert-True ($resolvedExcludedMoveDestination.StartsWith($testRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) 'Unsafe excluded-directory move destination escaped the integration test root.'
    Move-Item -LiteralPath $resolvedExcludedMoveSource -Destination $resolvedExcludedMoveDestination

    $manifestBeforeEmptyConfigRun = [System.IO.File]::ReadAllBytes($inventoryRollbackManifestPath)
    $emptyConfigRunOutput = Invoke-Native $gitPullerExe $fastInventoryArgs $inventoryRoot
    Assert-True ($emptyConfigRunOutput -match 'Found 2 repositories') 'Empty exclusions after moving the recorded directory produced an unexpected inventory.'
    Assert-True (Test-Path -LiteralPath $inventoryRollbackManifestPath -PathType Leaf) 'An empty exclusion list automatically deleted the rollback manifest.'
    $manifestAfterEmptyConfigRun = [System.IO.File]::ReadAllBytes($inventoryRollbackManifestPath)
    Assert-True ([System.Convert]::ToBase64String($manifestBeforeEmptyConfigRun) -eq [System.Convert]::ToBase64String($manifestAfterEmptyConfigRun)) 'An empty exclusion list rewrote the rollback manifest during the canary window.'
    Invoke-Native 'powershell' $inventoryRollbackArguments $repoRoot | Out-Null

    $duplicateDetectionRoot = Join-Path $inventoryCaseRoot 'duplicate-remote-scan'
    $duplicateRepoOne = Join-Path $duplicateDetectionRoot 'DuplicateOne'
    $duplicateRepoTwo = Join-Path $duplicateDetectionRoot 'DuplicateTwo'
    $duplicateCredentialSentinel = 'MYGITPULLER_DUPLICATE_CREDENTIAL_SENTINEL_71F94D'
    $duplicateRemoteHost = 'duplicates.example.invalid'
    $duplicateRemoteOne = "https://${duplicateCredentialSentinel}:password@${duplicateRemoteHost}/team/repo.git?access_token=${duplicateCredentialSentinel}"
    $duplicateRemoteTwo = "ssh://${duplicateCredentialSentinel}@${duplicateRemoteHost}:22/team/repo.git"
    $inventoryRemoteFileUri = ([System.Uri]::new([System.IO.Path]::GetFullPath($inventoryRemotePath))).AbsoluteUri
    New-Item -ItemType Directory -Path $duplicateDetectionRoot | Out-Null
    Invoke-Native 'git' @('clone', $inventoryRemotePath, $duplicateRepoOne) $duplicateDetectionRoot | Out-Null
    Invoke-Native 'git' @('clone', $inventoryRemotePath, $duplicateRepoTwo) $duplicateDetectionRoot | Out-Null
    Invoke-Native 'git' @('-C', $duplicateRepoOne, 'config', '--local', "url.$inventoryRemoteFileUri.insteadOf", $duplicateRemoteOne) $duplicateDetectionRoot | Out-Null
    Invoke-Native 'git' @('-C', $duplicateRepoTwo, 'config', '--local', "url.$inventoryRemoteFileUri.insteadOf", $duplicateRemoteTwo) $duplicateDetectionRoot | Out-Null
    Invoke-Native 'git' @('-C', $duplicateRepoOne, 'remote', 'set-url', 'origin', $duplicateRemoteOne) $duplicateDetectionRoot | Out-Null
    Invoke-Native 'git' @('-C', $duplicateRepoTwo, 'remote', 'set-url', 'origin', $duplicateRemoteTwo) $duplicateDetectionRoot | Out-Null

    $duplicateDetectionArgs = @('--root', $duplicateDetectionRoot, '-w', '2', '-t', '120', '--current-branch-only', '--no-init-submodules', '--no-pull')
    $duplicateDetectionOutput = Invoke-Native $gitPullerExe $duplicateDetectionArgs $duplicateDetectionRoot
    $duplicateWarningHeader = 'Warning: Duplicate remote checkouts detected'
    Assert-True (([regex]::Matches($duplicateDetectionOutput, [regex]::Escape($duplicateWarningHeader))).Count -eq 1) 'Duplicate remote diagnostics did not emit exactly one warning block.'
    Assert-True ($duplicateDetectionOutput -match 'Remote fingerprint: sha256:[0-9a-f]{64}') 'Duplicate remote diagnostics did not emit a credential-safe fingerprint.'
    Assert-True ($duplicateDetectionOutput -match 'Checkouts: 2') 'Duplicate remote diagnostics did not report the checkout count.'
    Assert-True ($duplicateDetectionOutput -match 'Aggregate elapsed: [0-9]+\.[0-9]{3}s') 'Duplicate remote diagnostics did not report aggregate elapsed time.'
    Assert-True ($duplicateDetectionOutput.IndexOf($duplicateRepoOne, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) 'Duplicate remote diagnostics omitted the first repository path.'
    Assert-True ($duplicateDetectionOutput.IndexOf($duplicateRepoTwo, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) 'Duplicate remote diagnostics omitted the second repository path.'
    Assert-True ($duplicateDetectionOutput.IndexOf($duplicateCredentialSentinel, [System.StringComparison]::Ordinal) -lt 0) 'Duplicate remote diagnostics exposed the credential sentinel.'
    Assert-True ($duplicateDetectionOutput.IndexOf($duplicateRemoteHost, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) 'Duplicate remote diagnostics exposed the raw remote host.'
    Assert-True ($duplicateDetectionOutput.IndexOf($duplicateRemoteOne, [System.StringComparison]::Ordinal) -lt 0) 'Duplicate remote diagnostics exposed the raw HTTPS remote URL.'
    Assert-True ($duplicateDetectionOutput.IndexOf($duplicateRemoteTwo, [System.StringComparison]::Ordinal) -lt 0) 'Duplicate remote diagnostics exposed the raw SSH remote URL.'

    $singleDetectionRoot = Join-Path $inventoryCaseRoot 'single-remote-scan'
    $singleDetectionRepo = Join-Path $singleDetectionRoot 'OnlyCheckout'
    $singleCredentialSentinel = 'MYGITPULLER_SINGLE_CREDENTIAL_SENTINEL_0B8E2C'
    $singleRemote = "https://${singleCredentialSentinel}:password@single.example.invalid/team/repo.git?access_token=${singleCredentialSentinel}"
    New-Item -ItemType Directory -Path $singleDetectionRoot | Out-Null
    Invoke-Native 'git' @('clone', $inventoryRemotePath, $singleDetectionRepo) $singleDetectionRoot | Out-Null
    Invoke-Native 'git' @('-C', $singleDetectionRepo, 'config', '--local', "url.$inventoryRemoteFileUri.insteadOf", $singleRemote) $singleDetectionRoot | Out-Null
    Invoke-Native 'git' @('-C', $singleDetectionRepo, 'remote', 'set-url', 'origin', $singleRemote) $singleDetectionRoot | Out-Null
    $singleDetectionOutput = Invoke-Native $gitPullerExe @('--root', $singleDetectionRoot, '-w', '1', '-t', '120', '--current-branch-only', '--no-init-submodules', '--no-pull') $singleDetectionRoot
    Assert-True ($singleDetectionOutput.IndexOf($duplicateWarningHeader, [System.StringComparison]::Ordinal) -lt 0) 'A single checkout incorrectly produced a duplicate remote warning.'
    Assert-True ($singleDetectionOutput.IndexOf('Remote fingerprint:', [System.StringComparison]::Ordinal) -lt 0) 'A single checkout incorrectly produced duplicate remote details.'
    Assert-True ($singleDetectionOutput.IndexOf($singleCredentialSentinel, [System.StringComparison]::Ordinal) -lt 0) 'Single-remote execution exposed the credential sentinel.'

    $invalidConfigRoot = Join-Path $inventoryCaseRoot 'invalid-config-scan'
    $invalidConfigRepo = Join-Path $invalidConfigRoot 'Repo'
    New-Item -ItemType Directory -Path $invalidConfigRoot | Out-Null
    Invoke-Native 'git' @('clone', $inventoryRemotePath, $invalidConfigRepo) $inventoryCaseRoot | Out-Null
    $invalidConfigDirectory = Join-Path $invalidConfigRoot '.mygitpuller'
    New-Item -ItemType Directory -Path $invalidConfigDirectory | Out-Null
    Set-Content -LiteralPath (Join-Path $invalidConfigDirectory 'config.json') -Value '{ "excludedPaths": [' -Encoding UTF8
    $invalidCachePath = Join-Path $invalidConfigRoot '.git_repo_cache.json'
    Set-Content -LiteralPath $invalidCachePath -Value '["stale"]' -Encoding UTF8
    $invalidSummaryPath = Join-Path $inventoryCaseRoot 'invalid-config-summary.json'
    $previousSummaryPath = $env:MYGITPULLER_COMMAND_SUMMARY_PATH
    $previousTracePath = $env:MYGITPULLER_COMMAND_TRACE_PATH
    $invalidConfigFailure = $null
    try {
        $env:MYGITPULLER_COMMAND_SUMMARY_PATH = $invalidSummaryPath
        Remove-Item Env:MYGITPULLER_COMMAND_TRACE_PATH -ErrorAction SilentlyContinue
        try {
            Invoke-Native $gitPullerExe @('--root', $invalidConfigRoot, '-w', '1', '-t', '120') $invalidConfigRoot | Out-Null
        }
        catch {
            $invalidConfigFailure = $_.Exception.Message
        }
    }
    finally {
        if ($null -eq $previousSummaryPath) {
            Remove-Item Env:MYGITPULLER_COMMAND_SUMMARY_PATH -ErrorAction SilentlyContinue
        }
        else {
            $env:MYGITPULLER_COMMAND_SUMMARY_PATH = $previousSummaryPath
        }
        if ($null -eq $previousTracePath) {
            Remove-Item Env:MYGITPULLER_COMMAND_TRACE_PATH -ErrorAction SilentlyContinue
        }
        else {
            $env:MYGITPULLER_COMMAND_TRACE_PATH = $previousTracePath
        }
    }
    Assert-True ($invalidConfigFailure -match 'invalid JSON') 'Malformed library config did not fail closed.'
    Assert-True (Test-Path -LiteralPath $invalidCachePath) 'Legacy cache migrated even though config loading failed.'
    Assert-True (@(Get-ChildItem -LiteralPath $invalidConfigRoot -Filter '.git_repo_cache.json.legacy-v1.*.bak').Count -eq 0) 'Backup was created even though strict scan never succeeded.'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $invalidConfigRoot 'git_update_report.md'))) 'Runner executed after malformed config failure.'
    $invalidSummary = Get-Content -Raw -LiteralPath $invalidSummaryPath | ConvertFrom-Json
    Assert-True ($invalidSummary.AppGitInvocationCount -eq 0) 'Git commands ran after malformed config failure.'

    if ($lockRecoveryIntegrationSkipped) {
        Write-Warning 'Integration tests passed with one or more lock-recovery CLI checks skipped because the global Git process scan was not uncontended.'
    }
    else {
        Write-Host 'Integration tests passed.'
    }
}
finally {
    if ($KeepTemp) {
        Write-Host "Kept temp directory: $testRoot"
    }
    elseif (Test-Path -LiteralPath $testRoot) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
