[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string[]]$Executable,

    [ValidateSet('S0', 'S1', 'S2', 'U0', 'U1', 'U2', 'U3', 'U4', 'U5', 'U6', 'U8', 'F0', 'F1', 'F2', 'Correctness', 'Calibration', 'Median', 'Tail', 'Release')]
    [string[]]$Scenario = @('U0'),

    [ValidateRange(0, 4096)]
    [int]$RepositoryCount = 0,

    [ValidateRange(0, 4096)]
    [int]$BranchCount = 0,

    [ValidateRange(1, 256)]
    [int]$Workers = 8,

    [ValidateRange(0, 1000)]
    [int]$WarmupIterations = 2,

    [ValidateRange(1, 1000)]
    [int]$MeasureIterations = 10,

    [ValidateRange(1, 1000)]
    [int]$TailIterations = 30,

    [int]$RandomSeed = 20260713,

    [string]$OutputDirectory = '',

    [switch]$KeepTemp,

    [switch]$SnapshotTimingFixtures,

    [switch]$TraceCommands,

    [switch]$DryRun,

    [switch]$StatisticsSelfTest,

    [string]$CandidateLabel = 'candidate',

    [ValidateRange(0.0, 1.0)]
    [double]$MaxBaselineCoefficientOfVariation = 0.05,

    [ValidateRange(0.0, 1.0)]
    [double]$MaxPairedRelativeMad = 0.03,

    [ValidateRange(0.0, 1.0)]
    [double]$MaxBaselinePairedMedian = 0.02,

    [ValidateRange(1, 3600)]
    [int]$BenchmarkTimeoutSeconds = 1,

    [ValidateRange(5, 86400)]
    [int]$ProcessTimeoutSeconds = 900
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$script:RepoRoot = Split-Path -Parent $PSScriptRoot
$script:HelperProject = Join-Path $PSScriptRoot 'helpers\GitRemoteBench\GitRemoteBench.csproj'
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $script:RepoRoot 'artifacts\benchmarks'
}
$script:Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$script:FixtureSentinel = 'MGP_SENTINEL_SECRET_7Zp9vQ2n'
$script:RunSalt = [Guid]::NewGuid().ToString('N')
$script:RunRoot = $null
$script:HelperDirectory = $null
$script:OutputRoot = $null
$script:TrackedStateBefore = $null
$script:HostileEnvironmentSelfTestPassed = $false
$script:GitVariablesToRemove = @(
    'GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE', 'GIT_COMMON_DIR', 'GIT_OBJECT_DIRECTORY',
    'GIT_ALTERNATE_OBJECT_DIRECTORIES', 'GIT_CEILING_DIRECTORIES', 'GIT_DISCOVERY_ACROSS_FILESYSTEM',
    'GIT_CONFIG_PARAMETERS', 'GIT_CONFIG_SYSTEM', 'GIT_CONFIG', 'GIT_ATTR_SOURCE',
    'GIT_SSH', 'GIT_SSH_COMMAND', 'GIT_SSH_VARIANT', 'GIT_PROXY_COMMAND',
    'GIT_EXTERNAL_DIFF', 'GIT_DIFF_OPTS', 'GIT_NAMESPACE', 'GIT_REPLACE_REF_BASE',
    'GIT_SHALLOW_FILE', 'GIT_QUARANTINE_PATH', 'GIT_OPTIONAL_LOCKS',
    'GIT_LITERAL_PATHSPECS', 'GIT_GLOB_PATHSPECS', 'GIT_NOGLOB_PATHSPECS', 'GIT_ICASE_PATHSPECS',
    'GIT_EXEC_PATH', 'GIT_TEMPLATE_DIR', 'GIT_DEFAULT_HASH', 'GIT_DEFAULT_REF_FORMAT',
    'GIT_EDITOR', 'GIT_SEQUENCE_EDITOR', 'GIT_MERGE_AUTOEDIT', 'GIT_PAGER', 'GIT_PROGRESS_DELAY',
    'GIT_PROTOCOL', 'GIT_PROTOCOL_FROM_USER', 'GIT_ALLOW_PROTOCOL',
    'GIT_HTTP_USER_AGENT', 'GIT_SSL_NO_VERIFY', 'GIT_SSL_CAINFO', 'GIT_HTTP_PROXY', 'GIT_HTTPS_PROXY', 'GIT_NO_PROXY',
    'GIT_TRACE', 'GIT_TRACE_PACKET', 'GIT_TRACE_PACK_ACCESS', 'GIT_TRACE_PERFORMANCE',
    'GIT_TRACE_SETUP', 'GIT_TRACE_SHALLOW', 'GIT_TRACE_CURL', 'GIT_TRACE_CURL_NO_DATA',
    'GIT_TRACE2', 'GIT_TRACE2_PERF', 'GIT_TRACE2_EVENT', 'GIT_TRACE2_BRIEF', 'GIT_TRACE2_CONFIG_PARAMS',
    'GIT_TRACE2_DST_DEBUG', 'GIT_TRACE2_PARENT_SID', 'GIT_TRACE2_ENV_VARS', 'GIT_TRACE2_EVENT_NESTING',
    'MYGITPULLER_COMMAND_SUMMARY_PATH', 'MYGITPULLER_COMMAND_TRACE_PATH'
)

# Windows PowerShell -File passes comma-separated values as one literal argument.
$Executable = @($Executable | ForEach-Object { $_ -split ',' } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })

function Assert-BenchmarkCondition {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw $Message
    }
}

function Set-ProcessEnvironmentVariable {
    param([Parameter(Mandatory = $true)][string]$Name, [AllowNull()][object]$Value)

    if ($null -eq $Value) {
        # On Windows, Environment.SetEnvironmentVariable(name, null, Process) can leave
        # an empty entry. Git treats that as a configured path for variables such as
        # GIT_DIR, so remove the Env provider entry instead.
        Set-Item -LiteralPath "Env:\$Name" -Value $null
        return
    }

    [Environment]::SetEnvironmentVariable($Name, $Value, 'Process')
}

function ConvertTo-Sha256 {
    param([Parameter(Mandatory = $true)][string]$Text)

    $bytes = $script:Utf8NoBom.GetBytes($Text)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Get-FileSha256 {
    param([Parameter(Mandatory = $true)][string]$Path)

    $stream = [System.IO.File]::OpenRead($Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
        $stream.Dispose()
    }
}

function Write-Utf8NoBom {
    param([Parameter(Mandatory = $true)][string]$Path, [AllowEmptyString()][string]$Text)
    $parent = Split-Path -Parent $Path
    if ($parent -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($Path, $Text, $script:Utf8NoBom)
}

function Get-NormalizedTempRoot {
    return [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('\', '/')
}

function Assert-SafeBenchmarkRoot {
    param([Parameter(Mandatory = $true)][string]$Path)

    $resolved = [System.IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    $tempRoot = Get-NormalizedTempRoot
    $prefix = $tempRoot + [System.IO.Path]::DirectorySeparatorChar
    $leaf = Split-Path -Leaf $resolved
    Assert-BenchmarkCondition ($resolved.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) "Benchmark root is outside the OS temp directory: $resolved"
    Assert-BenchmarkCondition ($leaf.StartsWith('MyGitPullerBench-', [StringComparison]::Ordinal)) "Benchmark root does not use the required MyGitPullerBench-* leaf: $resolved"
    return $resolved
}

function Remove-SafeBenchmarkRoot {
    param([Parameter(Mandatory = $true)][string]$Path)
    $resolved = Assert-SafeBenchmarkRoot $Path
    if (Test-Path -LiteralPath $resolved) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

function ConvertTo-CommandLineArgument {
    param([AllowEmptyString()][string]$Value)

    if ($Value -notmatch '[\s"]') {
        return $Value
    }

    $builder = New-Object System.Text.StringBuilder
    [void]$builder.Append('"')
    $backslashes = 0
    foreach ($character in $Value.ToCharArray()) {
        if ($character -eq '\') {
            $backslashes++
            continue
        }

        if ($character -eq '"') {
            [void]$builder.Append(('\' * (($backslashes * 2) + 1)))
            [void]$builder.Append('"')
            $backslashes = 0
            continue
        }

        if ($backslashes -gt 0) {
            [void]$builder.Append(('\' * $backslashes))
            $backslashes = 0
        }
        [void]$builder.Append($character)
    }

    if ($backslashes -gt 0) {
        [void]$builder.Append(('\' * ($backslashes * 2)))
    }
    [void]$builder.Append('"')
    return $builder.ToString()
}

function Invoke-NativeChecked {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$WorkingDirectory,
        [hashtable]$Environment = @{}
    )

    $saved = @{}
    foreach ($key in $Environment.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        $value = $Environment[$key]
        Set-ProcessEnvironmentVariable $key $(if ($null -eq $value) { $null } else { [string]$value })
    }

    Push-Location -LiteralPath $WorkingDirectory
    try {
        $previousPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $output = & $FilePath @Arguments 2>&1
        $exitCode = $LASTEXITCODE
        $ErrorActionPreference = $previousPreference
    }
    finally {
        Pop-Location
        foreach ($key in $Environment.Keys) {
            Set-ProcessEnvironmentVariable $key $saved[$key]
        }
    }

    $text = ($output | Out-String).Trim()
    if ($exitCode -ne 0) {
        throw "Command failed ($exitCode): $FilePath $($Arguments -join ' ')`n$text"
    }
    return $text
}

function New-IsolatedGitEnvironment {
    param([Parameter(Mandatory = $true)][string]$FixtureRoot)

    $configRoot = Join-Path $FixtureRoot 'git-environment'
    $homeDirectory = Join-Path $configRoot 'home'
    $xdg = Join-Path $configRoot 'xdg'
    $hooks = Join-Path $configRoot 'hooks'
    $templates = Join-Path $configRoot 'templates'
    New-Item -ItemType Directory -Path $homeDirectory, $xdg, $hooks, $templates -Force | Out-Null
    $globalConfig = Join-Path $homeDirectory '.gitconfig'

    $settings = [ordered]@{
        'protocol.file.allow' = 'always'
        'core.autocrlf' = 'false'
        'core.fsmonitor' = 'false'
        'gc.auto' = '0'
        'maintenance.auto' = 'false'
        'credential.interactive' = 'never'
        'fetch.recurseSubmodules' = 'false'
        'core.hooksPath' = $hooks
        'init.templateDir' = $templates
    }

    # The application strips process-level Git config overrides. Keep fixture
    # policy in its isolated global file so child Git and submodules see it.
    $configLines = foreach ($entry in $settings.GetEnumerator()) {
        $section, $key = $entry.Key.Split('.', 2)
        if ($key.Contains('.')) {
            $subsection, $key = $key.Split('.', 2)
            "[$section ""$subsection""]"
        } else { "[$section]" }
        "$key = ""$($entry.Value.Replace('\', '/').Replace('"', '\"'))"""
    }
    Write-Utf8NoBom $globalConfig ($configLines -join [Environment]::NewLine)
    $environment = @{
        MYGITPULLER_LANG = 'en'
        HOME = $homeDirectory
        USERPROFILE = $homeDirectory
        XDG_CONFIG_HOME = $xdg
        GIT_CONFIG_NOSYSTEM = '1'
        GIT_ATTR_NOSYSTEM = '1'
        GIT_CONFIG_GLOBAL = $globalConfig
        GIT_TERMINAL_PROMPT = '0'
        GCM_INTERACTIVE = 'never'
        GIT_ASKPASS = 'echo'
        GIT_CONFIG_COUNT = [string]$settings.Count
        GIT_AUTHOR_NAME = 'MyGitPuller Benchmark'
        GIT_AUTHOR_EMAIL = 'benchmark@example.invalid'
        GIT_COMMITTER_NAME = 'MyGitPuller Benchmark'
        GIT_COMMITTER_EMAIL = 'benchmark@example.invalid'
        TZ = 'UTC'
    }

    foreach ($variableName in $script:GitVariablesToRemove) {
        if (-not $environment.ContainsKey($variableName)) {
            $environment[$variableName] = $null
        }
    }

    $index = 0
    foreach ($entry in $settings.GetEnumerator()) {
        $environment["GIT_CONFIG_KEY_$index"] = $entry.Key
        $environment["GIT_CONFIG_VALUE_$index"] = $entry.Value
        $index++
    }
    return $environment
}

function Test-HostileInheritedGitEnvironmentIsolation {
    $selfTestRoot = Join-Path $script:RunRoot 'hostile-env-self-test'
    $hostileTrace = Join-Path $selfTestRoot 'inherited-trace-must-not-exist.jsonl'
    $hostile = @{
        GIT_DIR = 'Z:\definitely-missing\forced.git'
        GIT_WORK_TREE = 'Z:\definitely-missing\worktree'
        GIT_INDEX_FILE = 'Z:\definitely-missing\index'
        GIT_CONFIG_PARAMETERS = "'hostile.fixture=true'"
        GIT_SSH_COMMAND = 'definitely-not-a-real-ssh-command'
        MYGITPULLER_COMMAND_TRACE_PATH = $hostileTrace
    }
    $saved = @{}
    foreach ($key in $hostile.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $hostile[$key], 'Process')
    }

    try {
        New-Item -ItemType Directory -Path $selfTestRoot -Force | Out-Null
        $environment = New-IsolatedGitEnvironment $selfTestRoot
        foreach ($key in $hostile.Keys) {
            Assert-BenchmarkCondition ($environment.ContainsKey($key) -and $null -eq $environment[$key]) "Isolated environment did not explicitly remove inherited $key."
        }
        $repository = Join-Path $selfTestRoot 'repo'
        New-Item -ItemType Directory -Path $repository | Out-Null
        Invoke-FixtureGit $repository @('init') $environment | Out-Null
        $gitDirectory = Invoke-FixtureGit $repository @('rev-parse', '--absolute-git-dir') $environment
        Assert-BenchmarkCondition ($gitDirectory -notmatch 'definitely-missing') 'A hostile inherited repository environment variable reached the Git child.'
        Assert-BenchmarkCondition (-not (Test-Path -LiteralPath $hostileTrace)) 'An inactive inherited command trace path was written.'
        $script:HostileEnvironmentSelfTestPassed = $true
    }
    finally {
        foreach ($key in $hostile.Keys) {
            Set-ProcessEnvironmentVariable $key $saved[$key]
        }
        if (Test-Path -LiteralPath $selfTestRoot) { Remove-SafeBenchmarkChild $selfTestRoot }
    }
}

function Add-FixedGitDate {
    param([hashtable]$Environment, [int]$Ordinal)
    $copy = @{}
    foreach ($key in $Environment.Keys) { $copy[$key] = $Environment[$key] }
    $timestamp = [DateTimeOffset]::Parse('2020-01-02T03:04:05Z').AddSeconds($Ordinal)
    $formatted = $timestamp.ToString('yyyy-MM-ddTHH:mm:ssZ')
    $copy['GIT_AUTHOR_DATE'] = $formatted
    $copy['GIT_COMMITTER_DATE'] = $formatted
    return $copy
}

function Invoke-FixtureGit {
    param(
        [Parameter(Mandatory = $true)][string]$WorkingDirectory,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][hashtable]$Environment,
        [int]$CommitOrdinal = -1
    )

    $effective = if ($CommitOrdinal -ge 0) { Add-FixedGitDate $Environment $CommitOrdinal } else { $Environment }
    return Invoke-NativeChecked 'git' $Arguments $WorkingDirectory $effective
}

function ConvertTo-FileUrl {
    param([Parameter(Mandatory = $true)][string]$Path)
    return (New-Object System.Uri([System.IO.Path]::GetFullPath($Path))).AbsoluteUri
}

function Get-BenchmarkRelativePath {
    param([string]$BasePath, [string]$TargetPath)
    $baseFull = [System.IO.Path]::GetFullPath($BasePath).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $targetFull = [System.IO.Path]::GetFullPath($TargetPath)
    $baseUri = New-Object System.Uri($baseFull)
    $targetUri = New-Object System.Uri($targetFull)
    return [System.Uri]::UnescapeDataString($baseUri.MakeRelativeUri($targetUri).ToString()).Replace('/', [System.IO.Path]::DirectorySeparatorChar)
}

function New-Cell {
    param(
        [string]$Tier,
        [string]$Id,
        [int]$Repos,
        [int]$Branches,
        [int]$WorkerCount,
        [int]$Warmups,
        [int]$Measures,
        [bool]$Paired
    )

    return [pscustomobject]@{
        Key = "$Tier-$Id-r$Repos-b$Branches-w$WorkerCount"
        Tier = $Tier
        Scenario = $Id
        RepositoryCount = $Repos
        BranchCount = $Branches
        Workers = $WorkerCount
        Warmups = $Warmups
        Measures = $Measures
        Paired = $Paired
    }
}

function Get-ScenarioDefaults {
    param([string]$Id)
    switch ($Id) {
        'S0' { return @(0, 0) }
        'S1' { return @(32, 1) }
        'S2' { return @(3, 1) }
        'U0' { return @(64, 1) }
        'U1' { return @(8, 1) }
        'U2' { return @(8, 100) }
        'U3' { return @(8, 16) }
        'U4' { return @(5, 1) }
        'U5' { return @(1, 2) }
        'U6' { return @(1, 2) }
        'U8' { return @(1, 2) }
        'F0' { return @(1, 1) }
        'F1' { return @(1, 1) }
        'F2' { return @(2, 1) }
        default { throw "Unknown scenario: $Id" }
    }
}

function Resolve-BenchmarkCells {
    $cells = New-Object System.Collections.Generic.List[object]
    $individualIds = @('S0', 'S1', 'S2', 'U0', 'U1', 'U2', 'U3', 'U4', 'U5', 'U6', 'U8', 'F0', 'F1', 'F2')

    # Calibration is deliberately first and uses the baseline binary twice. No candidate
    # process may start until baseline-versus-baseline noise has been measured.
    if ($Scenario -contains 'Release' -or $Scenario -contains 'Calibration') {
        $cells.Add((New-Cell 'calibration' 'U0' 64 1 8 2 10 $true))
        $cells.Add((New-Cell 'calibration' 'U2' 8 100 8 2 10 $true))
    }

    if ($Scenario -contains 'Release' -or $Scenario -contains 'Correctness') {
        foreach ($id in $individualIds) {
            $defaults = Get-ScenarioDefaults $id
            $cells.Add((New-Cell 'correctness' $id $defaults[0] $defaults[1] $Workers 0 1 $false))
        }
    }

    if ($Scenario -contains 'Release' -or $Scenario -contains 'Median') {
        $median = @()
        $median += New-Cell 'median' 'U0' 64 1 8 2 10 $true
        foreach ($branches in @(1, 10, 50, 100)) { $median += New-Cell 'median' 'U2' 8 $branches 8 2 10 $true }
        foreach ($repos in @(1, 8, 32, 64)) { $median += New-Cell 'median' 'U1' $repos 1 8 2 10 $true }
        foreach ($worker in @(1, 2, 4, 6, 8, 12, 16)) { $median += New-Cell 'median' 'U2' 8 100 $worker 2 10 $true }
        $seen = @{}
        foreach ($cell in $median) {
            $identity = "$($cell.Scenario)|$($cell.RepositoryCount)|$($cell.BranchCount)|$($cell.Workers)"
            if (-not $seen.ContainsKey($identity)) {
                $seen[$identity] = $true
                $cells.Add($cell)
            }
        }
    }

    if ($Scenario -contains 'Release' -or $Scenario -contains 'Tail') {
        $cells.Add((New-Cell 'tail' 'U0' 64 1 8 2 $TailIterations $true))
        $cells.Add((New-Cell 'tail' 'U2' 8 100 8 2 $TailIterations $true))
    }

    foreach ($id in $individualIds) {
        if ($Scenario -contains $id) {
            $defaults = Get-ScenarioDefaults $id
            $repos = if ($RepositoryCount -gt 0) { $RepositoryCount } else { $defaults[0] }
            $branches = if ($BranchCount -gt 0) { $BranchCount } else { $defaults[1] }
            $cells.Add((New-Cell 'custom' $id $repos $branches $Workers $WarmupIterations $MeasureIterations ($Executable.Count -gt 1)))
        }
    }

    $deduplicated = New-Object System.Collections.Generic.List[object]
    $keys = @{}
    foreach ($cell in $cells) {
        if (-not $keys.ContainsKey($cell.Key)) {
            $keys[$cell.Key] = $true
            $deduplicated.Add($cell)
        }
    }
    return $deduplicated.ToArray()
}

function Get-ExecutionSlotCount {
    param([object]$Cell)
    if ($Cell.Paired) { return 2 }
    return $Executable.Count
}

function Show-ResolvedPlan {
    param([object[]]$Cells)

    $total = 0
    Write-Host 'Resolved benchmark cells:'
    foreach ($cell in $Cells) {
        $slots = Get-ExecutionSlotCount $cell
        $runs = ($cell.Warmups + $cell.Measures) * $slots
        $total += $runs
        $binaryPlan = if ($cell.Tier -eq 'calibration') { 'baseline-vs-baseline' } elseif ($cell.Paired) { 'baseline-vs-candidate' } else { 'per-binary' }
        Write-Host ("  {0,-12} {1,-2} repos={2,3} branches={3,3} workers={4,2} warmups={5,2} measures={6,2} slots={7} runs={8} binaries={9}" -f $cell.Tier, $cell.Scenario, $cell.RepositoryCount, $cell.BranchCount, $cell.Workers, $cell.Warmups, $cell.Measures, $slots, $runs, $binaryPlan)
    }

    $budgetSeconds = [int64]$total * [int64]$ProcessTimeoutSeconds
    Write-Host "Maximum CLI process-run count: $total"
    Write-Host ("Estimated process-timeout budget: {0:N0}s ({1:N2}h); fixture setup and oracle time are excluded." -f $budgetSeconds, ($budgetSeconds / 3600.0))
    return $total
}

function Set-FixtureBranches {
    param([string]$Directory, [string[]]$Branches, [string]$Commit, [hashtable]$Environment)
    if ($Branches.Count -eq 0) { return }
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
    $start.Arguments = 'update-ref --stdin'
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.CreateNoWindow = $true
    foreach ($key in $Environment.Keys) {
        if ($null -eq $Environment[$key]) { $start.EnvironmentVariables.Remove($key) }
        else { $start.EnvironmentVariables[$key] = $Environment[$key] }
    }
    $proc = [Diagnostics.Process]::Start($start)
    try {
        foreach ($branch in $Branches) {
            $proc.StandardInput.Write("create refs/heads/$branch $Commit`n")
        }
        $proc.StandardInput.Close()
        $proc.WaitForExit()
        if ($proc.ExitCode) { throw "Could not create benchmark fixture refs ($($proc.ExitCode))" }
    } finally { $proc.Dispose() }
}

function New-RepositoryFixture {
    param(
        [object]$Fixture,
        [string]$Name,
        [int]$Branches = 1,
        [bool]$CreateLocalBranches = $true,
        [bool]$RemoteAhead = $false,
        [string]$Category = 'repos',
        [string]$SeparateGitDirectory = ''
    )

    $remote = Join-Path $Fixture.Remotes "$Name.git"
    $seed = Join-Path $Fixture.Seeds $Name
    $repoDirectory = Join-Path (Join-Path $Fixture.ScanRoot $Category) $Name
    New-Item -ItemType Directory -Path (Split-Path -Parent $repoDirectory) -Force | Out-Null
    Invoke-FixtureGit $Fixture.Root @('init', '--bare', $remote) $Fixture.Environment | Out-Null
    $url = ConvertTo-FileUrl $remote
    Invoke-FixtureGit $Fixture.Root @('clone', '--no-local', $url, $seed) $Fixture.Environment | Out-Null
    Invoke-FixtureGit $seed @('checkout', '-b', 'main') $Fixture.Environment | Out-Null
    Write-Utf8NoBom (Join-Path $seed 'main.txt') "fixture:$Name`nversion:0`n"
    Invoke-FixtureGit $seed @('add', 'main.txt') $Fixture.Environment | Out-Null
    Invoke-FixtureGit $seed @('commit', '-m', 'deterministic initial commit') $Fixture.Environment (1000 + $Fixture.CommitOrdinal) | Out-Null
    $Fixture.CommitOrdinal++
    Invoke-FixtureGit $seed @('push', '-u', 'origin', 'main') $Fixture.Environment | Out-Null
    Invoke-FixtureGit $remote @('symbolic-ref', 'HEAD', 'refs/heads/main') $Fixture.Environment | Out-Null
    $mainSha = (Invoke-FixtureGit $seed @('rev-parse', 'HEAD') $Fixture.Environment).Trim()

    $branchNames = @(for ($i = 1; $i -lt $Branches; $i++) { 'bench/{0:D4}' -f $i })
    Set-FixtureBranches $remote $branchNames $mainSha $Fixture.Environment

    $cloneArgs = @('clone', '--no-local', '--branch', 'main')
    if ($SeparateGitDirectory) { $cloneArgs += @('--separate-git-dir', $SeparateGitDirectory) }
    Invoke-FixtureGit $Fixture.Root ($cloneArgs + @($url, $repoDirectory)) $Fixture.Environment | Out-Null
    if ($CreateLocalBranches -and $branchNames.Count) {
        Set-FixtureBranches $repoDirectory $branchNames $mainSha $Fixture.Environment
        $tracking = foreach ($branch in $branchNames) {
            "[branch `"$branch`"]`n`tremote = origin`n`tmerge = refs/heads/$branch`n"
        }
        $admin = if ($SeparateGitDirectory) { $SeparateGitDirectory } else { Join-Path $repoDirectory '.git' }
        [IO.File]::AppendAllText((Join-Path $admin 'config'), ($tracking -join ''), [Text.UTF8Encoding]::new($false))
    }

    if ($RemoteAhead) {
        Write-Utf8NoBom (Join-Path $seed 'main.txt') "fixture:$Name`nversion:1`n"
        Invoke-FixtureGit $seed @('add', 'main.txt') $Fixture.Environment | Out-Null
        Invoke-FixtureGit $seed @('commit', '-m', 'deterministic remote update') $Fixture.Environment (1000 + $Fixture.CommitOrdinal) | Out-Null
        $Fixture.CommitOrdinal++
        Invoke-FixtureGit $seed @('push', 'origin', 'main') $Fixture.Environment | Out-Null
    }

    $Fixture.RepoPaths.Add($repoDirectory)
    return [pscustomobject]@{ Name = $Name; Remote = $remote; Seed = $seed; Repository = $repoDirectory; Url = $url }
}

function New-FixtureContext {
    param([object]$Cell, [string]$Root)

    New-Item -ItemType Directory -Path $Root -Force | Out-Null
    $scanRoot = Join-Path $Root 'scan'
    $remotes = Join-Path $Root 'remotes'
    $seeds = Join-Path $Root 'seeds'
    New-Item -ItemType Directory -Path $scanRoot, $remotes, $seeds -Force | Out-Null
    return [pscustomobject]@{
        Root = $Root
        ScanRoot = $scanRoot
        Remotes = $remotes
        Seeds = $seeds
        Environment = New-IsolatedGitEnvironment $Root
        RepoPaths = New-Object System.Collections.Generic.List[string]
        CommitOrdinal = 1
        Scenario = $Cell.Scenario
        ExpectedInventoryCount = 0
        ExpectedExit = 0
        HelperPidDirectory = $null
        FixtureNotes = New-Object System.Collections.Generic.List[string]
    }
}

function New-ScannerFixture {
    param([object]$Fixture, [object]$Cell)

    switch ($Cell.Scenario) {
        'S0' {
            for ($outer = 0; $outer -lt 100; $outer++) {
                $parent = Join-Path $Fixture.ScanRoot ('tree-{0:D3}' -f $outer)
                New-Item -ItemType Directory -Path $parent -Force | Out-Null
                for ($inner = 0; $inner -lt 100; $inner++) {
                    New-Item -ItemType Directory -Path (Join-Path $parent ('leaf-{0:D3}' -f $inner)) | Out-Null
                }
            }
            $Fixture.ExpectedInventoryCount = 0
        }
        'S1' {
            for ($index = 0; $index -lt $Cell.RepositoryCount; $index++) {
                New-RepositoryFixture $Fixture ('repo-{0:D4}' -f $index) 1 $true $false ('category-{0:D2}' -f ($index % 8)) | Out-Null
            }
            $Fixture.ExpectedInventoryCount = $Cell.RepositoryCount
        }
        'S2' {
            # A repository at the scan root is intentionally not returned by the current scanner.
            Invoke-FixtureGit $Fixture.ScanRoot @('init') $Fixture.Environment | Out-Null

            $normal = New-RepositoryFixture $Fixture 'normal' 1 $true $false 'category-a'
            $externalGitDirectory = Join-Path $Fixture.Root 'separate-git-dirs\separate-git-dir.git'
            New-Item -ItemType Directory -Path (Split-Path -Parent $externalGitDirectory) -Force | Out-Null
            New-RepositoryFixture $Fixture 'separate-git-dir' 1 $true $false 'category-b' -SeparateGitDirectory $externalGitDirectory | Out-Null

            # Create a real linked worktree whose administrative directory is outside the scan root.
            $worktreeSource = New-RepositoryFixture $Fixture 'worktree-source' 1 $true $false 'temporary'
            [void]$Fixture.RepoPaths.Remove($worktreeSource.Repository)
            Remove-Item -LiteralPath $worktreeSource.Repository -Recurse -Force
            $worktreeSha = (Invoke-FixtureGit $worktreeSource.Seed @('rev-parse', 'main') $Fixture.Environment).Trim()
            Invoke-FixtureGit $worktreeSource.Remote @('update-ref', 'refs/heads/worktree-fixture', $worktreeSha) $Fixture.Environment | Out-Null
            Invoke-FixtureGit $worktreeSource.Seed @('fetch', 'origin') $Fixture.Environment | Out-Null
            Invoke-FixtureGit $worktreeSource.Seed @('checkout', '--detach', 'main') $Fixture.Environment | Out-Null
            $actualWorktree = Join-Path $Fixture.ScanRoot 'category-c\actual-worktree'
            New-Item -ItemType Directory -Path (Split-Path -Parent $actualWorktree) -Force | Out-Null
            Invoke-FixtureGit $worktreeSource.Seed @('worktree', 'add', '-b', 'actual-worktree', $actualWorktree, 'origin/worktree-fixture') $Fixture.Environment | Out-Null
            $Fixture.RepoPaths.Add($actualWorktree)

            # This repository is discoverable by shape but must be removed by the config-driven policy.
            $configuredExclusion = New-RepositoryFixture $Fixture 'config-excluded' 1 $true $false 'excluded-by-config'
            [void]$Fixture.RepoPaths.Remove($configuredExclusion.Repository)
            $configPath = Join-Path $Fixture.ScanRoot '.mygitpuller\config.json'
            Write-Utf8NoBom $configPath (([ordered]@{
                libraryRoot = $Fixture.ScanRoot
                excludedPaths = @('excluded-by-config')
            } | ConvertTo-Json -Depth 5))

            $ignored = New-RepositoryFixture $Fixture 'ignored-repo' 1 $true $false 'node_modules'
            [void]$Fixture.RepoPaths.Remove($ignored.Repository)

            $junctionTarget = New-RepositoryFixture $Fixture 'junction-target' 1 $true $false 'temporary'
            [void]$Fixture.RepoPaths.Remove($junctionTarget.Repository)
            $outsideTarget = Join-Path $Fixture.Root 'outside-junction-target'
            Move-Item -LiteralPath $junctionTarget.Repository -Destination $outsideTarget
            $junction = Join-Path $Fixture.ScanRoot 'junction-repo'
            New-Item -ItemType Junction -Path $junction -Target $outsideTarget | Out-Null

            $Fixture.ExpectedInventoryCount = 3
            $Fixture.FixtureNotes.Add("Root repository, fixed ignored directory, config exclusion, and junction excluded; separate git-dir and actual linked worktree included.")
            $null = $normal
        }
    }
}

function New-RecursiveSubmoduleFixture {
    param([object]$Fixture)

    $leaf = New-RepositoryFixture $Fixture 'sub-leaf' 1 $true $false 'temporary'
    [void]$Fixture.RepoPaths.Remove($leaf.Repository)
    Remove-Item -LiteralPath $leaf.Repository -Recurse -Force

    $middle = New-RepositoryFixture $Fixture 'sub-middle' 1 $true $false 'temporary'
    [void]$Fixture.RepoPaths.Remove($middle.Repository)
    Remove-Item -LiteralPath $middle.Repository -Recurse -Force
    Invoke-FixtureGit $middle.Seed @('-c', 'protocol.file.allow=always', 'submodule', 'add', '../sub-leaf.git', 'deps/leaf') $Fixture.Environment | Out-Null
    Invoke-FixtureGit $middle.Seed @('add', '.gitmodules', 'deps/leaf') $Fixture.Environment | Out-Null
    Invoke-FixtureGit $middle.Seed @('commit', '-m', 'add nested leaf submodule') $Fixture.Environment (1000 + $Fixture.CommitOrdinal) | Out-Null
    $Fixture.CommitOrdinal++
    Invoke-FixtureGit $middle.Seed @('push', 'origin', 'main') $Fixture.Environment | Out-Null

    $top = New-RepositoryFixture $Fixture 'recursive-submodules' 1 $true $false 'repos'
    Invoke-FixtureGit $top.Seed @('-c', 'protocol.file.allow=always', 'submodule', 'add', '../sub-middle.git', 'deps/middle') $Fixture.Environment | Out-Null
    Invoke-FixtureGit $top.Seed @('add', '.gitmodules', 'deps/middle') $Fixture.Environment | Out-Null
    Invoke-FixtureGit $top.Seed @('commit', '-m', 'add middle submodule') $Fixture.Environment (1000 + $Fixture.CommitOrdinal) | Out-Null
    $Fixture.CommitOrdinal++
    Invoke-FixtureGit $top.Seed @('push', 'origin', 'main') $Fixture.Environment | Out-Null
    # The working clone remains at the pre-submodule commit. The timed refresh must advance and initialize both levels.
}

function New-UpdateFixture {
    param([object]$Fixture, [object]$Cell)

    switch ($Cell.Scenario) {
        'U0' {
            for ($index = 0; $index -lt $Cell.RepositoryCount; $index++) {
                New-RepositoryFixture $Fixture ('clean-{0:D4}' -f $index) 1 $true $false ('category-{0:D2}' -f ($index % 8)) | Out-Null
            }
        }
        'U1' {
            for ($index = 0; $index -lt $Cell.RepositoryCount; $index++) {
                New-RepositoryFixture $Fixture ('ahead-{0:D4}' -f $index) 1 $true $true ('category-{0:D2}' -f ($index % 8)) | Out-Null
            }
        }
        'U2' {
            for ($index = 0; $index -lt $Cell.RepositoryCount; $index++) {
                New-RepositoryFixture $Fixture ('branches-{0:D4}' -f $index) $Cell.BranchCount $true $false 'branch-heavy' | Out-Null
            }
        }
        'U3' {
            for ($index = 0; $index -lt $Cell.RepositoryCount; $index++) {
                New-RepositoryFixture $Fixture ('missing-{0:D4}' -f $index) $Cell.BranchCount $false $false 'missing-local' | Out-Null
            }
        }
        'U4' {
            $staged = New-RepositoryFixture $Fixture 'staged' 1 $true $false 'repair'
            Write-Utf8NoBom (Join-Path $staged.Repository 'main.txt') "staged local mutation`n"
            Invoke-FixtureGit $staged.Repository @('add', 'main.txt') $Fixture.Environment | Out-Null

            $dirty = New-RepositoryFixture $Fixture 'dirty' 1 $true $false 'repair'
            Write-Utf8NoBom (Join-Path $dirty.Repository 'main.txt') "dirty local mutation`n"

            $untracked = New-RepositoryFixture $Fixture 'untracked-ignored' 1 $true $false 'repair'
            Write-Utf8NoBom (Join-Path $untracked.Repository 'untracked.txt') "untracked`n"
            Write-Utf8NoBom (Join-Path $untracked.Repository '.git\info\exclude') "ignored.tmp`n"
            Write-Utf8NoBom (Join-Path $untracked.Repository 'ignored.tmp') "ignored`n"

            $diverged = New-RepositoryFixture $Fixture 'diverged' 1 $true $true 'repair'
            Write-Utf8NoBom (Join-Path $diverged.Repository 'local.txt') "local divergence`n"
            Invoke-FixtureGit $diverged.Repository @('add', 'local.txt') $Fixture.Environment | Out-Null
            Invoke-FixtureGit $diverged.Repository @('commit', '-m', 'deterministic local divergence') $Fixture.Environment (1000 + $Fixture.CommitOrdinal) | Out-Null
            $Fixture.CommitOrdinal++

            $localOnly = New-RepositoryFixture $Fixture 'local-only' 1 $true $false 'repair'
            Invoke-FixtureGit $localOnly.Repository @('checkout', '-b', 'local-only') $Fixture.Environment | Out-Null
            Write-Utf8NoBom (Join-Path $localOnly.Repository 'local-only.txt') "local only`n"
            Invoke-FixtureGit $localOnly.Repository @('add', 'local-only.txt') $Fixture.Environment | Out-Null
            Invoke-FixtureGit $localOnly.Repository @('commit', '-m', 'local-only branch') $Fixture.Environment (1000 + $Fixture.CommitOrdinal) | Out-Null
            $Fixture.CommitOrdinal++
            Invoke-FixtureGit $localOnly.Repository @('checkout', 'main') $Fixture.Environment | Out-Null
        }
        'U5' {
            $repo = New-RepositoryFixture $Fixture 'prune' 2 $true $false 'prune'
            $mainSha = (Invoke-FixtureGit $repo.Seed @('rev-parse', 'main') $Fixture.Environment).Trim()
            Invoke-FixtureGit $repo.Remote @('update-ref', 'refs/tags/delete-me', $mainSha) $Fixture.Environment | Out-Null
            Invoke-FixtureGit $repo.Repository @('fetch', '--tags', 'origin') $Fixture.Environment | Out-Null
            Invoke-FixtureGit $repo.Repository @('update-ref', 'refs/heads/deleted-branch', 'refs/remotes/origin/bench/0001') $Fixture.Environment | Out-Null
            Invoke-FixtureGit $repo.Remote @('update-ref', '-d', 'refs/heads/bench/0001') $Fixture.Environment | Out-Null
            Invoke-FixtureGit $repo.Remote @('update-ref', '-d', 'refs/tags/delete-me') $Fixture.Environment | Out-Null
        }
        'U6' {
            $repo = New-RepositoryFixture $Fixture 'multi-remote' 1 $true $false 'mapping'
            $secondaryRemote = Join-Path $Fixture.Remotes 'secondary.git'
            Invoke-FixtureGit $Fixture.Root @('init', '--bare', $secondaryRemote) $Fixture.Environment | Out-Null
            $secondaryUrl = ConvertTo-FileUrl $secondaryRemote
            Invoke-FixtureGit $repo.Seed @('remote', 'add', 'secondary-fixture', $secondaryUrl) $Fixture.Environment | Out-Null
            Invoke-FixtureGit $repo.Seed @('push', 'secondary-fixture', 'main:refs/heads/topic') $Fixture.Environment | Out-Null
            Invoke-FixtureGit $secondaryRemote @('symbolic-ref', 'HEAD', 'refs/heads/topic') $Fixture.Environment | Out-Null
            Invoke-FixtureGit $repo.Repository @('remote', 'add', 'secondary', $secondaryUrl) $Fixture.Environment | Out-Null
            Invoke-FixtureGit $repo.Repository @('fetch', 'secondary') $Fixture.Environment | Out-Null
        }
        'U8' { New-RecursiveSubmoduleFixture $Fixture }
    }
    $Fixture.ExpectedInventoryCount = $Fixture.RepoPaths.Count
}

function New-FailureFixture {
    param([object]$Fixture, [object]$Cell)

    switch ($Cell.Scenario) {
        'F0' {
            $repo = New-RepositoryFixture $Fixture 'missing-remote' 1 $true $false 'failures'
            $missing = ConvertTo-FileUrl (Join-Path $Fixture.Root 'does-not-exist.git')
            Invoke-FixtureGit $repo.Repository @('remote', 'set-url', 'origin', $missing) $Fixture.Environment | Out-Null
            $Fixture.ExpectedExit = 1
        }
        'F1' {
            $repo = New-RepositoryFixture $Fixture 'timeout' 1 $true $false 'failures'
            $secretUrl = "bench::https://bench-user:$($script:FixtureSentinel)@bench.invalid/repository?access_token=$($script:FixtureSentinel)"
            Invoke-FixtureGit $repo.Repository @('remote', 'set-url', 'origin', $secretUrl) $Fixture.Environment | Out-Null
            $Fixture.HelperPidDirectory = Join-Path $Fixture.Root 'remote-helper-pids'
            $Fixture.ExpectedExit = 1
        }
        'F2' {
            $fresh = New-RepositoryFixture $Fixture 'fresh-lock' 1 $true $false 'locks'
            $stale = New-RepositoryFixture $Fixture 'stale-lock' 1 $true $false 'locks'
            Write-Utf8NoBom (Join-Path $fresh.Repository '.git\index.lock') 'fresh lock'
            Write-Utf8NoBom (Join-Path $stale.Repository '.git\index.lock') 'stale lock'
            (Get-Item -LiteralPath (Join-Path $stale.Repository '.git\index.lock')).LastWriteTimeUtc = [DateTime]::UtcNow.AddHours(-1)
            $Fixture.ExpectedExit = 0
        }
    }
    $Fixture.ExpectedInventoryCount = $Fixture.RepoPaths.Count
}

function New-ScenarioFixture {
    param([object]$Cell, [string]$Root)

    $fixture = New-FixtureContext $Cell $Root
    if ($Cell.Scenario.StartsWith('S', [StringComparison]::Ordinal)) {
        New-ScannerFixture $fixture $Cell
    }
    elseif ($Cell.Scenario.StartsWith('U', [StringComparison]::Ordinal)) {
        New-UpdateFixture $fixture $Cell
    }
    else {
        New-FailureFixture $fixture $Cell
    }
    return $fixture
}

function Invoke-GitOrMarker {
    param([string]$Repository, [string[]]$Arguments, [hashtable]$Environment)
    try {
        return (Invoke-FixtureGit $Repository $Arguments $Environment).Trim()
    }
    catch {
        return "<git-error:$($_.Exception.GetType().Name)>"
    }
}

function Get-RemoteSummary {
    param([object]$Fixture, [string]$Repository)

    $raw = Invoke-GitOrMarker $Repository @('remote', '-v') $Fixture.Environment
    $remotes = New-Object System.Collections.Generic.List[object]
    foreach ($line in ($raw -split "`r?`n")) {
        if ($line -notmatch '^([^\s]+)\s+(.+?)\s+\((fetch|push)\)$') { continue }
        if ($Matches[3] -ne 'fetch') { continue }
        $name = $Matches[1]
        $url = $Matches[2]
        $fixtureRootForward = $Fixture.Root.Replace('\', '/')
        $normalized = $url.Replace($Fixture.Root, '$FIXTURE_ROOT').Replace($fixtureRootForward, '$FIXTURE_ROOT').Replace('\', '/')
        $hostName = 'local-file'
        try {
            $uri = New-Object System.Uri($url)
            if (-not [string]::IsNullOrWhiteSpace($uri.Host)) { $hostName = $uri.Host }
        }
        catch {
            if ($url -match 'https?://(?:[^@/]+@)?([^/:?]+)') { $hostName = $Matches[1] }
            elseif ($url -match '^([^:]+)::') { $hostName = "$($Matches[1])-helper" }
        }
        $remotes.Add([ordered]@{
            Name = $name
            Host = $hostName
            StableSaltedUrlId = ConvertTo-Sha256 ("$($script:RunSalt)|$normalized")
        })
    }
    return @($remotes | Sort-Object Name)
}

function Get-RepositoryPrecondition {
    param([object]$Fixture, [string]$Repository)

    $relative = (Get-BenchmarkRelativePath $Fixture.ScanRoot $Repository).Replace('\', '/')
    $refs = @((Invoke-GitOrMarker $Repository @('for-each-ref', '--format=%(refname)=%(objectname)') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object)
    $status = @((Invoke-GitOrMarker $Repository @('status', '--porcelain=v1', '--ignored', '--untracked-files=all') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object)
    $head = Invoke-GitOrMarker $Repository @('symbolic-ref', '-q', 'HEAD') $Fixture.Environment
    $upstream = Invoke-GitOrMarker $Repository @('rev-parse', '--symbolic-full-name', '@{upstream}') $Fixture.Environment
    $submodules = @(Get-SubmoduleStatus $Fixture $Repository)

    $locks = New-Object System.Collections.Generic.List[object]
    $gitDirectoryRaw = Invoke-GitOrMarker $Repository @('rev-parse', '--absolute-git-dir') $Fixture.Environment
    if (-not $gitDirectoryRaw.StartsWith('<git-error:', [StringComparison]::Ordinal)) {
        foreach ($lock in @(Get-ChildItem -LiteralPath $gitDirectoryRaw -Filter '*.lock' -File -Recurse -ErrorAction SilentlyContinue)) {
            $locks.Add([ordered]@{
                Path = (Get-BenchmarkRelativePath $gitDirectoryRaw $lock.FullName).Replace('\', '/')
                AgeClass = if ($lock.LastWriteTimeUtc -lt [DateTime]::UtcNow.AddMinutes(-10)) { 'stale' } else { 'fresh' }
                ContentHash = Get-FileSha256 $lock.FullName
            })
        }
    }

    return [ordered]@{
        Path = $relative
        Head = $head
        Upstream = $upstream
        Refs = $refs
        Status = $status
        Submodules = $submodules
        Locks = @($locks | Sort-Object Path)
        Remotes = Get-RemoteSummary $Fixture $Repository
    }
}

function Get-FixturePrecondition {
    param([object]$Fixture, [object]$Cell)

    $repositories = New-Object System.Collections.Generic.List[object]
    foreach ($repository in @($Fixture.RepoPaths | Sort-Object)) {
        $repositories.Add((Get-RepositoryPrecondition $Fixture $repository))
    }

    $remoteRefs = New-Object System.Collections.Generic.List[object]
    foreach ($remote in @(Get-ChildItem -LiteralPath $Fixture.Remotes -Directory -Filter '*.git' | Sort-Object Name)) {
        $refs = @((Invoke-GitOrMarker $remote.FullName @('for-each-ref', '--format=%(refname)=%(objectname)') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object)
        $remoteRefs.Add([ordered]@{ Name = $remote.Name; Refs = $refs })
    }

    $directoryCount = @(Get-ChildItem -LiteralPath $Fixture.ScanRoot -Directory -Recurse -Force -ErrorAction SilentlyContinue).Count
    $generationId = ConvertTo-Sha256 ("schema=1|seed=$RandomSeed|scenario=$($Cell.Scenario)|repos=$($Cell.RepositoryCount)|branches=$($Cell.BranchCount)")
    $manifest = [ordered]@{
        SchemaVersion = 1
        FixtureGenerationId = $generationId
        RandomSeed = $RandomSeed
        Scenario = $Cell.Scenario
        RepositoryCount = $Cell.RepositoryCount
        BranchCount = $Cell.BranchCount
        ExpectedInventoryCount = $Fixture.ExpectedInventoryCount
        DirectoryCount = $directoryCount
        Repositories = $repositories.ToArray()
        RemoteRefs = $remoteRefs.ToArray()
    }
    $canonical = $manifest | ConvertTo-Json -Depth 20 -Compress
    return [pscustomobject]@{
        FixtureGenerationId = $generationId
        PreconditionHash = ConvertTo-Sha256 $canonical
        Manifest = $manifest
    }
}

function Protect-BenchmarkText {
    param([AllowEmptyString()][string]$Text, [string]$FixtureRoot = '')

    if ($null -eq $Text) { return '' }
    $protected = $Text.Replace($script:FixtureSentinel, '[REDACTED_SENTINEL]')
    if (-not [string]::IsNullOrWhiteSpace($FixtureRoot)) {
        $protected = $protected.Replace($FixtureRoot, '$FIXTURE_ROOT')
        $protected = $protected.Replace($FixtureRoot.Replace('\', '/'), '$FIXTURE_ROOT')
    }
    $protected = [regex]::Replace($protected, '(?i)(https?://)([^/@\s:]+):([^@\s]+)@', '$1[REDACTED_USERINFO]@')
    $protected = [regex]::Replace($protected, '(?i)([?&](?:access[_-]?token|auth|key|password|secret|signature|sig|token)=)[^&\s"'']+', '$1[REDACTED]')
    $protected = [regex]::Replace($protected, '(?im)^(authorization\s*[:=]\s*)(.+)$', '$1[REDACTED]')
    $protected = [regex]::Replace($protected, '(?im)^((?:password|passwd|credential|client_secret|private_key)\s*=\s*)(.+)$', '$1[REDACTED]')
    $protected = [regex]::Replace($protected, '(?i)\b(?:ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,})\b', '[REDACTED_TOKEN]')
    return $protected
}

function Write-SanitizedText {
    param([string]$Path, [AllowEmptyString()][string]$Text, [string]$FixtureRoot = '')
    Write-Utf8NoBom $Path (Protect-BenchmarkText $Text $FixtureRoot)
}

function Write-SanitizedJson {
    param([string]$Path, [object]$Value, [string]$FixtureRoot = '')
    $json = $Value | ConvertTo-Json -Depth 30
    Write-SanitizedText $Path $json $FixtureRoot
}

function Assert-NoSentinelArtifact {
    param([Parameter(Mandatory = $true)][string]$Root)

    foreach ($file in @(Get-ChildItem -LiteralPath $Root -File -Recurse -ErrorAction SilentlyContinue)) {
        $text = [System.IO.File]::ReadAllText($file.FullName)
        if ($text.Contains($script:FixtureSentinel)) {
            throw "Persisted artifact contains the sentinel secret: $($file.FullName)"
        }
    }
}

function Get-ReportRepositoryElapsed {
    param([string]$ReportText, [string]$ScanRoot)

    $results = @{}
    $currentIdentity = $null
    foreach ($line in ($ReportText -split "`r?`n")) {
        if ($line -match '^- Repository Path:\s+`([^`]+)`\s*$') {
            $fullPath = [System.IO.Path]::GetFullPath($Matches[1]).TrimEnd('\', '/')
            $currentIdentity = (Get-BenchmarkRelativePath $ScanRoot $fullPath).Replace('\', '/')
            continue
        }
        if ($null -ne $currentIdentity -and $line -match '^- Total Elapsed:\s+([0-9.]+)s') {
            if ($results.ContainsKey($currentIdentity)) {
                throw "Duplicate repository timing identity in report: $currentIdentity"
            }
            $results[$currentIdentity] = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture) * 1000.0
            $currentIdentity = $null
        }
    }
    return $results
}

function Get-ReportRepositoryPaths {
    param([string]$ReportText)

    $paths = New-Object System.Collections.Generic.List[string]
    foreach ($match in [regex]::Matches($ReportText, '(?m)^- Repository Path:\s+`([^`]+)`\s*$')) {
        try {
            $normalized = [System.IO.Path]::GetFullPath($match.Groups[1].Value).TrimEnd('\', '/')
            $paths.Add($normalized)
        }
        catch {
            $paths.Add($match.Groups[1].Value.Trim())
        }
    }
    return @($paths | Sort-Object -Unique)
}

function Get-ReportCommandSummary {
    param([string]$ReportText)

    $categories = @{}
    $operationCount = 0
    foreach ($match in [regex]::Matches($ReportText, '(?m)^\s*-\s+\d\d:\d\d:\d\d\s+\|\s+`([^`]+)`\s+\|')) {
        $operationCount++
        $command = $match.Groups[1].Value
        $category = if ($command -match '\bfetch\b') { 'fetch' }
            elseif ($command -match '\bfor-each-ref\b|\brev-parse\b|\bsymbolic-ref\b') { 'ref-read' }
            elseif ($command -match '\bupdate-ref\b|\bbranch\s+--set-upstream') { 'ref-write' }
            elseif ($command -match '\bsubmodule\b') { 'submodule' }
            elseif ($command -match '\bstatus\b') { 'status' }
            elseif ($command -match '\bcheckout\b|\breset\b|\bclean\b') { 'worktree' }
            elseif ($command -match '\blog\b') { 'log' }
            elseif ($command -match '\bremote\b') { 'remote' }
            else { 'other' }
        if (-not $categories.ContainsKey($category)) { $categories[$category] = 0 }
        $categories[$category]++
    }
    return [ordered]@{
        SchemaVersion = 1
        MetricScope = 'verbose-report-fallback'
        ReportOperationCount = $operationCount
        Categories = $categories
        IsExactAppGitInvocationCount = $false
    }
}

function Get-ObjectPropertyValue {
    param([AllowNull()][object]$Object, [string]$Name, [AllowNull()][object]$Default = $null)

    if ($null -eq $Object) { return $Default }
    if ($Object -is [System.Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $Default
    }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $Default }
    return $property.Value
}

function Get-NormalizedRepositoryIdentity {
    param([string]$ScanRoot, [string]$Repository)

    try {
        $root = [System.IO.Path]::GetFullPath($ScanRoot).TrimEnd('\', '/')
        $path = [System.IO.Path]::GetFullPath($Repository).TrimEnd('\', '/')
        $prefix = $root + [System.IO.Path]::DirectorySeparatorChar
        if ($path.Equals($root, [StringComparison]::OrdinalIgnoreCase)) { return '.' }
        if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return '<outside-scan-root>' }
        return (Get-BenchmarkRelativePath $root $path).Replace('\', '/')
    }
    catch {
        return '<invalid-repository-path>'
    }
}

function Get-ReportInteger {
    param([string]$ReportText, [string]$Label)

    $match = [regex]::Match($ReportText, "(?m)^- $([regex]::Escape($Label)):\s+(\d+)\s*$")
    if (-not $match.Success) { return $null }
    return [int]$match.Groups[1].Value
}

function Get-DiagnosticContract {
    param([bool]$Failed, [string]$Body)

    $category = 'None'
    $severity = 'Info'
    if ($Failed) {
        $severity = 'Error'
        if ($Body -match '(?i)(active lock|another git process|index\.lock|unable to create .*\.lock)') { $category = 'LockExistsRecent' }
        elseif ($Body -match '(?i)(authentication failed|permission denied \(publickey\)|could not read username|access token|http basic: access denied)') { $category = 'AuthenticationFailure' }
        elseif ($Body -match '(?i)(timed out|timeout)') { $category = 'NetworkTimeout' }
        elseif ($Body -match '(?i)(submodule .*failed|failed to clone.*submodule|submodule update failed|submodule fetch failed)') { $category = 'SubmoduleFailure' }
        elseif ($Body -match '(?i)(repository .*not found|does not appear to be a git repository|could not read from remote repository|remote repository .*not found|access (?:is )?denied)') { $category = 'RemoteNotFoundOrNoAccess' }
        elseif ($Body -match '(?i)(destination path .*already exists|clone destination|path conflict)') { $category = 'ClonePathConflict' }
        elseif ($Body -match '(?i)(stale .*lock.*removed|removed (?:stale )?git lock file|removed stale .*lock)') {
            $category = 'StaleLockRemoved'
            $severity = 'Warning'
        }
        else { $category = 'UnknownGitFailure' }
    }
    elseif ($Body -match '(?i)(stale .*lock.*removed|removed (?:stale )?git lock file|removed stale .*lock)') {
        $category = 'StaleLockRemoved'
        $severity = 'Warning'
    }
    elseif ($Body -match '(?i)(git clean failed|submodule sync failed|submodule fetch failed|uninitialized submodule|warning:)') {
        $category = 'RepositoryWarning'
        $severity = 'Warning'
    }

    return [ordered]@{ Category = $category; Severity = $severity }
}

function Get-ReportContract {
    param([object]$Fixture, [object]$Execution, [string]$ReportText, [int]$ReportFileCount)

    $nameToIdentity = @{}
    $currentName = $null
    foreach ($line in ($ReportText -split "`r?`n")) {
        if ($line -match '^####\s+(.+?)\s*$') {
            $currentName = $Matches[1]
            continue
        }
        if ($null -ne $currentName -and $line -match '^- Repository Path:\s+`([^`]+)`\s*$') {
            $nameToIdentity[$currentName] = Get-NormalizedRepositoryIdentity $Fixture.ScanRoot $Matches[1]
            $currentName = $null
        }
    }

    $repositoryResults = New-Object System.Collections.Generic.List[object]
    $resultPattern = '(?ms)^##\s+([\u2705\u274c])\s+(.+?)\r?\n(.*?)(?=^##\s+[\u2705\u274c]\s+|\z)'
    foreach ($match in [regex]::Matches($ReportText, $resultPattern)) {
        $name = $match.Groups[2].Value.Trim()
        $body = $match.Groups[3].Value
        $failed = $match.Groups[1].Value -eq [string][char]0x274c -or $body -match '(?m)^\*\*FAILED\*\*\s*$'
        $newCommitMatch = [regex]::Match($body, '(?m)^- New Commits:\s+(\d+)\s*$')
        $newCommitCount = if ($newCommitMatch.Success) { [int]$newCommitMatch.Groups[1].Value } else { 0 }
        $commits = New-Object System.Collections.Generic.List[string]
        foreach ($commitMatch in [regex]::Matches($body, '(?m)^([0-9a-fA-F]{7,64}\s+.+?)\s*$')) {
            $commits.Add($commitMatch.Groups[1].Value.Trim())
        }
        $diagnostic = Get-DiagnosticContract $failed $body
        $identity = if ($nameToIdentity.ContainsKey($name)) { $nameToIdentity[$name] } else { "name:$name" }
        $repositoryResults.Add([ordered]@{
            Identity = $identity
            Name = $name
            Failed = $failed
            NewCommitCount = $newCommitCount
            CommitEntries = @($commits | Sort-Object)
            DiagnosticCategory = $diagnostic.Category
            Severity = $diagnostic.Severity
        })
    }

    $contract = [ordered]@{
        SchemaVersion = 1
        ExitCode = [int]$Execution.ExitCode
        ReportPresent = -not [string]::IsNullOrWhiteSpace($ReportText)
        ReportFileCount = $ReportFileCount
        TotalRepositories = Get-ReportInteger $ReportText 'Total Repositories'
        SuccessfulRepositories = Get-ReportInteger $ReportText 'Successful Repositories'
        FailedRepositories = Get-ReportInteger $ReportText 'Failed Repositories'
        TotalNewCommits = Get-ReportInteger $ReportText 'Total New Commits'
        RepositoryResults = @($repositoryResults | Sort-Object { $_['Identity'] }, { $_['Name'] })
    }
    $canonical = $contract | ConvertTo-Json -Depth 20 -Compress
    return [pscustomobject]@{ Hash = ConvertTo-Sha256 $canonical; Manifest = $contract }
}

function Get-SubmoduleStatus {
    param([object]$Fixture, [string]$Repository, [string[]]$IndexEntries)
    # Plain timing fixtures have no gitlinks. Check the actual index even if .gitmodules is missing.
    if ($SnapshotTimingFixtures -and -not (Test-Path -LiteralPath (Join-Path $Repository '.gitmodules'))) {
        if (-not $PSBoundParameters.ContainsKey('IndexEntries')) {
            $IndexEntries = (Invoke-GitOrMarker $Repository @('ls-files','--stage') $Fixture.Environment) -split "`r?`n"
        }
        if (-not ($IndexEntries -match '^(160000 |<git-error:)')) { return }
    }
    (Invoke-GitOrMarker $Repository @('submodule','status','--recursive') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object
}

function Get-CanonicalRepositoryState {
    param([object]$Fixture, [string]$Repository)

    $identity = Get-NormalizedRepositoryIdentity $Fixture.ScanRoot $Repository
    $refs = @((Invoke-GitOrMarker $Repository @('for-each-ref', '--format=%(refname)=%(objectname)', 'refs/heads', 'refs/remotes', 'refs/tags') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object)
    $upstreams = @((Invoke-GitOrMarker $Repository @('for-each-ref', '--format=%(refname)|%(upstream)|%(upstream:track)', 'refs/heads') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object)
    $headSymbolicRef = Invoke-GitOrMarker $Repository @('symbolic-ref', '-q', 'HEAD') $Fixture.Environment
    $headSha = Invoke-GitOrMarker $Repository @('rev-parse', 'HEAD') $Fixture.Environment
    $headTree = Invoke-GitOrMarker $Repository @('rev-parse', 'HEAD^{tree}') $Fixture.Environment
    $indexEntries = @((Invoke-GitOrMarker $Repository @('ls-files', '--stage') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object)
    $indexTree = Invoke-GitOrMarker $Repository @('write-tree') $Fixture.Environment

    $trackedFiles = New-Object System.Collections.Generic.List[object]
    $trackedHashInputs = New-Object System.Collections.Generic.List[string]
    $trackedPaths = @((Invoke-GitOrMarker $Repository @('ls-files') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object -Unique)
    foreach ($trackedPath in $trackedPaths) {
        $platformPath = $trackedPath.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
        $fullPath = Join-Path $Repository $platformPath
        $kind = 'missing'
        $contentHash = ''
        $byteLength = 0L
        if (Test-Path -LiteralPath $fullPath -PathType Leaf) {
            $kind = 'file'
            $contentHash = Get-FileSha256 $fullPath
            $byteLength = (Get-Item -LiteralPath $fullPath).Length
        }
        elseif (Test-Path -LiteralPath $fullPath -PathType Container) {
            $kind = 'gitlink'
        }
        $trackedFiles.Add([ordered]@{ Path = $trackedPath.Replace('\', '/'); Kind = $kind; ByteLength = $byteLength; Sha256 = $contentHash })
        $trackedHashInputs.Add("$($trackedPath.Replace('\', '/'))|$kind|$byteLength|$contentHash")
    }

    $untracked = @((Invoke-GitOrMarker $Repository @('ls-files', '--others', '--exclude-standard') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object)
    $ignored = @((Invoke-GitOrMarker $Repository @('ls-files', '--others', '--ignored', '--exclude-standard') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ } | Sort-Object)
    $submoduleStatus = @(Get-SubmoduleStatus $Fixture $Repository $indexEntries)
    $submodules = New-Object System.Collections.Generic.List[object]
    foreach ($statusLine in $submoduleStatus) {
        $statusMatch = [regex]::Match($statusLine, '^\s*([-+U]?)([0-9a-fA-F]{40})\s+([^\s]+)(?:\s+\((.*?)\))?\s*$')
        if ($statusMatch.Success) {
            $submodulePath = $statusMatch.Groups[3].Value.Replace('\', '/')
            $submoduleDirectory = Join-Path $Repository $submodulePath.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
            $targetHead = if (Test-Path -LiteralPath $submoduleDirectory -PathType Container) { Invoke-GitOrMarker $submoduleDirectory @('rev-parse', 'HEAD') $Fixture.Environment } else { '<uninitialized>' }
            $submodules.Add([ordered]@{
                Path = $submodulePath
                Status = if ([string]::IsNullOrWhiteSpace($statusMatch.Groups[1].Value)) { 'initialized' } else { $statusMatch.Groups[1].Value }
                ExpectedSha = $statusMatch.Groups[2].Value.ToLowerInvariant()
                TargetHead = $targetHead
                Description = $statusMatch.Groups[4].Value
            })
        }
        else {
            $submodules.Add([ordered]@{ Path = '<unparsed>'; Status = 'unparsed'; ExpectedSha = ''; TargetHead = ''; Description = $statusLine })
        }
    }

    return [ordered]@{
        Identity = $identity
        Refs = $refs
        Upstreams = $upstreams
        HeadSymbolicRef = $headSymbolicRef
        HeadSha = $headSha
        HeadTree = $headTree
        IndexTree = $indexTree
        IndexEntriesSha256 = ConvertTo-Sha256 ($indexEntries -join "`n")
        TrackedByteSha256 = ConvertTo-Sha256 ($trackedHashInputs.ToArray() -join "`n")
        TrackedFiles = $trackedFiles.ToArray()
        Untracked = $untracked
        Ignored = $ignored
        SubmoduleStatus = $submoduleStatus
        Submodules = @($submodules | Sort-Object Path)
    }
}

function Get-CanonicalPostState {
    param([object]$Fixture, [object]$Cell, [object]$Execution)

    $reports = @(Get-ChildItem -LiteralPath $Fixture.ScanRoot -Filter 'git_update_report*.md' -File -ErrorAction SilentlyContinue)
    $latestReportPath = Join-Path $Fixture.ScanRoot 'git_update_report.md'
    $reportText = if (Test-Path -LiteralPath $latestReportPath) { Get-Content -Raw -LiteralPath $latestReportPath } else { '' }
    $reportContract = Get-ReportContract $Fixture $Execution $reportText $reports.Count
    $expectedSet = @($Fixture.RepoPaths | ForEach-Object { Get-NormalizedRepositoryIdentity $Fixture.ScanRoot $_ } | Sort-Object -Unique)
    $reportedSet = @(Get-ReportRepositoryPaths $reportText | ForEach-Object { Get-NormalizedRepositoryIdentity $Fixture.ScanRoot $_ } | Sort-Object -Unique)
    $repositories = New-Object System.Collections.Generic.List[object]
    foreach ($repository in @($Fixture.RepoPaths | Sort-Object)) {
        $repositories.Add((Get-CanonicalRepositoryState $Fixture $repository))
    }

    $manifest = [ordered]@{
        SchemaVersion = 1
        Scenario = $Cell.Scenario
        NormalizedRepositorySet = $expectedSet
        ReportedNormalizedRepositorySet = $reportedSet
        Repositories = @($repositories | Sort-Object Identity)
        ReportContract = $reportContract.Manifest
    }
    $canonical = $manifest | ConvertTo-Json -Depth 30 -Compress
    return [pscustomobject]@{
        Hash = ConvertTo-Sha256 $canonical
        Manifest = $manifest
        ReportContractHash = $reportContract.Hash
        ReportContract = $reportContract.Manifest
    }
}

function ConvertTo-NormalizedCountMap {
    param([AllowNull()][object]$Value, [string[]]$KnownNames)

    $map = [ordered]@{}
    foreach ($name in $KnownNames) { $map[$name] = 0 }
    if ($null -eq $Value) { return $map }
    if ($Value -is [System.Collections.IDictionary]) {
        foreach ($key in $Value.Keys) { $map[[string]$key] = [int]$Value[$key] }
    }
    else {
        foreach ($property in $Value.PSObject.Properties) { $map[$property.Name] = [int]$property.Value }
    }
    return $map
}

function Read-BenchmarkCommandTelemetry {
    param([object]$Execution)

    $knownCategories = @(
        'inventory', 'fetch', 'ref-snapshot', 'branch-update', 'commit-log', 'worktree',
        'submodule-sync', 'submodule-update', 'submodule-status',
        'submodule-fetch', 'lock-cleanup', 'maintenance-fallback'
    )
    $knownOutcomes = @('success', 'failure', 'timeout', 'canceled', 'start-failure')
    $errors = New-Object System.Collections.Generic.List[string]
    $summary = $null
    if (-not (Test-Path -LiteralPath $Execution.CommandSummaryPath -PathType Leaf)) {
        $errors.Add('command summary file is missing')
    }
    else {
        try { $summary = Get-Content -Raw -LiteralPath $Execution.CommandSummaryPath | ConvertFrom-Json }
        catch { $errors.Add("command summary JSON is invalid: $($_.Exception.GetType().Name)") }
    }

    $categories = ConvertTo-NormalizedCountMap $null $knownCategories
    $outcomes = ConvertTo-NormalizedCountMap $null $knownOutcomes
    if ($null -ne $summary) {
        $schemaVersion = Get-ObjectPropertyValue $summary 'SchemaVersion'
        $metricScope = Get-ObjectPropertyValue $summary 'MetricScope'
        if ($schemaVersion -ne 1) { $errors.Add("command summary SchemaVersion is not 1: $schemaVersion") }
        if ($metricScope -ne 'runner+inventory') { $errors.Add("command summary MetricScope is not runner+inventory: $metricScope") }
        foreach ($required in @('AppGitInvocationCount', 'LogicalOperationCount', 'ProcessStartedCount', 'PeakActiveCommandCount', 'Categories', 'Outcomes')) {
            if ($null -eq (Get-ObjectPropertyValue $summary $required)) { $errors.Add("command summary is missing $required") }
        }
        $rawCategories = Get-ObjectPropertyValue $summary 'Categories'
        $rawOutcomes = Get-ObjectPropertyValue $summary 'Outcomes'
        $categories = ConvertTo-NormalizedCountMap $rawCategories $knownCategories
        $outcomes = ConvertTo-NormalizedCountMap $rawOutcomes $knownOutcomes
        foreach ($name in $categories.Keys) {
            if ($knownCategories -notcontains $name) { $errors.Add("unknown command category: $name") }
            if ([int]$categories[$name] -lt 0) { $errors.Add("negative command category count: $name") }
        }
        foreach ($name in $outcomes.Keys) {
            if ($knownOutcomes -notcontains $name) { $errors.Add("unknown command outcome: $name") }
            if ([int]$outcomes[$name] -lt 0) { $errors.Add("negative command outcome count: $name") }
        }
        $categoryTotal = 0
        foreach ($count in $categories.Values) { $categoryTotal += [int]$count }
        $outcomeTotal = 0
        foreach ($count in $outcomes.Values) { $outcomeTotal += [int]$count }
        $invocationCount = [int](Get-ObjectPropertyValue $summary 'AppGitInvocationCount' 0)
        if ($categoryTotal -ne $invocationCount) { $errors.Add("category sum $categoryTotal does not equal AppGitInvocationCount $invocationCount") }
        if ($outcomeTotal -ne $invocationCount) { $errors.Add("outcome sum $outcomeTotal does not equal AppGitInvocationCount $invocationCount") }
        if ([int](Get-ObjectPropertyValue $summary 'ProcessStartedCount' 0) -gt $invocationCount) { $errors.Add('ProcessStartedCount exceeds AppGitInvocationCount') }
        if ([int](Get-ObjectPropertyValue $summary 'LogicalOperationCount' 0) -gt $invocationCount) { $errors.Add('LogicalOperationCount exceeds AppGitInvocationCount') }
    }

    $trace = New-Object System.Collections.Generic.List[object]
    $traceErrors = New-Object System.Collections.Generic.List[string]
    $traceAvailable = Test-Path -LiteralPath $Execution.CommandTracePath -PathType Leaf
    if ($traceAvailable) {
        $lineNumber = 0
        foreach ($line in @(Get-Content -LiteralPath $Execution.CommandTracePath)) {
            $lineNumber++
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            try {
                $entry = $line | ConvertFrom-Json
                if ((Get-ObjectPropertyValue $entry 'SchemaVersion') -ne 1) { $traceErrors.Add("trace line $lineNumber has an invalid SchemaVersion") }
                if ((Get-ObjectPropertyValue $entry 'MetricScope') -ne 'runner+inventory') { $traceErrors.Add("trace line $lineNumber has an invalid MetricScope") }
                foreach ($required in @('Category', 'LogicalOperationId', 'CommandAttemptId', 'AttemptNumber', 'ProcessStarted', 'Outcome', 'Command', 'WorkingDirectory')) {
                    if ($null -eq (Get-ObjectPropertyValue $entry $required)) { $traceErrors.Add("trace line $lineNumber is missing $required") }
                }
                if ($knownCategories -notcontains [string](Get-ObjectPropertyValue $entry 'Category')) { $traceErrors.Add("trace line $lineNumber has an unknown category") }
                if ($knownOutcomes -notcontains [string](Get-ObjectPropertyValue $entry 'Outcome')) { $traceErrors.Add("trace line $lineNumber has an unknown outcome") }
                $trace.Add($entry)
            }
            catch {
                $traceErrors.Add("trace line $lineNumber is invalid JSON: $($_.Exception.GetType().Name)")
            }
        }
    }
    if ($null -ne $summary -and $traceAvailable) {
        $expectedTraceCount = [int](Get-ObjectPropertyValue $summary 'AppGitInvocationCount' 0)
        if ($trace.Count -ne $expectedTraceCount) { $traceErrors.Add("trace count $($trace.Count) does not equal AppGitInvocationCount $expectedTraceCount") }
    }

    return [pscustomobject]@{
        Summary = $summary
        Categories = $categories
        Outcomes = $outcomes
        IsExactRunnerInventorySummary = $null -ne $summary -and $errors.Count -eq 0
        SummaryErrors = $errors.ToArray()
        Trace = $trace.ToArray()
        TraceAvailable = $traceAvailable
        TraceSchemaValid = $traceAvailable -and $traceErrors.Count -eq 0
        TraceErrors = $traceErrors.ToArray()
    }
}

function Get-BenchmarkStructuralAssessment {
    param([object]$Fixture, [object]$Cell, [object]$Execution, [object]$Telemetry, [object]$PostState)

    $checks = New-Object System.Collections.Generic.List[object]
    $isStructuralTier = $Cell.Tier -eq 'correctness' -or $Cell.Tier -eq 'custom'
    $isTimingCandidate = ($Cell.Tier -eq 'median' -or $Cell.Tier -eq 'tail') -and $Execution.BinaryUnderTest -eq 'candidate'
    $requiresExactSummary = $isStructuralTier -or $isTimingCandidate
    if ($requiresExactSummary) {
        $checks.Add([ordered]@{
            Name = 'exact-runner-inventory-summary'
            Passed = [bool]$Telemetry.IsExactRunnerInventorySummary
            Expected = 'schema v1 runner+inventory with exact category and outcome sums'
            Actual = [ordered]@{ Exact = $Telemetry.IsExactRunnerInventorySummary; Errors = $Telemetry.SummaryErrors }
        })
    }

    if ($isStructuralTier) {
        $checks.Add([ordered]@{
            Name = 'detailed-trace-contract'
            Passed = $Telemetry.TraceAvailable -and $Telemetry.TraceSchemaValid
            Expected = 'one valid runner+inventory JSONL entry per app Git invocation'
            Actual = [ordered]@{ Available = $Telemetry.TraceAvailable; Valid = $Telemetry.TraceSchemaValid; Errors = $Telemetry.TraceErrors }
        })

        $trace = @($Telemetry.Trace)
        $branchSpecificRevParse = @($trace | Where-Object {
            ([string](Get-ObjectPropertyValue $_ 'Command')) -match '(?i)\brev-parse\b.*\brefs/heads/[^\s"'']+'
        }).Count
        $checks.Add([ordered]@{ Name = 'branch-specific-local-rev-parse'; Passed = $branchSpecificRevParse -eq 0; Expected = 0; Actual = $branchSpecificRevParse })

        $duplicateCurrentLookups = @($trace | Where-Object {
            $command = [string](Get-ObjectPropertyValue $_ 'Command')
            $command -match '(?i)\bsymbolic-ref\b' -and $command -match '(?i)(?<![/\w])HEAD(?![/\w])' -and $command -notmatch '(?i)refs/remotes/[^\s]+/HEAD'
        }).Count
        $checks.Add([ordered]@{ Name = 'duplicate-current-branch-lookup'; Passed = $duplicateCurrentLookups -eq 0; Expected = 0; Actual = $duplicateCurrentLookups })

        $updateRefByRepository = @{}
        foreach ($entry in @($trace | Where-Object { ([string](Get-ObjectPropertyValue $_ 'Command')) -match '(?i)\bupdate-ref\b' })) {
            $identity = Get-NormalizedRepositoryIdentity $Fixture.ScanRoot ([string](Get-ObjectPropertyValue $entry 'WorkingDirectory'))
            if (-not $updateRefByRepository.ContainsKey($identity)) { $updateRefByRepository[$identity] = 0 }
            $updateRefByRepository[$identity]++
        }
        $overLimit = @($updateRefByRepository.GetEnumerator() | Where-Object { $_.Value -gt 1 } | ForEach-Object { "$($_.Key)=$($_.Value)" } | Sort-Object)
        $checks.Add([ordered]@{ Name = 'batched-update-ref-cap'; Passed = $overLimit.Count -eq 0; Expected = '<=1 update-ref attempt per repository'; Actual = $overLimit })

        if ($Cell.Scenario -eq 'U0' -or $Cell.Scenario -eq 'U2') {
            $upstreamWrites = @($trace | Where-Object { ([string](Get-ObjectPropertyValue $_ 'Command')) -match '(?i)\bbranch\s+--set-upstream-to\b' }).Count
            $checks.Add([ordered]@{ Name = 'steady-state-upstream-write'; Passed = $upstreamWrites -eq 0; Expected = 0; Actual = $upstreamWrites })
        }

        $submoduleCommandCount = [int]$Telemetry.Categories['submodule-sync'] + [int]$Telemetry.Categories['submodule-update'] + [int]$Telemetry.Categories['submodule-status'] + [int]$Telemetry.Categories['submodule-fetch']
        if ($Cell.Scenario -eq 'U8') {
            $initializedSubmoduleCount = 0
            foreach ($repositoryState in @($PostState.Manifest.Repositories)) { $initializedSubmoduleCount += @($repositoryState.Submodules | Where-Object { $_.Status -eq 'initialized' -and $_.ExpectedSha -eq $_.TargetHead }).Count }
            $checks.Add([ordered]@{ Name = 'recursive-submodule-status-command-floor'; Passed = [int]$Telemetry.Categories['submodule-status'] -ge 1; Expected = '>=1'; Actual = [int]$Telemetry.Categories['submodule-status'] })
            $checks.Add([ordered]@{ Name = 'initialized-submodule-target-floor'; Passed = $initializedSubmoduleCount -ge 2; Expected = '>=2 exact initialized targets'; Actual = $initializedSubmoduleCount })
        }
        else {
            $checks.Add([ordered]@{ Name = 'plain-repository-submodule-commands'; Passed = $submoduleCommandCount -eq 0; Expected = 0; Actual = $submoduleCommandCount })
        }

        $remotePruneCommands = @($trace | Where-Object { ([string](Get-ObjectPropertyValue $_ 'Command')) -match '(?i)\bremote\s+prune\b' }).Count
        $checks.Add([ordered]@{ Name = 'remote-prune-command'; Passed = $remotePruneCommands -eq 0; Expected = 0; Actual = $remotePruneCommands })
        $checks.Add([ordered]@{ Name = 'maintenance-fallback-command'; Passed = [int]$Telemetry.Categories['maintenance-fallback'] -eq 0; Expected = 0; Actual = [int]$Telemetry.Categories['maintenance-fallback'] })

        if ($Cell.Scenario -eq 'F0') {
            $fetchCount = [int]$Telemetry.Categories['fetch']
            $checks.Add([ordered]@{ Name = 'permanent-fetch-attempt-cap'; Passed = $fetchCount -le 1; Expected = '<=1'; Actual = $fetchCount })
            $lastFetchIndex = -1
            for ($traceIndex = 0; $traceIndex -lt $trace.Count; $traceIndex++) {
                if ([string](Get-ObjectPropertyValue $trace[$traceIndex] 'Category') -eq 'fetch') { $lastFetchIndex = $traceIndex }
            }
            $trailingCount = if ($lastFetchIndex -ge 0) { $trace.Count - $lastFetchIndex - 1 } else { 0 }
            $checks.Add([ordered]@{ Name = 'permanent-fetch-trailing-commands'; Passed = $trailingCount -eq 0; Expected = 0; Actual = $trailingCount })
        }
    }

    if ($isTimingCandidate -and @('U0', 'U1', 'U2') -contains $Cell.Scenario) {
        $repositoryCount = [int]$Fixture.ExpectedInventoryCount
        $bounds = [ordered]@{
            inventory = 0
            fetch = $repositoryCount
            'ref-snapshot' = 3 * $repositoryCount
            'branch-update' = 0
            'commit-log' = if ($Cell.Scenario -eq 'U1') { $repositoryCount } else { 0 }
            worktree = 5 * $repositoryCount
            'submodule-sync' = 0
            'submodule-update' = 0
            'submodule-status' = 0
            'submodule-fetch' = 0
            'lock-cleanup' = 0
            'maintenance-fallback' = 0
        }
        foreach ($category in $bounds.Keys) {
            $actual = [int]$Telemetry.Categories[$category]
            $checks.Add([ordered]@{ Name = "timing-category-bound:$category"; Passed = $actual -le [int]$bounds[$category]; Expected = "<=$($bounds[$category])"; Actual = $actual })
        }
        $maximumInvocations = 0
        foreach ($bound in $bounds.Values) { $maximumInvocations += [int]$bound }
        $appInvocations = [int](Get-ObjectPropertyValue $Telemetry.Summary 'AppGitInvocationCount' 0)
        $checks.Add([ordered]@{ Name = 'timing-app-git-invocation-bound'; Passed = $appInvocations -le $maximumInvocations; Expected = "<=$maximumInvocations"; Actual = $appInvocations })
    }

    return [pscustomobject]@{
        Applies = $requiresExactSummary
        IsStructuralTier = $isStructuralTier
        IsTimingCandidate = $isTimingCandidate
        Passed = @($checks | Where-Object { -not $_.Passed }).Count -eq 0
        Checks = $checks.ToArray()
        NormalizedCategories = $Telemetry.Categories
        NormalizedOutcomes = $Telemetry.Outcomes
    }
}

function Remove-SafeBenchmarkChild {
    param([Parameter(Mandatory = $true)][string]$Path)
    $root = Assert-SafeBenchmarkRoot $script:RunRoot
    $resolved = [System.IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    $prefix = $root + [System.IO.Path]::DirectorySeparatorChar
    Assert-BenchmarkCondition ($resolved.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) "Cleanup target is outside this benchmark root: $resolved"
    if (Test-Path -LiteralPath $resolved) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

function Resolve-ExecutablePath {
    param([string]$Value)
    if (Test-Path -LiteralPath $Value -PathType Leaf) {
        return [System.IO.Path]::GetFullPath($Value)
    }
    $command = Get-Command $Value -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $command) { return $command.Source }
    throw "Executable was not found: $Value"
}

function Get-ExecutionSlots {
    param([object]$Cell, [object[]]$ResolvedExecutables)

    if ($Cell.Tier -eq 'calibration') {
        return @(
            [pscustomobject]@{ Path = $ResolvedExecutables[0].Path; Sha256 = $ResolvedExecutables[0].Sha256; Label = 'baseline-a'; Role = 'baseline'; BinaryUnderTest = 'baseline' },
            [pscustomobject]@{ Path = $ResolvedExecutables[0].Path; Sha256 = $ResolvedExecutables[0].Sha256; Label = 'baseline-b'; Role = 'candidate'; BinaryUnderTest = 'baseline' }
        )
    }

    if ($Cell.Paired) {
        if ($ResolvedExecutables.Count -eq 1) {
            return @(
                [pscustomobject]@{ Path = $ResolvedExecutables[0].Path; Sha256 = $ResolvedExecutables[0].Sha256; Label = 'baseline-a'; Role = 'baseline'; BinaryUnderTest = 'baseline' },
                [pscustomobject]@{ Path = $ResolvedExecutables[0].Path; Sha256 = $ResolvedExecutables[0].Sha256; Label = 'baseline-b'; Role = 'candidate'; BinaryUnderTest = 'baseline' }
            )
        }
        return @(
            [pscustomobject]@{ Path = $ResolvedExecutables[0].Path; Sha256 = $ResolvedExecutables[0].Sha256; Label = 'baseline'; Role = 'baseline'; BinaryUnderTest = 'baseline' },
            [pscustomobject]@{ Path = $ResolvedExecutables[1].Path; Sha256 = $ResolvedExecutables[1].Sha256; Label = $CandidateLabel; Role = 'candidate'; BinaryUnderTest = 'candidate' }
        )
    }

    $slots = New-Object System.Collections.Generic.List[object]
    for ($index = 0; $index -lt $ResolvedExecutables.Count; $index++) {
        $label = if ($index -eq 0) { 'baseline' } else { $CandidateLabel }
        $role = if ($index -eq 0) { 'baseline' } else { 'candidate' }
        $slots.Add([pscustomobject]@{ Path = $ResolvedExecutables[$index].Path; Sha256 = $ResolvedExecutables[$index].Sha256; Label = $label; Role = $role; BinaryUnderTest = $role })
    }
    return $slots.ToArray()
}

function Build-RemoteHelper {
    $helperOutput = Join-Path $script:RunRoot 'tools\git-remote-bench'
    $helperArtifacts = Join-Path $script:RunRoot 'helper-artifacts'
    New-Item -ItemType Directory -Path $helperOutput, $helperArtifacts -Force | Out-Null
    Invoke-NativeChecked 'dotnet' @(
        'publish', $script:HelperProject, '-c', 'Release', '-o', $helperOutput, '--nologo',
        '--artifacts-path', $helperArtifacts
    ) $script:RepoRoot | Out-Null
    $helper = Join-Path $helperOutput 'git-remote-bench.exe'
    Assert-BenchmarkCondition (Test-Path -LiteralPath $helper -PathType Leaf) "Published remote helper was not found: $helper"
    $script:HelperDirectory = $helperOutput
}

function Stop-ProcessTree {
    param([System.Diagnostics.Process]$Process)
    if ($null -eq $Process) { return }
    try {
        if (-not $Process.HasExited) {
            & taskkill.exe /PID $Process.Id /T /F 2>&1 | Out-Null
        }
    }
    catch {
    }
}

function Invoke-BenchmarkExecutable {
    param([object]$Fixture, [object]$Cell, [object]$Slot, [string]$RawDirectory)

    New-Item -ItemType Directory -Path $RawDirectory -Force | Out-Null
    $summaryPath = Join-Path $RawDirectory 'command-summary.raw.json'
    $tracePath = Join-Path $RawDirectory 'command-trace.raw.jsonl'
    $environment = @{}
    foreach ($key in $Fixture.Environment.Keys) { $environment[$key] = $Fixture.Environment[$key] }
    $environment['MYGITPULLER_COMMAND_SUMMARY_PATH'] = $summaryPath
    $detailedTraceEnabled = [bool]$TraceCommands -or $Cell.Tier -eq 'correctness' -or $Cell.Tier -eq 'custom'
    if ($detailedTraceEnabled) {
        $environment['MYGITPULLER_COMMAND_TRACE_PATH'] = $tracePath
    }
    if ($Cell.Scenario -eq 'F1') {
        Assert-BenchmarkCondition (-not [string]::IsNullOrWhiteSpace($script:HelperDirectory)) 'F1 requires the built git-remote-bench helper.'
        $environment['PATH'] = "$($script:HelperDirectory);$([Environment]::GetEnvironmentVariable('PATH', 'Process'))"
        $environment['MYGITPULLER_BENCH_HELPER_MODE'] = 'hang'
        $environment['MYGITPULLER_BENCH_HELPER_DELAY_MS'] = [string](($BenchmarkTimeoutSeconds + 30) * 1000)
        $environment['MYGITPULLER_BENCH_HELPER_EXIT_CODE'] = '29'
        $environment['MYGITPULLER_BENCH_HELPER_SPAWN_CHILD'] = '1'
        $environment['MYGITPULLER_BENCH_HELPER_PID_DIRECTORY'] = $Fixture.HelperPidDirectory
        $environment['MYGITPULLER_BENCH_HELPER_STDERR'] = "controlled helper stderr token=$($script:FixtureSentinel)"
    }

    $arguments = @('--root', $Fixture.ScanRoot, '--rescan', '-w', [string]$Cell.Workers, '-t', [string]$BenchmarkTimeoutSeconds, '--verbose-report')
    $fileName = $Slot.Path
    if ([System.IO.Path]::GetExtension($fileName).Equals('.dll', [StringComparison]::OrdinalIgnoreCase)) {
        $arguments = @($fileName) + $arguments
        $fileName = 'dotnet'
    }

    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $fileName
    $startInfo.Arguments = (($arguments | ForEach-Object { ConvertTo-CommandLineArgument ([string]$_) }) -join ' ')
    $startInfo.WorkingDirectory = $Fixture.ScanRoot
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    foreach ($key in $environment.Keys) {
        if ($null -eq $environment[$key]) {
            [void]$startInfo.EnvironmentVariables.Remove($key)
        }
        else {
            $startInfo.EnvironmentVariables[$key] = [string]$environment[$key]
        }
    }

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        Assert-BenchmarkCondition $process.Start() "Could not start benchmark executable: $($Slot.Path)"
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($ProcessTimeoutSeconds * 1000)) {
            Stop-ProcessTree $process
            throw "Benchmark CLI exceeded the external process timeout of $ProcessTimeoutSeconds seconds."
        }
        $stdout = $stdoutTask.Result
        $stderr = $stderrTask.Result
        $exitCode = $process.ExitCode
    }
    finally {
        $stopwatch.Stop()
        $process.Dispose()
    }

    Write-Utf8NoBom (Join-Path $RawDirectory 'stdout.raw.txt') $stdout
    Write-Utf8NoBom (Join-Path $RawDirectory 'stderr.raw.txt') $stderr
    return [pscustomobject]@{
        WallMilliseconds = $stopwatch.Elapsed.TotalMilliseconds
        ExitCode = $exitCode
        Stdout = $stdout
        Stderr = $stderr
        CommandSummaryPath = $summaryPath
        CommandTracePath = $tracePath
        DetailedTraceEnabled = $detailedTraceEnabled
        BinaryUnderTest = $Slot.BinaryUnderTest
        BinaryRole = $Slot.Role
        PersistableCommandLine = @([IO.Path]::GetFileName($Slot.Path), '--root', '$FIXTURE_ROOT/scan', '--rescan', '-w', [string]$Cell.Workers, '-t', [string]$BenchmarkTimeoutSeconds, '--verbose-report')
    }
}

function Test-ProcessIdsTerminated {
    param([string]$PidDirectory)

    $details = New-Object System.Collections.Generic.List[object]
    if (-not (Test-Path -LiteralPath $PidDirectory)) {
        return [pscustomobject]@{ Passed = $false; Details = @(); Message = 'Remote helper did not write PID evidence.' }
    }
    Start-Sleep -Milliseconds 300
    foreach ($pidFile in @(Get-ChildItem -LiteralPath $PidDirectory -Filter '*.pid' -File)) {
        $processId = 0
        [void][int]::TryParse((Get-Content -Raw -LiteralPath $pidFile.FullName).Trim(), [ref]$processId)
        $alive = $false
        if ($processId -gt 0) {
            $alive = $null -ne (Get-Process -Id $processId -ErrorAction SilentlyContinue)
        }
        $details.Add([ordered]@{ Kind = $pidFile.BaseName.Split('-')[0]; ProcessId = $processId; Alive = $alive })
    }
    $hasHelper = @($details | Where-Object { $_.Kind -eq 'helper' }).Count -gt 0
    $hasChild = @($details | Where-Object { $_.Kind -eq 'child' }).Count -gt 0
    $allGone = @($details | Where-Object { $_.Alive }).Count -eq 0
    return [pscustomobject]@{
        Passed = $hasHelper -and $hasChild -and $allGone
        Details = $details.ToArray()
        Message = if ($hasHelper -and $hasChild -and $allGone) { 'Remote helper and blocking child process were both terminated.' } else { 'Missing PID evidence or a helper process survived timeout termination.' }
    }
}

function ConvertTo-RefValueMap {
    param([string[]]$Values)

    $map = @{}
    foreach ($value in @($Values)) {
        $separator = $value.IndexOf('=')
        if ($separator -le 0) { continue }
        $map[$value.Substring(0, $separator)] = $value.Substring($separator + 1)
    }
    return $map
}

function ConvertTo-UpstreamValueMap {
    param([string[]]$Values)

    $map = @{}
    foreach ($value in @($Values)) {
        $parts = $value -split '\|', 3
        if ($parts.Count -ge 2) { $map[$parts[0]] = $parts[1] }
    }
    return $map
}

function Get-ExpectedScenarioNewCommitCount {
    param([object]$Fixture, [object]$Cell)

    switch ($Cell.Scenario) {
        'U1' { return [int]$Fixture.ExpectedInventoryCount }
        'U4' { return 1 }
        'U8' { return 1 }
        default { return 0 }
    }
}

function Invoke-ScenarioOracle {
    param([object]$Fixture, [object]$Cell, [object]$Execution, [object]$PostState, [object]$Telemetry)

    $checks = New-Object System.Collections.Generic.List[object]
    $combined = "$($Execution.Stdout)`n$($Execution.Stderr)"
    $actualInventoryCount = 0
    if ($combined -match '(?:Found|Loaded)\s+(\d+)\s+repositories') { $actualInventoryCount = [int]$Matches[1] }
    $checks.Add([ordered]@{ Name = 'inventory-count'; Passed = ($actualInventoryCount -eq $Fixture.ExpectedInventoryCount); Expected = $Fixture.ExpectedInventoryCount; Actual = $actualInventoryCount })
    $checks.Add([ordered]@{ Name = 'exit-code'; Passed = ($Execution.ExitCode -eq $Fixture.ExpectedExit); Expected = $Fixture.ExpectedExit; Actual = $Execution.ExitCode })

    $reports = @(Get-ChildItem -LiteralPath $Fixture.ScanRoot -Filter 'git_update_report*.md' -File -ErrorAction SilentlyContinue)
    $expectsReport = $Fixture.ExpectedInventoryCount -gt 0
    $checks.Add([ordered]@{ Name = 'report-pair'; Passed = if ($expectsReport) { $reports.Count -ge 2 } else { $reports.Count -eq 0 }; Expected = if ($expectsReport) { 'latest and timestamped' } else { 'none' }; Actual = $reports.Count })
    $latestReportPath = Join-Path $Fixture.ScanRoot 'git_update_report.md'
    $reportText = if (Test-Path -LiteralPath $latestReportPath) { Get-Content -Raw -LiteralPath $latestReportPath } else { '' }
    $expectedPaths = @($Fixture.RepoPaths | ForEach-Object { [System.IO.Path]::GetFullPath($_).TrimEnd('\', '/') } | Sort-Object -Unique)
    $actualPaths = @(Get-ReportRepositoryPaths $reportText)
    $pathSetsMatch = $expectedPaths.Count -eq $actualPaths.Count
    if ($pathSetsMatch) {
        for ($pathIndex = 0; $pathIndex -lt $expectedPaths.Count; $pathIndex++) {
            if (-not $expectedPaths[$pathIndex].Equals($actualPaths[$pathIndex], [StringComparison]::OrdinalIgnoreCase)) {
                $pathSetsMatch = $false
                break
            }
        }
    }
    $checks.Add([ordered]@{ Name = 'inventory-exact-normalized-path-set'; Passed = $pathSetsMatch; Expected = $expectedPaths; Actual = $actualPaths })

    $reportContract = $PostState.ReportContract
    if ($expectsReport) {
        $expectedFailed = switch ($Cell.Scenario) { 'F0' { 1 } 'F1' { 1 } default { 0 } }
        $expectedSuccessful = $Fixture.ExpectedInventoryCount - $expectedFailed
        $expectedNewCommits = Get-ExpectedScenarioNewCommitCount $Fixture $Cell
        $checks.Add([ordered]@{ Name = 'report-total-repositories'; Passed = [int]$reportContract.TotalRepositories -eq $Fixture.ExpectedInventoryCount; Expected = $Fixture.ExpectedInventoryCount; Actual = $reportContract.TotalRepositories })
        $checks.Add([ordered]@{ Name = 'report-successful-repositories'; Passed = [int]$reportContract.SuccessfulRepositories -eq $expectedSuccessful; Expected = $expectedSuccessful; Actual = $reportContract.SuccessfulRepositories })
        $checks.Add([ordered]@{ Name = 'report-failed-repositories'; Passed = [int]$reportContract.FailedRepositories -eq $expectedFailed; Expected = $expectedFailed; Actual = $reportContract.FailedRepositories })
        $checks.Add([ordered]@{ Name = 'report-total-new-commits'; Passed = [int]$reportContract.TotalNewCommits -eq $expectedNewCommits; Expected = $expectedNewCommits; Actual = $reportContract.TotalNewCommits })
        $checks.Add([ordered]@{ Name = 'report-result-count'; Passed = @($reportContract.RepositoryResults).Count -eq $Fixture.ExpectedInventoryCount; Expected = $Fixture.ExpectedInventoryCount; Actual = @($reportContract.RepositoryResults).Count })
        $reportedCommitCount = 0
        $commitEntryCount = 0
        foreach ($resultContract in @($reportContract.RepositoryResults)) {
            $reportedCommitCount += [int]$resultContract.NewCommitCount
            $commitEntryCount += @($resultContract.CommitEntries).Count
        }
        $checks.Add([ordered]@{ Name = 'report-per-repository-commit-total'; Passed = $reportedCommitCount -eq $expectedNewCommits; Expected = $expectedNewCommits; Actual = $reportedCommitCount })
        $checks.Add([ordered]@{ Name = 'report-commit-entry-total'; Passed = $commitEntryCount -eq $expectedNewCommits; Expected = $expectedNewCommits; Actual = $commitEntryCount })
        $invalidSeverities = @($reportContract.RepositoryResults | Where-Object { ($_.Failed -and $_.Severity -ne 'Error') -or (-not $_.Failed -and @('Info', 'Warning') -notcontains $_.Severity) })
        $checks.Add([ordered]@{ Name = 'report-severity-contract'; Passed = $invalidSeverities.Count -eq 0; Expected = 'failed=Error; successful=Info|Warning'; Actual = @($invalidSeverities | ForEach-Object { "$($_.Identity):$($_.Severity)" }) })
        if ($Cell.Scenario -eq 'F0') {
            $categories = @($reportContract.RepositoryResults | ForEach-Object { $_.DiagnosticCategory })
            $checks.Add([ordered]@{ Name = 'report-diagnostic:F0'; Passed = $categories.Count -eq 1 -and $categories[0] -eq 'RemoteNotFoundOrNoAccess'; Expected = @('RemoteNotFoundOrNoAccess'); Actual = $categories })
        }
        elseif ($Cell.Scenario -eq 'F1') {
            $categories = @($reportContract.RepositoryResults | ForEach-Object { $_.DiagnosticCategory })
            $checks.Add([ordered]@{ Name = 'report-diagnostic:F1'; Passed = $categories.Count -eq 1 -and $categories[0] -eq 'NetworkTimeout'; Expected = @('NetworkTimeout'); Actual = $categories })
        }
        elseif ($Cell.Scenario -eq 'F2') {
            $categories = @($reportContract.RepositoryResults | ForEach-Object { $_.DiagnosticCategory })
            $checks.Add([ordered]@{ Name = 'report-diagnostic:F2-stale-lock'; Passed = $categories -contains 'StaleLockRemoved'; Expected = 'contains StaleLockRemoved'; Actual = $categories })
            $checks.Add([ordered]@{ Name = 'report-diagnostic:F2-no-unresolved-recent-lock'; Passed = $categories -notcontains 'LockExistsRecent'; Expected = 'no LockExistsRecent'; Actual = $categories })
        }
    }

    if ($Fixture.ExpectedExit -eq 0) {
        foreach ($repositoryState in @($PostState.Manifest.Repositories)) {
            $identity = $repositoryState.Identity
            $refMap = ConvertTo-RefValueMap $repositoryState.Refs
            $upstreamMap = ConvertTo-UpstreamValueMap $repositoryState.Upstreams
            foreach ($remoteRef in @($refMap.Keys | Where-Object { $_ -like 'refs/remotes/*' } | Sort-Object)) {
                if ($remoteRef -notmatch '^refs/remotes/([^/]+)/(.+)$') { continue }
                $remoteName = $Matches[1]
                $branchName = $Matches[2]
                if ($branchName -eq 'HEAD') { continue }
                $localBranchName = if ($remoteName -eq 'origin') { $branchName } else { "$remoteName/$branchName" }
                $localRef = "refs/heads/$localBranchName"
                $localSha = if ($refMap.ContainsKey($localRef)) { $refMap[$localRef] } else { '<missing>' }
                $checks.Add([ordered]@{ Name = "remote-local-ref:${identity}:$localBranchName"; Passed = $localSha -eq $refMap[$remoteRef]; Expected = $refMap[$remoteRef]; Actual = $localSha })
                $actualUpstream = if ($upstreamMap.ContainsKey($localRef)) { $upstreamMap[$localRef] } else { '<missing>' }
                $checks.Add([ordered]@{ Name = "remote-upstream:${identity}:$localBranchName"; Passed = $actualUpstream -eq $remoteRef; Expected = $remoteRef; Actual = $actualUpstream })
            }
            $checks.Add([ordered]@{ Name = "head-index-tree:$identity"; Passed = $repositoryState.HeadTree -eq $repositoryState.IndexTree; Expected = $repositoryState.HeadTree; Actual = $repositoryState.IndexTree })
            $checks.Add([ordered]@{ Name = "tracked-byte-hash:$identity"; Passed = ([string]$repositoryState.TrackedByteSha256) -match '^[0-9a-f]{64}$'; Expected = 'sha256'; Actual = $repositoryState.TrackedByteSha256 })
            $checks.Add([ordered]@{ Name = "untracked-empty:$identity"; Passed = @($repositoryState.Untracked).Count -eq 0; Expected = @(); Actual = $repositoryState.Untracked })
            $checks.Add([ordered]@{ Name = "ignored-empty:$identity"; Passed = @($repositoryState.Ignored).Count -eq 0; Expected = @(); Actual = $repositoryState.Ignored })
            $invalidSubmoduleTargets = @($repositoryState.Submodules | Where-Object { $_.Status -ne 'initialized' -or $_.ExpectedSha -ne $_.TargetHead })
            $checks.Add([ordered]@{ Name = "submodule-targets:$identity"; Passed = $invalidSubmoduleTargets.Count -eq 0; Expected = 'all initialized target HEADs equal gitlink SHAs'; Actual = $invalidSubmoduleTargets })
        }
    }

    if ($Cell.Scenario.StartsWith('U', [StringComparison]::Ordinal)) {
        foreach ($repository in $Fixture.RepoPaths) {
            $status = Invoke-GitOrMarker $repository @('status', '--porcelain=v1', '--untracked-files=all') $Fixture.Environment
            $checks.Add([ordered]@{ Name = "clean:$([IO.Path]::GetFileName($repository))"; Passed = [string]::IsNullOrWhiteSpace($status); Expected = 'clean'; Actual = $status })
            $localHead = Invoke-GitOrMarker $repository @('rev-parse', 'HEAD') $Fixture.Environment
            $remoteHead = Invoke-GitOrMarker $repository @('rev-parse', 'refs/remotes/origin/main') $Fixture.Environment
            $checks.Add([ordered]@{ Name = "head:$([IO.Path]::GetFileName($repository))"; Passed = ($localHead -eq $remoteHead); Expected = $remoteHead; Actual = $localHead })
        }
    }

    switch ($Cell.Scenario) {
        'U3' {
            foreach ($repository in $Fixture.RepoPaths) {
                $branchTotal = @((Invoke-GitOrMarker $repository @('for-each-ref', '--format=%(refname)', 'refs/heads') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ }).Count
                $checks.Add([ordered]@{ Name = "mirrored-branches:$([IO.Path]::GetFileName($repository))"; Passed = ($branchTotal -eq $Cell.BranchCount); Expected = $Cell.BranchCount; Actual = $branchTotal })
            }
        }
        'U4' {
            $localOnly = $Fixture.RepoPaths | Where-Object { [IO.Path]::GetFileName($_) -eq 'local-only' } | Select-Object -First 1
            $localOnlyRef = Invoke-GitOrMarker $localOnly @('show-ref', '--verify', 'refs/heads/local-only') $Fixture.Environment
            $checks.Add([ordered]@{ Name = 'local-only-pruned'; Passed = $localOnlyRef.StartsWith('<git-error:', [StringComparison]::Ordinal); Expected = 'absent'; Actual = $localOnlyRef })
            $untrackedRepo = $Fixture.RepoPaths | Where-Object { [IO.Path]::GetFileName($_) -eq 'untracked-ignored' } | Select-Object -First 1
            $checks.Add([ordered]@{ Name = 'untracked-cleaned'; Passed = -not (Test-Path -LiteralPath (Join-Path $untrackedRepo 'untracked.txt')); Expected = 'absent'; Actual = Test-Path -LiteralPath (Join-Path $untrackedRepo 'untracked.txt') })
            $checks.Add([ordered]@{ Name = 'ignored-cleaned'; Passed = -not (Test-Path -LiteralPath (Join-Path $untrackedRepo 'ignored.tmp')); Expected = 'absent'; Actual = Test-Path -LiteralPath (Join-Path $untrackedRepo 'ignored.tmp') })
        }
        'U5' {
            $repository = $Fixture.RepoPaths[0]
            $deletedBranch = Invoke-GitOrMarker $repository @('show-ref', '--verify', 'refs/heads/deleted-branch') $Fixture.Environment
            $deletedTag = Invoke-GitOrMarker $repository @('show-ref', '--verify', 'refs/tags/delete-me') $Fixture.Environment
            $checks.Add([ordered]@{ Name = 'deleted-branch-pruned'; Passed = $deletedBranch.StartsWith('<git-error:', [StringComparison]::Ordinal); Expected = 'absent'; Actual = $deletedBranch })
            $checks.Add([ordered]@{ Name = 'deleted-tag-pruned'; Passed = $deletedTag.StartsWith('<git-error:', [StringComparison]::Ordinal); Expected = 'absent'; Actual = $deletedTag })
        }
        'U6' {
            $mapped = Invoke-GitOrMarker $Fixture.RepoPaths[0] @('rev-parse', 'refs/heads/secondary/topic') $Fixture.Environment
            $tracking = Invoke-GitOrMarker $Fixture.RepoPaths[0] @('rev-parse', 'refs/remotes/secondary/topic') $Fixture.Environment
            $checks.Add([ordered]@{ Name = 'secondary-remote-mapping'; Passed = ($mapped -eq $tracking); Expected = $tracking; Actual = $mapped })
        }
        'U8' {
            $submoduleStatus = @((Invoke-GitOrMarker $Fixture.RepoPaths[0] @('submodule', 'status', '--recursive') $Fixture.Environment) -split "`r?`n" | Where-Object { $_ })
            $invalid = @($submoduleStatus | Where-Object { $_ -match '^[-+U]' }).Count
            $checks.Add([ordered]@{ Name = 'recursive-submodules'; Passed = ($submoduleStatus.Count -ge 2 -and $invalid -eq 0); Expected = 'two initialized exact submodules'; Actual = $submoduleStatus })
        }
        'F1' {
            $termination = Test-ProcessIdsTerminated $Fixture.HelperPidDirectory
            $checks.Add([ordered]@{ Name = 'process-tree-termination'; Passed = $termination.Passed; Expected = 'helper and child terminated'; Actual = $termination.Details; Message = $termination.Message })
        }
        'F2' {
            $fresh = $Fixture.RepoPaths | Where-Object { [IO.Path]::GetFileName($_) -eq 'fresh-lock' } | Select-Object -First 1
            $stale = $Fixture.RepoPaths | Where-Object { [IO.Path]::GetFileName($_) -eq 'stale-lock' } | Select-Object -First 1
            $checks.Add([ordered]@{ Name = 'fresh-orphan-lock-removed-after-conflict'; Passed = -not (Test-Path -LiteralPath (Join-Path $fresh '.git\index.lock')); Expected = 'absent'; Actual = Test-Path -LiteralPath (Join-Path $fresh '.git\index.lock') })
            $checks.Add([ordered]@{ Name = 'stale-lock-removed'; Passed = -not (Test-Path -LiteralPath (Join-Path $stale '.git\index.lock')); Expected = 'absent'; Actual = Test-Path -LiteralPath (Join-Path $stale '.git\index.lock') })
        }
    }

    $structural = Get-BenchmarkStructuralAssessment $Fixture $Cell $Execution $Telemetry $PostState
    foreach ($structuralCheck in @($structural.Checks)) { $checks.Add($structuralCheck) }

    return [pscustomobject]@{
        Passed = @($checks | Where-Object { -not $_.Passed }).Count -eq 0
        Checks = $checks.ToArray()
        StructuralTelemetry = $structural
    }
}

function Get-Percentile {
    param([double[]]$Values, [double]$Percentile)
    if ($null -eq $Values -or $Values.Count -eq 0) { return $null }
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 1) { return [double]$sorted[0] }
    $rank = ($sorted.Count - 1) * $Percentile
    $lower = [int][Math]::Floor($rank)
    $upper = [int][Math]::Ceiling($rank)
    if ($lower -eq $upper) { return [double]$sorted[$lower] }
    $weight = $rank - $lower
    return ([double]$sorted[$lower] * (1.0 - $weight)) + ([double]$sorted[$upper] * $weight)
}

function Get-Median { param([double[]]$Values) return Get-Percentile $Values 0.5 }

function Get-CoefficientOfVariation {
    param([double[]]$Values)
    if ($null -eq $Values -or $Values.Count -lt 2) { return $null }
    $mean = ($Values | Measure-Object -Average).Average
    if ($mean -eq 0) { return 0.0 }
    $sum = 0.0
    foreach ($value in $Values) { $sum += [Math]::Pow($value - $mean, 2) }
    return [Math]::Sqrt($sum / ($Values.Count - 1)) / $mean
}

function Get-MedianAbsoluteDeviation {
    param([double[]]$Values)
    if ($null -eq $Values -or $Values.Count -eq 0) { return $null }
    $median = Get-Median $Values
    return Get-Median @($Values | ForEach-Object { [Math]::Abs($_ - $median) })
}

function Get-PairedBootstrapRatioInterval {
    param([double[]]$Baseline, [double[]]$Candidate, [int]$Seed)
    if ($Baseline.Count -lt 2 -or $Baseline.Count -ne $Candidate.Count) { return $null }
    $random = New-Object System.Random($Seed)
    $ratios = New-Object System.Collections.Generic.List[double]
    for ($round = 0; $round -lt 2000; $round++) {
        $baseSample = New-Object System.Collections.Generic.List[double]
        $candidateSample = New-Object System.Collections.Generic.List[double]
        for ($index = 0; $index -lt $Baseline.Count; $index++) {
            $selected = $random.Next(0, $Baseline.Count)
            $baseSample.Add($Baseline[$selected])
            $candidateSample.Add($Candidate[$selected])
        }
        $baseMedian = Get-Median $baseSample.ToArray()
        if ($baseMedian -gt 0) { $ratios.Add((Get-Median $candidateSample.ToArray()) / $baseMedian) }
    }
    return [ordered]@{
        Lower95 = Get-Percentile $ratios.ToArray() 0.025
        Upper95 = Get-Percentile $ratios.ToArray() 0.975
        Resamples = 2000
    }
}

function ConvertTo-ElapsedDictionary {
    param([AllowNull()][object]$Map)

    $result = @{}
    if ($null -eq $Map) { return ,$result }
    if ($Map -is [System.Collections.IDictionary]) {
        foreach ($rawKey in $Map.Keys) {
            $key = [string]$rawKey
            if ($result.ContainsKey($key)) { throw "Duplicate repository timing identity: $key" }
            $result[$key] = [double]$Map[$rawKey]
        }
    }
    else {
        foreach ($property in $Map.PSObject.Properties) {
            $key = [string]$property.Name
            if ($result.ContainsKey($key)) { throw "Duplicate repository timing identity: $key" }
            $result[$key] = [double]$property.Value
        }
    }
    return ,$result
}

function Get-PairedBootstrapQuantileRatioInterval {
    param(
        [object[]]$Pairs,
        [double]$Quantile,
        [int]$Seed,
        [int]$Resamples = 10000
    )

    if ($null -eq $Pairs -or $Pairs.Count -lt 2) { return $null }
    $baseline = [double[]]@($Pairs | ForEach-Object { [double]$_.Baseline })
    $candidate = [double[]]@($Pairs | ForEach-Object { [double]$_.Candidate })
    $baselinePoint = Get-Percentile $baseline $Quantile
    $candidatePoint = Get-Percentile $candidate $Quantile
    if ($baselinePoint -le 0 -or [double]::IsNaN($baselinePoint) -or [double]::IsInfinity($baselinePoint)) { return $null }

    $random = New-Object System.Random($Seed)
    $ratios = New-Object 'double[]' $Resamples
    for ($round = 0; $round -lt $Resamples; $round++) {
        $baseSample = New-Object 'double[]' $Pairs.Count
        $candidateSample = New-Object 'double[]' $Pairs.Count
        for ($index = 0; $index -lt $Pairs.Count; $index++) {
            $selected = $random.Next(0, $Pairs.Count)
            $baseSample[$index] = $baseline[$selected]
            $candidateSample[$index] = $candidate[$selected]
        }
        $baseQuantile = Get-Percentile $baseSample $Quantile
        $candidateQuantile = Get-Percentile $candidateSample $Quantile
        if ($baseQuantile -le 0 -or [double]::IsNaN($baseQuantile) -or [double]::IsInfinity($baseQuantile)) { return $null }
        $ratios[$round] = $candidateQuantile / $baseQuantile
    }

    return [ordered]@{
        Statistic = 'CandidateRunWallP95/BaselineRunWallP95'
        Quantile = $Quantile
        PointEstimate = $candidatePoint / $baselinePoint
        Lower95 = Get-Percentile $ratios 0.025
        Upper95 = Get-Percentile $ratios 0.975
        Resamples = $Resamples
        Method = 'paired percentile bootstrap'
    }
}

function Copy-SanitizedSampleArtifacts {
    param(
        [object]$Fixture,
        [object]$Cell,
        [object]$Execution,
        [object]$Precondition,
        [object]$Oracle,
        [object]$PostState,
        [object]$Telemetry,
        [object]$Slot,
        [string]$SampleId,
        [string]$Phase,
        [int]$PairIndex,
        [int]$OrderIndex,
        [string]$RawDirectory
    )

    $sampleOutput = Join-Path (Join-Path (Join-Path $script:OutputRoot 'cells') $Cell.Key) "samples\$SampleId"
    New-Item -ItemType Directory -Path $sampleOutput -Force | Out-Null
    Write-SanitizedText (Join-Path $sampleOutput 'stdout.txt') $Execution.Stdout $Fixture.Root
    Write-SanitizedText (Join-Path $sampleOutput 'stderr.txt') $Execution.Stderr $Fixture.Root

    $reportText = ''
    foreach ($report in @(Get-ChildItem -LiteralPath $Fixture.ScanRoot -Filter 'git_update_report*.md' -File -ErrorAction SilentlyContinue)) {
        $content = Get-Content -Raw -LiteralPath $report.FullName
        Write-SanitizedText (Join-Path $sampleOutput $report.Name) $content $Fixture.Root
        if ($report.Name -eq 'git_update_report.md') { $reportText = $content }
    }

    $commandSummary = $Telemetry.Summary
    if (Test-Path -LiteralPath $Execution.CommandSummaryPath) {
        $rawSummary = Get-Content -Raw -LiteralPath $Execution.CommandSummaryPath
        Write-SanitizedText (Join-Path $sampleOutput 'command-summary.json') $rawSummary $Fixture.Root
        if ($null -eq $commandSummary) { $commandSummary = Get-ReportCommandSummary $reportText }
    }
    else {
        $commandSummary = Get-ReportCommandSummary $reportText
        Write-SanitizedJson (Join-Path $sampleOutput 'command-summary.json') $commandSummary $Fixture.Root
    }

    if ($Execution.DetailedTraceEnabled -and (Test-Path -LiteralPath $Execution.CommandTracePath)) {
        Write-SanitizedText (Join-Path $sampleOutput 'command-trace.jsonl') (Get-Content -Raw -LiteralPath $Execution.CommandTracePath) $Fixture.Root
    }

    Write-SanitizedJson (Join-Path $sampleOutput 'precondition.json') ([ordered]@{
        FixtureGenerationId = $Precondition.FixtureGenerationId
        PreconditionHash = $Precondition.PreconditionHash
        Manifest = $Precondition.Manifest
    }) $Fixture.Root
    Write-SanitizedJson (Join-Path $sampleOutput 'oracle.json') $Oracle $Fixture.Root
    Write-SanitizedJson (Join-Path $sampleOutput 'post-state.json') ([ordered]@{
        SchemaVersion = 1
        CanonicalPostStateHash = $PostState.Hash
        ReportContractHash = $PostState.ReportContractHash
        Manifest = $PostState.Manifest
    }) $Fixture.Root
    Write-SanitizedJson (Join-Path $sampleOutput 'report-contract.json') ([ordered]@{ Hash = $PostState.ReportContractHash; Contract = $PostState.ReportContract }) $Fixture.Root
    Write-SanitizedJson (Join-Path $sampleOutput 'structural-gates.json') $Oracle.StructuralTelemetry $Fixture.Root

    $repoElapsed = if ([string]::IsNullOrWhiteSpace($reportText)) { @{} } else { Get-ReportRepositoryElapsed $reportText $Fixture.ScanRoot }
    $sample = [ordered]@{
        SchemaVersion = 1
        SampleId = $SampleId
        CellKey = $Cell.Key
        Tier = $Cell.Tier
        Scenario = $Cell.Scenario
        Phase = $Phase
        PairIndex = $PairIndex
        ExecutionOrder = $OrderIndex
        BinaryRole = $Slot.Role
        BinaryUnderTest = $Slot.BinaryUnderTest
        CandidateLabel = $Slot.Label
        ExecutableSha256 = $Slot.Sha256
        CommandLine = $Execution.PersistableCommandLine
        Options = [ordered]@{ Workers = $Cell.Workers; GitCommandTimeoutSeconds = $BenchmarkTimeoutSeconds; VerboseReport = $true; Rescan = $true }
        FixtureGenerationId = $Precondition.FixtureGenerationId
        PreconditionHash = $Precondition.PreconditionHash
        CanonicalPostStateHash = $PostState.Hash
        ReportContractHash = $PostState.ReportContractHash
        WallMilliseconds = $Execution.WallMilliseconds
        ExitCode = $Execution.ExitCode
        OraclePassed = $Oracle.Passed
        RepositoryElapsedMilliseconds = $repoElapsed
        CommandSummary = $commandSummary
        TraceEnabled = [bool]$Execution.DetailedTraceEnabled
    }
    Write-SanitizedJson (Join-Path $sampleOutput 'sample.json') $sample $Fixture.Root
    Assert-NoSentinelArtifact $sampleOutput
    return [pscustomobject]$sample
}

function Invoke-OneBenchmarkSample {
    param(
        [object]$Cell,
        [object]$Slot,
        [object]$Golden,
        [string]$SampleId,
        [string]$Phase,
        [int]$PairIndex,
        [int]$OrderIndex,
        [object]$Snapshot
    )

    $fixtureKey = (ConvertTo-Sha256 "$($Cell.Key)|$SampleId").Substring(0, 12)
    $fixtureRoot = Join-Path (Join-Path $script:RunRoot 's') $fixtureKey
    $fixture = $null
    try {
        if ($Snapshot) {
            # The archived configs contain absolute file:// URLs. Restore at the exact golden path.
            $fixture = $Snapshot.Fixture
            $fixtureRoot = $fixture.Root
            Assert-BenchmarkCondition (-not (Test-Path -LiteralPath $fixtureRoot)) 'Timing fixture was not released'
            $null = [IO.Directory]::CreateDirectory($fixtureRoot)
            Invoke-NativeChecked $Snapshot.Tar @('-xf', $Snapshot.Archive, '-C', $fixtureRoot) $script:RunRoot | Out-Null
        }
        else { $fixture = New-ScenarioFixture $Cell $fixtureRoot }
        $precondition = Get-FixturePrecondition $fixture $Cell
        if ($precondition.PreconditionHash -ne $Golden.PreconditionHash) {
            $mismatchOutput = Join-Path (Join-Path (Join-Path $script:OutputRoot 'cells') $Cell.Key) "samples\$SampleId"
            New-Item -ItemType Directory -Path $mismatchOutput -Force | Out-Null
            Write-SanitizedJson (Join-Path $mismatchOutput 'precondition-mismatch.json') ([ordered]@{
                Expected = $Golden.PreconditionHash
                Actual = $precondition.PreconditionHash
                ActualManifest = $precondition.Manifest
            }) $fixture.Root
            throw "Precondition hash mismatch for $SampleId. Expected $($Golden.PreconditionHash), got $($precondition.PreconditionHash)."
        }

        $rawDirectory = Join-Path $fixture.Root 'raw'
        $execution = Invoke-BenchmarkExecutable $fixture $Cell $Slot $rawDirectory
        $postState = Get-CanonicalPostState $fixture $Cell $execution
        $telemetry = Read-BenchmarkCommandTelemetry $execution
        $oracle = Invoke-ScenarioOracle $fixture $Cell $execution $postState $telemetry
        $sample = Copy-SanitizedSampleArtifacts $fixture $Cell $execution $precondition $oracle $postState $telemetry $Slot $SampleId $Phase $PairIndex $OrderIndex $rawDirectory
        if (-not $oracle.Passed) {
            throw "Correctness oracle failed for $SampleId. See persisted oracle.json."
        }
        return $sample
    }
    finally {
        if (-not $KeepTemp -and (Test-Path -LiteralPath $fixtureRoot)) {
            Remove-SafeBenchmarkChild $fixtureRoot
        }
    }
}

function Get-CellStatistics {
    param([object]$Cell, [object[]]$Samples)

    $measured = @($Samples | Where-Object { $_.Phase -eq 'measure' -and $_.OraclePassed })
    $baseline = @($measured | Where-Object { $_.BinaryRole -eq 'baseline' })
    $candidate = @($measured | Where-Object { $_.BinaryRole -eq 'candidate' })
    $baselineByPair = @{}
    $candidateByPair = @{}
    foreach ($sample in $baseline) {
        $pairKey = [int]$sample.PairIndex
        if ($baselineByPair.ContainsKey($pairKey)) { throw "Duplicate baseline PairIndex in $($Cell.Key): $pairKey" }
        $baselineByPair[$pairKey] = $sample
    }
    foreach ($sample in $candidate) {
        $pairKey = [int]$sample.PairIndex
        if ($candidateByPair.ContainsKey($pairKey)) { throw "Duplicate candidate PairIndex in $($Cell.Key): $pairKey" }
        $candidateByPair[$pairKey] = $sample
    }

    $pairedRuns = New-Object System.Collections.Generic.List[object]
    $preconditionPairMismatchCount = 0
    $canonicalPostStateMismatchCount = 0
    foreach ($pairKey in @($baselineByPair.Keys | Sort-Object)) {
        if ($candidateByPair.ContainsKey($pairKey)) {
            if ((Get-ObjectPropertyValue $baselineByPair[$pairKey] 'PreconditionHash') -ne (Get-ObjectPropertyValue $candidateByPair[$pairKey] 'PreconditionHash')) { $preconditionPairMismatchCount++ }
            if ((Get-ObjectPropertyValue $baselineByPair[$pairKey] 'CanonicalPostStateHash') -ne (Get-ObjectPropertyValue $candidateByPair[$pairKey] 'CanonicalPostStateHash')) { $canonicalPostStateMismatchCount++ }
            $pairedRuns.Add([pscustomobject]@{
                PairIndex = $pairKey
                Baseline = [double]$baselineByPair[$pairKey].WallMilliseconds
                Candidate = [double]$candidateByPair[$pairKey].WallMilliseconds
                BaselineSample = $baselineByPair[$pairKey]
                CandidateSample = $candidateByPair[$pairKey]
            })
        }
    }
    $pairingComplete = $pairedRuns.Count -eq $baselineByPair.Count -and $pairedRuns.Count -eq $candidateByPair.Count -and $preconditionPairMismatchCount -eq 0 -and $canonicalPostStateMismatchCount -eq 0
    $pairedBaselineWalls = [double[]]@($pairedRuns | ForEach-Object { $_.Baseline })
    $pairedCandidateWalls = [double[]]@($pairedRuns | ForEach-Object { $_.Candidate })
    $baselineWalls = if ($pairedRuns.Count -gt 0) { $pairedBaselineWalls } else { [double[]]@($baseline | ForEach-Object { $_.WallMilliseconds }) }
    $candidateWalls = if ($pairedRuns.Count -gt 0) { $pairedCandidateWalls } else { [double[]]@($candidate | ForEach-Object { $_.WallMilliseconds }) }
    $baselineMedian = Get-Median $baselineWalls
    $candidateMedian = Get-Median $candidateWalls
    $pairedRelativeDeltas = New-Object System.Collections.Generic.List[double]
    $pairedAbsoluteDeltas = New-Object System.Collections.Generic.List[double]
    foreach ($pair in $pairedRuns) {
        $pairedAbsoluteDeltas.Add($pair.Candidate - $pair.Baseline)
        if ($pair.Baseline -gt 0) {
            $pairedRelativeDeltas.Add(($pair.Candidate - $pair.Baseline) / $pair.Baseline)
        }
    }

    $matchedRepositories = New-Object System.Collections.Generic.List[object]
    $repositoryIdentityMismatchCount = 0
    foreach ($pair in $pairedRuns) {
        $baseMap = ConvertTo-ElapsedDictionary $pair.BaselineSample.RepositoryElapsedMilliseconds
        $candidateMap = ConvertTo-ElapsedDictionary $pair.CandidateSample.RepositoryElapsedMilliseconds
        foreach ($identity in @($baseMap.Keys | Sort-Object)) {
            if ($candidateMap.ContainsKey($identity)) {
                $matchedRepositories.Add([pscustomobject]@{
                    PairIndex = $pair.PairIndex
                    Identity = $identity
                    Baseline = [double]$baseMap[$identity]
                    Candidate = [double]$candidateMap[$identity]
                    Delta = [double]$candidateMap[$identity] - [double]$baseMap[$identity]
                })
            }
            else {
                $repositoryIdentityMismatchCount++
            }
        }
        foreach ($identity in $candidateMap.Keys) {
            if (-not $baseMap.ContainsKey($identity)) { $repositoryIdentityMismatchCount++ }
        }
    }
    $matchedBaselineRepo = [double[]]@($matchedRepositories | ForEach-Object { $_.Baseline })
    $matchedCandidateRepo = [double[]]@($matchedRepositories | ForEach-Object { $_.Candidate })
    $matchedRepoDeltas = [double[]]@($matchedRepositories | ForEach-Object { $_.Delta })
    $runP95Eligible = $pairingComplete -and $pairedRuns.Count -ge 30
    $repoP95Eligible = $pairingComplete -and $matchedRepositories.Count -ge 100 -and $repositoryIdentityMismatchCount -eq 0
    $baselineCv = Get-CoefficientOfVariation $baselineWalls
    $pairedMad = Get-MedianAbsoluteDeviation $pairedRelativeDeltas.ToArray()
    $pairedMedian = Get-Median $pairedRelativeDeltas.ToArray()
    $noiseStatus = 'eligible'
    if ($canonicalPostStateMismatchCount -gt 0) { $noiseStatus = 'inconclusive-canonical-post-state-mismatch' }
    elseif ($preconditionPairMismatchCount -gt 0) { $noiseStatus = 'inconclusive-precondition-pair-mismatch' }
    elseif (-not $pairingComplete) { $noiseStatus = 'inconclusive-incomplete-process-pairs' }
    elseif ($pairedRuns.Count -lt 2) { $noiseStatus = 'inconclusive-sample-floor' }
    elseif ($null -ne $baselineCv -and $baselineCv -gt $MaxBaselineCoefficientOfVariation) { $noiseStatus = 'inconclusive-baseline-cv' }
    elseif ($null -ne $pairedMad -and $pairedMad -gt $MaxPairedRelativeMad) { $noiseStatus = 'inconclusive-paired-mad' }
    elseif ($Cell.Tier -eq 'calibration' -and $null -ne $pairedMedian -and [Math]::Abs($pairedMedian) -gt $MaxBaselinePairedMedian) { $noiseStatus = 'inconclusive-baseline-paired-median' }

    $cellSeed = $RandomSeed
    foreach ($character in $Cell.Key.ToCharArray()) { $cellSeed = (($cellSeed * 31) + [int]$character) -band 0x7fffffff }
    $medianRatioInterval = if ($pairedRuns.Count -ge 2) { Get-PairedBootstrapRatioInterval $pairedBaselineWalls $pairedCandidateWalls ($cellSeed + 17) } else { $null }
    $tailRatioInterval = if ($runP95Eligible) { Get-PairedBootstrapQuantileRatioInterval $pairedRuns.ToArray() 0.95 ($cellSeed + 29) 10000 } else { $null }
    $tailGateStatus = 'not-applicable'
    if ($Cell.Tier -eq 'tail') {
        if ($canonicalPostStateMismatchCount -gt 0) { $tailGateStatus = 'inconclusive-canonical-post-state-mismatch' }
        elseif ($preconditionPairMismatchCount -gt 0) { $tailGateStatus = 'inconclusive-precondition-pair-mismatch' }
        elseif (-not $pairingComplete) { $tailGateStatus = 'inconclusive-incomplete-process-pairs' }
        elseif ($pairedRuns.Count -lt 30) { $tailGateStatus = 'inconclusive-requires-30-pairs' }
        elseif ($noiseStatus -ne 'eligible') { $tailGateStatus = $noiseStatus }
        elseif ($null -eq $tailRatioInterval) { $tailGateStatus = 'inconclusive-bootstrap-unavailable' }
        elseif ($tailRatioInterval.Upper95 -le 1.05) { $tailGateStatus = 'pass' }
        elseif ($tailRatioInterval.Lower95 -gt 1.05) { $tailGateStatus = 'fail-tail-regression' }
        else { $tailGateStatus = 'inconclusive-ci-overlaps-1.05' }
    }
    $comparisonStatus = if ($Cell.Tier -eq 'tail') { $tailGateStatus } else { $noiseStatus }

    return [ordered]@{
        SchemaVersion = 1
        CellKey = $Cell.Key
        SampleScope = $Cell.Tier
        ValidMeasuredSampleCount = $measured.Count
        BaselineSampleCount = $baseline.Count
        CandidateSampleCount = $candidate.Count
        CompleteProcessPairCount = $pairedRuns.Count
        ProcessPairingComplete = $pairingComplete
        PreconditionPairMismatchCount = $preconditionPairMismatchCount
        CanonicalPostStateMismatchCount = $canonicalPostStateMismatchCount
        RunWallMedian = [ordered]@{ BaselineMilliseconds = $baselineMedian; CandidateMilliseconds = $candidateMedian }
        RunWallMad = [ordered]@{ BaselineMilliseconds = Get-MedianAbsoluteDeviation $baselineWalls; CandidateMilliseconds = Get-MedianAbsoluteDeviation $candidateWalls }
        RunWallP95 = if ($runP95Eligible) { [ordered]@{ BaselineMilliseconds = Get-Percentile $pairedBaselineWalls 0.95; CandidateMilliseconds = Get-Percentile $pairedCandidateWalls 0.95 } } else { $null }
        RunWallP95Eligibility = if ($runP95Eligible) { 'eligible' } else { 'inconclusive-requires-30-paired-process-samples' }
        CandidateToBaselineP95RatioConfidenceInterval95 = $tailRatioInterval
        TailRegressionThresholdRatio = 1.05
        TailGateStatus = $tailGateStatus
        RepoElapsedP95 = if ($repoP95Eligible) { [ordered]@{
            BaselineMilliseconds = Get-Percentile $matchedBaselineRepo 0.95
            CandidateMilliseconds = Get-Percentile $matchedCandidateRepo 0.95
            MatchedObservationCount = $matchedRepositories.Count
        } } else { $null }
        RepoElapsedP95Eligibility = if ($repoP95Eligible) { 'eligible' } elseif ($repositoryIdentityMismatchCount -gt 0) { 'inconclusive-repository-identity-mismatch' } else { 'inconclusive-requires-100-identity-matched-observations' }
        MatchedRepositoryObservationCount = $matchedRepositories.Count
        RepositoryIdentityMismatchCount = $repositoryIdentityMismatchCount
        PairedRepoDeltaP95 = if ($repoP95Eligible) { Get-Percentile $matchedRepoDeltas 0.95 } else { $null }
        PairedRepoDeltaP95Eligibility = if ($repoP95Eligible) { 'eligible' } elseif ($repositoryIdentityMismatchCount -gt 0) { 'inconclusive-repository-identity-mismatch' } else { 'inconclusive-requires-100-identity-matched-observations' }
        BaselineCoefficientOfVariation = $baselineCv
        PairedRelativeDeltaMad = $pairedMad
        PairedRelativeDeltaMedian = $pairedMedian
        PairedAbsoluteDeltaP95Milliseconds = if ($pairedAbsoluteDeltas.Count -ge 30) { Get-Percentile $pairedAbsoluteDeltas.ToArray() 0.95 } else { $null }
        CandidateToBaselineMedianRatioConfidenceInterval95 = $medianRatioInterval
        ComparisonStatus = $comparisonStatus
        NoiseLimits = [ordered]@{
            MaxBaselineCoefficientOfVariation = $MaxBaselineCoefficientOfVariation
            MaxPairedRelativeMad = $MaxPairedRelativeMad
            MaxBaselinePairedMedian = $MaxBaselinePairedMedian
        }
    }
}

function Test-BenchmarkStatistics {
    $cell = New-Cell 'tail' 'U0' 4 1 8 0 30 $true
    $samples = New-Object System.Collections.Generic.List[object]
    for ($pair = 0; $pair -lt 30; $pair++) {
        $baselineRepos = @{}
        $candidateRepos = @{}
        for ($repository = 0; $repository -lt 4; $repository++) {
            $identity = "repo-$repository"
            $baselineRepos[$identity] = 10.0 + $repository + ($pair % 3)
            $candidateRepos[$identity] = $baselineRepos[$identity] + 5.0
        }
        $baselineWall = 100.0 + ($pair % 5)
        $samples.Add([pscustomobject]@{ Phase = 'measure'; OraclePassed = $true; BinaryRole = 'baseline'; PairIndex = $pair; PreconditionHash = 'precondition'; CanonicalPostStateHash = 'post-state'; WallMilliseconds = $baselineWall; RepositoryElapsedMilliseconds = $baselineRepos })
        $samples.Add([pscustomobject]@{ Phase = 'measure'; OraclePassed = $true; BinaryRole = 'candidate'; PairIndex = $pair; PreconditionHash = 'precondition'; CanonicalPostStateHash = 'post-state'; WallMilliseconds = $baselineWall * 1.04; RepositoryElapsedMilliseconds = $candidateRepos })
    }
    $passing = Get-CellStatistics $cell $samples.ToArray()
    Assert-BenchmarkCondition ($passing.CompleteProcessPairCount -eq 30 -and $passing.ProcessPairingComplete) 'Statistics self-test did not preserve 30 complete process pairs.'
    Assert-BenchmarkCondition ($passing.MatchedRepositoryObservationCount -eq 120 -and $passing.RepositoryIdentityMismatchCount -eq 0) 'Statistics self-test did not preserve 120 repository identities.'
    Assert-BenchmarkCondition ($null -ne $passing.RepoElapsedP95 -and $passing.PairedRepoDeltaP95 -eq 5.0) 'Statistics self-test did not produce separate repository p95 and paired delta p95.'
    Assert-BenchmarkCondition ($passing.TailGateStatus -eq 'pass' -and $passing.CandidateToBaselineP95RatioConfidenceInterval95.Upper95 -le 1.05) 'Statistics self-test expected a passing +5% tail gate.'

    $regressionSamples = New-Object System.Collections.Generic.List[object]
    foreach ($sample in $samples) {
        if ($sample.BinaryRole -eq 'candidate') {
            $matchingBaseline = 100.0 + ([int]$sample.PairIndex % 5)
            $regressionSamples.Add([pscustomobject]@{ Phase = 'measure'; OraclePassed = $true; BinaryRole = 'candidate'; PairIndex = $sample.PairIndex; PreconditionHash = 'precondition'; CanonicalPostStateHash = 'post-state'; WallMilliseconds = $matchingBaseline * 1.10; RepositoryElapsedMilliseconds = $sample.RepositoryElapsedMilliseconds })
        }
        else {
            $regressionSamples.Add($sample)
        }
    }
    $failing = Get-CellStatistics $cell $regressionSamples.ToArray()
    Assert-BenchmarkCondition ($failing.TailGateStatus -eq 'fail-tail-regression' -and $failing.CandidateToBaselineP95RatioConfidenceInterval95.Lower95 -gt 1.05) 'Statistics self-test expected a supported >5% tail regression.'

    [void]$regressionSamples.RemoveAt($regressionSamples.Count - 1)
    $incomplete = Get-CellStatistics $cell $regressionSamples.ToArray()
    Assert-BenchmarkCondition ($incomplete.TailGateStatus -eq 'inconclusive-incomplete-process-pairs') 'Statistics self-test expected incomplete pairing to be inconclusive.'

    $postStateMismatchSamples = New-Object System.Collections.Generic.List[object]
    foreach ($sample in $samples) {
        if ($sample.BinaryRole -eq 'candidate' -and $sample.PairIndex -eq 0) {
            $postStateMismatchSamples.Add([pscustomobject]@{ Phase = $sample.Phase; OraclePassed = $sample.OraclePassed; BinaryRole = $sample.BinaryRole; PairIndex = $sample.PairIndex; PreconditionHash = $sample.PreconditionHash; CanonicalPostStateHash = 'different'; WallMilliseconds = $sample.WallMilliseconds; RepositoryElapsedMilliseconds = $sample.RepositoryElapsedMilliseconds })
        }
        else { $postStateMismatchSamples.Add($sample) }
    }
    $postStateMismatch = Get-CellStatistics $cell $postStateMismatchSamples.ToArray()
    Assert-BenchmarkCondition ($postStateMismatch.CanonicalPostStateMismatchCount -eq 1 -and $postStateMismatch.TailGateStatus -eq 'inconclusive-canonical-post-state-mismatch') 'Statistics self-test did not invalidate timing on canonical post-state mismatch.'
}

function Test-BenchmarkOracleContracts {
    $fixture = [pscustomobject]@{
        ScanRoot = 'C:\fixture\scan'
        ExpectedInventoryCount = 1
    }
    $cell = New-Cell 'custom' 'U0' 1 1 1 0 1 $false
    $execution = [pscustomobject]@{ BinaryUnderTest = 'baseline'; ExitCode = 0 }
    $categories = [ordered]@{
        inventory = 0; fetch = 1; 'ref-snapshot' = 3; 'branch-update' = 0; 'commit-log' = 0; worktree = 5
        'submodule-sync' = 0; 'submodule-update' = 0; 'submodule-status' = 0
        'submodule-fetch' = 0; 'lock-cleanup' = 0; 'maintenance-fallback' = 0
    }
    $trace = @(
        [pscustomobject]@{ Category = 'fetch'; Command = 'git fetch --all --prune'; WorkingDirectory = 'C:\fixture\scan\repo' }
    )
    $summary = [pscustomobject]@{ AppGitInvocationCount = 9 }
    $telemetry = [pscustomobject]@{
        Summary = $summary; Categories = $categories; Outcomes = [ordered]@{ success = 9 }
        IsExactRunnerInventorySummary = $true; SummaryErrors = @(); Trace = $trace
        TraceAvailable = $true; TraceSchemaValid = $true; TraceErrors = @()
    }
    $postState = [pscustomobject]@{ Manifest = [ordered]@{ Repositories = @([ordered]@{ Submodules = @() }) } }
    $passing = Get-BenchmarkStructuralAssessment $fixture $cell $execution $telemetry $postState
    Assert-BenchmarkCondition $passing.Passed 'Structural oracle self-test rejected an optimized U0 trace.'

    $badTrace = @($trace) + [pscustomobject]@{ Category = 'ref-snapshot'; Command = 'git rev-parse refs/heads/main'; WorkingDirectory = 'C:\fixture\scan\repo' }
    $badTelemetry = [pscustomobject]@{
        Summary = $summary; Categories = $categories; Outcomes = [ordered]@{ success = 11 }
        IsExactRunnerInventorySummary = $true; SummaryErrors = @(); Trace = $badTrace
        TraceAvailable = $true; TraceSchemaValid = $true; TraceErrors = @()
    }
    $failing = Get-BenchmarkStructuralAssessment $fixture $cell $execution $badTelemetry $postState
    Assert-BenchmarkCondition (-not $failing.Passed -and @($failing.Checks | Where-Object { $_.Name -eq 'branch-specific-local-rev-parse' -and -not $_.Passed }).Count -eq 1) 'Structural oracle self-test did not block branch-specific rev-parse.'

    $timingCell = New-Cell 'median' 'U0' 1 1 1 0 1 $true
    $candidateExecution = [pscustomobject]@{ BinaryUnderTest = 'candidate'; ExitCode = 0 }
    $timingPassing = Get-BenchmarkStructuralAssessment $fixture $timingCell $candidateExecution $telemetry $postState
    Assert-BenchmarkCondition $timingPassing.Passed 'Timing command-bound self-test rejected an in-budget candidate summary.'
    $badTimingCategories = [ordered]@{}
    foreach ($name in $categories.Keys) { $badTimingCategories[$name] = $categories[$name] }
    $badTimingCategories['branch-update'] = 1
    $badTimingTelemetry = [pscustomobject]@{
        Summary = [pscustomobject]@{ AppGitInvocationCount = 10 }; Categories = $badTimingCategories; Outcomes = [ordered]@{ success = 10 }
        IsExactRunnerInventorySummary = $true; SummaryErrors = @(); Trace = @()
        TraceAvailable = $false; TraceSchemaValid = $false; TraceErrors = @()
    }
    $timingFailing = Get-BenchmarkStructuralAssessment $fixture $timingCell $candidateExecution $badTimingTelemetry $postState
    Assert-BenchmarkCondition (-not $timingFailing.Passed) 'Timing command-bound self-test did not block a branch-update regression.'

    $pairCell = New-Cell 'median' 'U0' 1 1 1 0 1 $true
    $baselineSample = [pscustomobject]@{ SampleId = 'baseline'; BinaryRole = 'baseline'; PreconditionHash = 'pre'; CanonicalPostStateHash = 'post'; ReportContractHash = 'report' }
    $candidateSample = [pscustomobject]@{ SampleId = 'candidate'; BinaryRole = 'candidate'; PreconditionHash = 'pre'; CanonicalPostStateHash = 'post'; ReportContractHash = 'report' }
    $parity = Get-BenchmarkPairParity $pairCell 'measure' 0 @($baselineSample, $candidateSample)
    Assert-BenchmarkCondition $parity.TimingEligible 'Pair parity self-test rejected identical canonical post-state hashes.'
    $candidateSample.CanonicalPostStateHash = 'different'
    $parityMismatch = Get-BenchmarkPairParity $pairCell 'measure' 0 @($baselineSample, $candidateSample)
    Assert-BenchmarkCondition (-not $parityMismatch.TimingEligible -and -not $parityMismatch.CanonicalPostStateParity) 'Pair parity self-test did not reject a canonical post-state mismatch.'

    $reportFixture = [pscustomobject]@{ ScanRoot = 'C:\fixture\scan' }
    $reportExecution = [pscustomobject]@{ ExitCode = 1 }
    $failureIcon = [char]0x274c
    $reportText = "# Git Update Report`n`n## Run Summary`n- Total Repositories: 1`n- Successful Repositories: 0`n- Failed Repositories: 1`n- Total New Commits: 0`n`n## Worker Execution Details`n#### missing`n- Repository Path: ``C:\fixture\scan\missing```n`n## Repository Result Notes`n## $failureIcon missing`n**FAILED**`n``` `nFetch failed after retries:`nfatal: repository not found`n``` `n"
    $reportContract = Get-ReportContract $reportFixture $reportExecution $reportText 2
    Assert-BenchmarkCondition (@($reportContract.Manifest.RepositoryResults).Count -eq 1 -and $reportContract.Manifest.RepositoryResults[0].DiagnosticCategory -eq 'RemoteNotFoundOrNoAccess' -and $reportContract.Manifest.RepositoryResults[0].Severity -eq 'Error') 'Report semantic contract self-test did not preserve failure category and severity.'

    $successIcon = [char]0x2705
    $orderedReportText = "# Git Update Report`n`n## Run Summary`n- Total Repositories: 2`n- Successful Repositories: 2`n- Failed Repositories: 0`n- Total New Commits: 0`n`n## Worker Execution Details`n#### alpha`n- Repository Path: ``C:\fixture\scan\alpha```n#### beta`n- Repository Path: ``C:\fixture\scan\beta```n`n## Repository Result Notes`n## $successIcon alpha`n`n## $successIcon beta`n"
    $reversedReportText = "# Git Update Report`n`n## Run Summary`n- Total Repositories: 2`n- Successful Repositories: 2`n- Failed Repositories: 0`n- Total New Commits: 0`n`n## Worker Execution Details`n#### alpha`n- Repository Path: ``C:\fixture\scan\alpha```n#### beta`n- Repository Path: ``C:\fixture\scan\beta```n`n## Repository Result Notes`n## $successIcon beta`n`n## $successIcon alpha`n"
    $orderedReportContract = Get-ReportContract $reportFixture ([pscustomobject]@{ ExitCode = 0 }) $orderedReportText 2
    $reversedReportContract = Get-ReportContract $reportFixture ([pscustomobject]@{ ExitCode = 0 }) $reversedReportText 2
    $resultIdentities = @($reversedReportContract.Manifest.RepositoryResults | ForEach-Object { $_['Identity'] })
    Assert-BenchmarkCondition (($resultIdentities -join ',') -eq 'alpha,beta') 'Report semantic contract self-test did not canonicalize ordered dictionary results by repository identity.'
    Assert-BenchmarkCondition ($orderedReportContract.Hash -eq $reversedReportContract.Hash) 'Report semantic contract hash changed when only parallel repository completion order changed.'
}

function Get-BenchmarkPairParity {
    param([object]$Cell, [string]$Phase, [int]$PairIndex, [object[]]$PairSamples)

    $baseline = @($PairSamples | Where-Object { $_.BinaryRole -eq 'baseline' })
    $candidate = @($PairSamples | Where-Object { $_.BinaryRole -eq 'candidate' })
    $complete = $baseline.Count -eq 1 -and $candidate.Count -eq 1
    $samePrecondition = $complete -and $baseline[0].PreconditionHash -eq $candidate[0].PreconditionHash
    $samePostState = $complete -and $baseline[0].CanonicalPostStateHash -eq $candidate[0].CanonicalPostStateHash
    return [ordered]@{
        SchemaVersion = 1
        CellKey = $Cell.Key
        Phase = $Phase
        PairIndex = $PairIndex
        Complete = $complete
        SamePreconditionHash = $samePrecondition
        CanonicalPostStateParity = $samePostState
        TimingEligible = $complete -and $samePrecondition -and $samePostState
        Baseline = if ($baseline.Count -eq 1) { [ordered]@{ SampleId = $baseline[0].SampleId; PreconditionHash = $baseline[0].PreconditionHash; CanonicalPostStateHash = $baseline[0].CanonicalPostStateHash; ReportContractHash = $baseline[0].ReportContractHash } } else { $null }
        Candidate = if ($candidate.Count -eq 1) { [ordered]@{ SampleId = $candidate[0].SampleId; PreconditionHash = $candidate[0].PreconditionHash; CanonicalPostStateHash = $candidate[0].CanonicalPostStateHash; ReportContractHash = $candidate[0].ReportContractHash } } else { $null }
    }
}

function Write-AndAssertBenchmarkPairParity {
    param([object]$Cell, [string]$Phase, [int]$PairIndex, [object[]]$PairSamples, [string]$CellOutput)

    $parity = Get-BenchmarkPairParity $Cell $Phase $PairIndex $PairSamples
    $parityDirectory = Join-Path $CellOutput 'pair-parity'
    New-Item -ItemType Directory -Path $parityDirectory -Force | Out-Null
    $parityPath = Join-Path $parityDirectory ('{0}-p{1:D3}.json' -f $Phase, $PairIndex)
    Write-SanitizedJson $parityPath $parity
    Assert-BenchmarkCondition $parity.TimingEligible "Canonical post-state parity failed for $($Cell.Key) $Phase pair $PairIndex; timing is invalid. See $parityPath."
    return $parity
}

function Invoke-BenchmarkCell {
    param([object]$Cell, [object[]]$ResolvedExecutables)

    Write-Host "Materializing golden fixture: $($Cell.Key)"
    $goldenKey = (ConvertTo-Sha256 $Cell.Key).Substring(0, 12)
    $goldenRoot = Join-Path (Join-Path $script:RunRoot 'g') $goldenKey
    $goldenFixture = New-ScenarioFixture $Cell $goldenRoot
    $golden = Get-FixturePrecondition $goldenFixture $Cell
    $cellOutput = Join-Path (Join-Path $script:OutputRoot 'cells') $Cell.Key
    New-Item -ItemType Directory -Path $cellOutput -Force | Out-Null
    Write-SanitizedJson (Join-Path $cellOutput 'scenario-manifest.json') ([ordered]@{
        Cell = $Cell
        FixtureGenerationId = $golden.FixtureGenerationId
        PreconditionHash = $golden.PreconditionHash
        Precondition = $golden.Manifest
    }) $goldenFixture.Root

    $slots = @(Get-ExecutionSlots $Cell $ResolvedExecutables)
    $snapshot = $null
    if ($SnapshotTimingFixtures -and -not $KeepTemp -and $Cell.Tier -in @('median','calibration','tail')) {
        $tar = (Get-Command tar.exe -CommandType Application | Select-Object -First 1).Source
        $archive = Join-Path $script:RunRoot "$goldenKey.tar"
        Invoke-NativeChecked $tar @('-cf', $archive, '-C', $goldenRoot, '.') $script:RunRoot | Out-Null
        $snapshot = [pscustomobject]@{ Fixture = $goldenFixture; Archive = $archive; Tar = $tar }
        Remove-SafeBenchmarkChild $goldenRoot
    }
    $samples = New-Object System.Collections.Generic.List[object]
    $cellSeed = $RandomSeed
    foreach ($character in $Cell.Key.ToCharArray()) { $cellSeed = (($cellSeed * 31) + [int]$character) -band 0x7fffffff }
    $random = New-Object System.Random($cellSeed)
    $totalPairs = $Cell.Warmups + $Cell.Measures
    for ($iteration = 0; $iteration -lt $totalPairs; $iteration++) {
        $phase = if ($iteration -lt $Cell.Warmups) { 'warmup' } else { 'measure' }
        $pairIndex = if ($phase -eq 'warmup') { $iteration } else { $iteration - $Cell.Warmups }
        $order = @($slots)
        if ($order.Count -eq 2 -and $random.Next(0, 2) -eq 1) { [array]::Reverse($order) }
        $pairSamples = New-Object System.Collections.Generic.List[object]
        for ($orderIndex = 0; $orderIndex -lt $order.Count; $orderIndex++) {
            $slot = $order[$orderIndex]
            $sampleId = '{0}-p{1:D3}-o{2}-{3}' -f $phase, $pairIndex, $orderIndex, $slot.Role
            Write-Host "  Running $sampleId ($($slot.Label))"
            $sample = Invoke-OneBenchmarkSample $Cell $slot $golden $sampleId $phase $pairIndex $orderIndex $snapshot
            $samples.Add($sample)
            $pairSamples.Add($sample)
        }
        if ($order.Count -eq 2) {
            [void](Write-AndAssertBenchmarkPairParity $Cell $phase $pairIndex $pairSamples.ToArray() $cellOutput)
        }
    }

    $statistics = Get-CellStatistics $Cell $samples.ToArray()
    Write-SanitizedJson (Join-Path $cellOutput 'result.json') ([ordered]@{
        SchemaVersion = 1
        Cell = $Cell
        FixtureGenerationId = $golden.FixtureGenerationId
        PreconditionHash = $golden.PreconditionHash
        PairParityRequired = $slots.Count -eq 2
        Samples = $samples.ToArray()
        Statistics = $statistics
    }) $goldenFixture.Root
    Assert-NoSentinelArtifact $cellOutput
    if ($snapshot) { Remove-Item -LiteralPath $snapshot.Archive }
    if (-not $KeepTemp) { Remove-SafeBenchmarkChild $goldenRoot }
    return [pscustomobject]@{ CellKey = $Cell.Key; Statistics = $statistics; SampleCount = $samples.Count; PairParityRequired = $slots.Count -eq 2; PairParityArtifactCount = if ($slots.Count -eq 2) { $totalPairs } else { 0 } }
}

function Get-ToolOutput {
    param([string]$File, [string[]]$Arguments)
    try { return Invoke-NativeChecked $File $Arguments $script:RepoRoot }
    catch { return "unavailable: $($_.Exception.Message)" }
}

function Get-EnvironmentManifest {
    $os = $null
    $computer = $null
    $volumes = @()
    try { $os = Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber, TotalVisibleMemorySize, FreePhysicalMemory }
    catch { $os = [ordered]@{ Error = $_.Exception.Message } }
    try { $computer = Get-CimInstance Win32_ComputerSystem | Select-Object Manufacturer, Model, NumberOfLogicalProcessors, TotalPhysicalMemory }
    catch { $computer = [ordered]@{ Error = $_.Exception.Message } }
    try { $volumes = @(Get-Volume | Select-Object DriveLetter, FileSystem, DriveType, HealthStatus, Size, SizeRemaining) }
    catch { $volumes = @([ordered]@{ Error = $_.Exception.Message }) }
    return [ordered]@{
        CapturedAt = [DateTimeOffset]::Now.ToString('o')
        PowerShellVersion = $PSVersionTable.PSVersion.ToString()
        DotnetInfo = Get-ToolOutput 'dotnet' @('--info')
        GitVersion = Get-ToolOutput 'git' @('--version')
        OperatingSystem = $os
        ComputerSystem = $computer
        Volumes = $volumes
        DefenderOrIndexingState = 'not-controlled; record externally for paired dedicated-hardware samples'
        GitIsolation = [ordered]@{
            TemporaryHome = $true
            TemporaryXdgConfigHome = $true
            GitConfigNoSystem = $true
            GitAttributesNoSystem = $true
            ControlledGlobalConfig = $true
            EmptyHooksAndTemplates = $true
        }
    }
}

$cells = @(Resolve-BenchmarkCells)
Assert-BenchmarkCondition ($cells.Count -gt 0) 'No benchmark cells were resolved.'
Assert-BenchmarkCondition ($Executable.Count -le 2) 'At most two executable inputs are supported (baseline and candidate).'
$plannedRuns = Show-ResolvedPlan $cells

if ($Scenario -contains 'Release' -and $Executable.Count -eq 2) {
    $byTier = @{}
    foreach ($cell in $cells) {
        if (-not $byTier.ContainsKey($cell.Tier)) { $byTier[$cell.Tier] = 0 }
        $byTier[$cell.Tier] += ($cell.Warmups + $cell.Measures) * (Get-ExecutionSlotCount $cell)
    }
    Assert-BenchmarkCondition ($byTier['correctness'] -eq 30) "Release correctness plan drifted from 30 runs: $($byTier['correctness'])"
    Assert-BenchmarkCondition ($byTier['calibration'] -eq 48) "Release calibration plan drifted from 48 runs: $($byTier['calibration'])"
    Assert-BenchmarkCondition ($byTier['median'] -eq 360) "Release median plan drifted from 360 runs: $($byTier['median'])"
    Assert-BenchmarkCondition ($byTier['tail'] -le 128) "Release tail plan exceeded 128 runs: $($byTier['tail'])"
}

if ($StatisticsSelfTest) {
    Test-BenchmarkStatistics
    Test-BenchmarkOracleContracts
    Write-Host 'Statistics/oracle self-test passed: paired p95, canonical post-state parity, report semantics, structural trace gates, and timing command bounds.'
    return
}

if ($DryRun) {
    Write-Host 'Dry run complete; no fixture, output directory, or executable was touched.'
    return
}

$resolvedExecutables = New-Object System.Collections.Generic.List[object]
foreach ($value in $Executable) {
    $path = Resolve-ExecutablePath $value
    $resolvedExecutables.Add([pscustomobject]@{ Path = $path; Sha256 = Get-FileSha256 $path })
}

$script:RunRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("MyGitPullerBench-" + [Guid]::NewGuid().ToString('N'))
$script:RunRoot = Assert-SafeBenchmarkRoot $script:RunRoot
New-Item -ItemType Directory -Path $script:RunRoot -Force | Out-Null
$outputBase = [System.IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $outputBase -Force | Out-Null
$runName = 'run-{0}-{1}' -f [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'), ([Guid]::NewGuid().ToString('N').Substring(0, 8))
$script:OutputRoot = Join-Path $outputBase $runName
New-Item -ItemType Directory -Path $script:OutputRoot -Force | Out-Null

$script:TrackedStateBefore = Get-ToolOutput 'git' @('-C', $script:RepoRoot, 'status', '--porcelain=v1', '--untracked-files=no')
$runSucceeded = $false
try {
    Test-HostileInheritedGitEnvironmentIsolation
    if (@($cells | Where-Object { $_.Scenario -eq 'F1' }).Count -gt 0) { Build-RemoteHelper }
    $commitSha = Get-ToolOutput 'git' @('-C', $script:RepoRoot, 'rev-parse', 'HEAD')
    $runManifest = [ordered]@{
        SchemaVersion = 1
        CreatedAt = [DateTimeOffset]::Now.ToString('o')
        CommitSha = $commitSha
        CandidateLabel = $CandidateLabel
        RandomSeed = $RandomSeed
        PlannedCliProcessRunCount = $plannedRuns
        HostileInheritedEnvironmentSelfTestPassed = $script:HostileEnvironmentSelfTestPassed
        TraceCommands = [bool]$TraceCommands
        SnapshotTimingFixtures = [bool]$SnapshotTimingFixtures
        DetailedTracePolicy = 'automatic for correctness/custom; opt-in elsewhere'
        CanonicalPostStateParityRequiredForPairs = $true
        Thresholds = [ordered]@{
            MaxBaselineCoefficientOfVariation = $MaxBaselineCoefficientOfVariation
            MaxPairedRelativeMad = $MaxPairedRelativeMad
            MaxBaselinePairedMedian = $MaxBaselinePairedMedian
        }
        Executables = @($resolvedExecutables | ForEach-Object { [ordered]@{ Sha256 = $_.Sha256; FileName = [IO.Path]::GetFileName($_.Path) } })
        Cells = $cells
    }
    Write-SanitizedJson (Join-Path $script:OutputRoot 'run-manifest.json') $runManifest
    Write-SanitizedJson (Join-Path $script:OutputRoot 'environment.json') (Get-EnvironmentManifest)

    $cellResults = New-Object System.Collections.Generic.List[object]
    $releaseCandidateUnlocked = -not ($Scenario -contains 'Release')
    foreach ($cell in $cells) {
        if (-not $releaseCandidateUnlocked -and $cell.Tier -ne 'calibration') {
            $calibrationResults = @($cellResults | Where-Object { $_.Statistics.SampleScope -eq 'calibration' })
            $calibrationFailures = @($calibrationResults | Where-Object { $_.Statistics.ComparisonStatus -ne 'eligible' })
            Assert-BenchmarkCondition ($calibrationResults.Count -eq 2 -and $calibrationFailures.Count -eq 0) 'Release candidate execution is blocked because baseline-versus-baseline calibration is incomplete or outside the frozen noise budget.'
            $releaseCandidateUnlocked = $true
        }
        $cellResults.Add((Invoke-BenchmarkCell $cell $resolvedExecutables.ToArray()))
    }
    Write-SanitizedJson (Join-Path $script:OutputRoot 'benchmark-result.json') ([ordered]@{
        SchemaVersion = 1
        Manifest = $runManifest
        Cells = $cellResults.ToArray()
    })
    Assert-NoSentinelArtifact $script:OutputRoot

    $trackedStateAfter = Get-ToolOutput 'git' @('-C', $script:RepoRoot, 'status', '--porcelain=v1', '--untracked-files=no')
    if ($trackedStateAfter -ne $script:TrackedStateBefore) {
        $beforeEntries = @($script:TrackedStateBefore -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $afterEntries = @($trackedStateAfter -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $changedEntries = @(Compare-Object -ReferenceObject $beforeEntries -DifferenceObject $afterEntries | ForEach-Object {
            '{0}: {1}' -f $(if ($_.SideIndicator -eq '<=') { 'before' } else { 'after' }), $_.InputObject
        })
        throw "Tracked workspace state changed while the benchmark was running. Differences: $($changedEntries -join ' | ')"
    }
    $runSucceeded = $true
    Write-Host "Benchmark complete: $($script:OutputRoot)"
}
finally {
    if (-not $KeepTemp -and $null -ne $script:RunRoot -and (Test-Path -LiteralPath $script:RunRoot)) {
        Remove-SafeBenchmarkRoot $script:RunRoot
    }
    elseif ($KeepTemp -and $null -ne $script:RunRoot) {
        Write-Warning "Temporary fixture retained at $($script:RunRoot). It can contain unsanitized sentinel credentials and must be protected."
    }
    if (-not $runSucceeded) {
        Write-Warning "Benchmark did not complete. Sanitized artifacts, if any, are at $($script:OutputRoot)."
    }
}
