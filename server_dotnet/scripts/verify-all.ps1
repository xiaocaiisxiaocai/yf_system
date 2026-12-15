#Requires -Version 5.1
<#
.SYNOPSIS
    Runs the local, non-browser verification gates for YF System.

.DESCRIPTION
    The script is cwd-independent and writes one immutable run directory below
    .artifacts/tests/verify-all (override with -OutputRoot or the
    YF_VERIFY_ALL_OUTPUT_ROOT environment variable; the parameter wins).
    It never reads appsettings.Local.json or user
    secrets.  Database-backed .NET tests and the HTTP contract suite run only
    when the caller explicitly supplies a local YF_TEST_DATABASE_URL.

    Full database and HTTP coverage is required by default. Use -AllowSkips to
    run the available non-database gates when YF_TEST_DATABASE_URL is absent,
    or together with -SkipHttp for an explicitly partial run. The real MySQL
    maintenance suite is opt-in with -IncludeMaintenance. Browser automation
    is intentionally not part of this script.

    CI runs the gates as parallel jobs: -Part dotnet (optionally one
    -TestShard i/n of the .NET tests, see scripts/test-shards.py), -Part http
    and -Part web, which CI splits into -Part web-check (script self-tests,
    lint, build) and -Part web-test -TestShard i/n (one shard of the unit tests). Steps outside the selected part are reported as skipped and
    do not count against full coverage; the default -Part all runs everything.
#>
[CmdletBinding()]
param(
    [switch]$SkipHttp,
    [switch]$IncludeMaintenance,
    [switch]$AllowSkips,
    [switch]$SelfTestNpmCiPreflight,
    [string]$OutputRoot,
    [ValidateSet('all', 'dotnet', 'http', 'web', 'web-check', 'web-test')][string]$Part = 'all',
    # i/n: run only shard i of n of the .NET tests (-Part dotnet) or of the web unit tests (-Part web-test).
    [ValidatePattern('^[1-9][0-9]*/[1-9][0-9]*$')][string]$TestShard
)

$ErrorActionPreference = 'Stop'
Import-Module Microsoft.PowerShell.Utility -ErrorAction Stop

if ($TestShard -and $Part -notin @('dotnet', 'web-test')) {
    Write-Error '-TestShard requires -Part dotnet or -Part web-test.'
    exit 1
}
if ($Part -eq 'web-test' -and -not $TestShard) {
    Write-Error '-Part web-test requires -TestShard i/n.'
    exit 1
}

function Test-Part {
    param([Parameter(Mandatory = $true)][string[]]$Parts)
    return $Part -eq 'all' -or $Parts -contains $Part
}

$scriptFile = [IO.Path]::GetFullPath($MyInvocation.MyCommand.Path)
$scriptDirectory = Split-Path -Parent $scriptFile
$serverRoot = [IO.Path]::GetFullPath((Join-Path $scriptDirectory '..'))
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $serverRoot '..'))
$webRoot = Join-Path $repositoryRoot 'web'
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = $env:YF_VERIFY_ALL_OUTPUT_ROOT
}
$artifactRoot = if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    Join-Path $repositoryRoot '.artifacts/tests/verify-all'
} else {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
}

New-Item -ItemType Directory -Path $artifactRoot -Force | Out-Null
$runId = '{0}-{1}' -f ([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff')), ([Guid]::NewGuid().ToString('N').Substring(0, 8))
$runRoot = Join-Path $artifactRoot $runId
New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
$reportPath = Join-Path $runRoot 'summary.json'

$script:Results = New-Object 'System.Collections.Generic.List[object]'
$script:PlanNames = @(
    'openapi-update-guard',
    'database-configuration',
    'dotnet-sdk',
    'dotnet-tool-restore',
    'restore-api',
    'restore-testhost',
    'restore-tests',
    'build-api',
    'build-testhost',
    'build-tests',
    'dotnet-test',
    'ef-model-check',
    'http-isolated',
    'http-audit-contracts',
    'http-signalr-contracts',
    'maintenance',
    'python-script-self-tests',
    'npm-ci-native-binding-preflight',
    'npm-ci',
    'npm-lint',
    'npm-test',
    'npm-test-precompression',
    'npm-build'
)
$script:RedactionValues = New-Object 'System.Collections.Generic.List[string]'
$script:DotnetSdkVersion = $null
$script:TestSummary = $null
$script:TestResultsPath = Join-Path $runRoot 'dotnet-test.trx'
$script:DatabaseMode = $null
$script:FailureMessage = $null
$script:ExitCode = 0

function Add-RedactionValue {
    param([AllowNull()][string]$Value)

    if (-not [string]::IsNullOrEmpty($Value) -and -not $script:RedactionValues.Contains($Value)) {
        [void]$script:RedactionValues.Add($Value)
    }
}

function Protect-Text {
    param([AllowNull()][string]$Text)

    if ($null -eq $Text) { return '' }
    $protected = $Text
    foreach ($value in $script:RedactionValues) {
        if (-not [string]::IsNullOrEmpty($value)) {
            $protected = $protected.Replace($value, '[REDACTED]')
        }
    }
    return $protected
}

function Write-Log {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [AllowNull()][string]$Text
    )

    $encoding = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($Path, (Protect-Text $Text), $encoding)
}

function Add-Result {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][ValidateSet('passed', 'failed', 'skipped')][string]$Status,
        [AllowNull()][object]$ExitCode,
        [AllowNull()][string]$LogPath,
        [AllowNull()][string]$Reason,
        [AllowNull()][hashtable]$Details
    )

    $record = [ordered]@{
        name = $Name
        status = $Status
        exitCode = $ExitCode
        logPath = $LogPath
        durationSeconds = $null
        reason = $Reason
    }
    if ($null -ne $Details) { $record.details = $Details }
    [void]$script:Results.Add($record)

    $label = $Status.ToUpperInvariant()
    Write-Host ('[{0}] {1}' -f $label, $Name)
    return $record
}

function Add-SkippedResult {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Reason
    )

    return Add-Result -Name $Name -Status 'skipped' -ExitCode $null -LogPath $null -Reason $Reason -Details $null
}

function Invoke-VerificationStep {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$WorkingDirectory
    )

    $logPath = Join-Path $runRoot (($Name -replace '[^A-Za-z0-9_.-]', '_') + '.log')
    $started = [DateTime]::UtcNow
    $output = @()
    $exitCode = 1
    $status = 'failed'
    $reason = 'Command did not complete.'

    try {
        if ($null -eq (Get-Command $FilePath -ErrorAction SilentlyContinue)) {
            throw ('Executable was not found on PATH: ' + $FilePath)
        }
        Push-Location -LiteralPath $WorkingDirectory
        try {
            # Windows PowerShell 5.1 promotes native stderr records to
            # terminating errors when ErrorActionPreference is Stop.  Keep
            # both streams for the log and decide success from the exit code.
            $previousErrorAction = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $output = @(& $FilePath @Arguments 2>&1)
            } finally {
                $ErrorActionPreference = $previousErrorAction
            }
            if ($null -eq $LASTEXITCODE) {
                $exitCode = 0
            } else {
                $exitCode = [int]$LASTEXITCODE
            }
        } finally {
            Pop-Location
        }

        $lines = @($output | ForEach-Object { [string]$_ })
        $commandLine = '{0} {1}' -f $FilePath, ($Arguments -join ' ')
        $logText = @(
            'Command: ' + $commandLine
            'WorkingDirectory: ' + $WorkingDirectory
            'ExitCode: ' + $exitCode
            ''
            $lines
        ) -join [Environment]::NewLine
        Write-Log -Path $logPath -Text $logText

        if ($exitCode -eq 0) {
            $status = 'passed'
            $reason = $null
        } else {
            $reason = 'Command exited with a non-zero code; inspect the step log.'
        }
    } catch {
        $exitCode = 1
        $reason = 'Command could not be started or its output could not be recorded.'
        $commandLine = '{0} {1}' -f $FilePath, ($Arguments -join ' ')
        Write-Log -Path $logPath -Text ((@(
            'Command: ' + $commandLine
            'WorkingDirectory: ' + $WorkingDirectory
            'ExitCode: 1'
            ''
            $reason
            'StartupError:'
            (Protect-Text $_.Exception.ToString())
        )) -join [Environment]::NewLine)
    }

    $record = Add-Result -Name $Name -Status $status -ExitCode $exitCode -LogPath $logPath -Reason $reason -Details $null
    $record.durationSeconds = [Math]::Round(([DateTime]::UtcNow - $started).TotalSeconds, 3)
    return $record
}

function Assert-Passed {
    param([Parameter(Mandatory = $true)][System.Collections.IDictionary]$Result)

    if ($Result.status -ne 'passed') {
        throw 'A verification step failed.'
    }
}

function Get-ProcessesReferencingNodeModules {
    param([Parameter(Mandatory = $true)][string]$NodeModulesRoot)

    # Windows only: Win32_Process exposes command lines of the caller's processes.
    # Elsewhere the native-binding lock probe below still applies.
    if (-not ($IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop')) {
        return @()
    }
    $root = [IO.Path]::GetFullPath($NodeModulesRoot).TrimEnd('\', '/')
    $needles = @($root, $root.Replace('\', '/'))
    $found = @()
    foreach ($process in @(Get-CimInstance -ClassName Win32_Process -ErrorAction Stop)) {
        if ($process.ProcessId -eq $PID) { continue }
        $hit = $false
        foreach ($text in @([string]$process.CommandLine, [string]$process.ExecutablePath)) {
            if ([string]::IsNullOrEmpty($text)) { continue }
            foreach ($needle in $needles) {
                if ($text.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $hit = $true; break }
            }
            if ($hit) { break }
        }
        if ($hit) {
            $found += ('{0} (pid {1})' -f $process.Name, $process.ProcessId)
        }
    }
    return @($found | Sort-Object -Unique)
}

function Assert-NpmCiNativeBindingsAvailable {
    param([Parameter(Mandatory = $true)][string]$NodeModulesRoot)

    if (-not (Test-Path -LiteralPath $NodeModulesRoot -PathType Container)) {
        return @{ nodeModulesPresent = $false; nativeFilesChecked = 0 }
    }

    # npm ci deletes node_modules before reinstalling. A running Vite/Node process started
    # from this tree (e.g. `npm run dev`) keeps rolldown's native binding mapped, so npm ci
    # would fail with EPERM only after the dependency tree is already gone. Fail first.
    $referencing = @(Get-ProcessesReferencingNodeModules -NodeModulesRoot $NodeModulesRoot)
    if ($referencing.Count -gt 0) {
        throw ('npm ci was not started because {0} running process(es) reference {1}: {2}. Stop the Vite dev server or other Node process started from this web directory, then re-run verification (or verify in an isolated worktree with its own node_modules). This script will not stop processes or delete files to bypass the check.' -f
            $referencing.Count, [IO.Path]::GetFullPath($NodeModulesRoot), ($referencing -join ', '))
    }

    $root = [IO.Path]::GetFullPath($NodeModulesRoot).TrimEnd('\', '/')
    $nativeFiles = @(Get-ChildItem -LiteralPath $root -Recurse -Force -File -ErrorAction Stop |
        Where-Object { $_.Extension -in @('.node', '.dll', '.exe') } |
        Sort-Object FullName)
    $blocked = @()
    foreach ($file in $nativeFiles) {
        $stream = $null
        try {
            # Read-only access with FileShare.None does not mutate dependencies,
            # but proves another process is not currently sharing this binding.
            $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
        } catch {
            $blocked += $file.FullName.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')
        } finally {
            if ($null -ne $stream) { $stream.Dispose() }
        }
    }

    if ($blocked.Count -gt 0) {
        $examples = @($blocked | Select-Object -First 10)
        $suffix = if ($blocked.Count -gt $examples.Count) { ' (additional blocked files omitted)' } else { '' }
        throw ('npm ci was not started because {0} native binding file(s) under web/node_modules cannot be opened read-only with exclusive sharing: {1}{2}. A running Node/Vite process may own them. Run verification in an isolated worktree or workspace with its own node_modules. This script will not stop processes, rename dependencies or delete files to bypass the lock.' -f
            $blocked.Count, ($examples -join ', '), $suffix)
    }

    return @{ nodeModulesPresent = $true; nativeFilesChecked = $nativeFiles.Count }
}

function Invoke-NpmCiNativeBindingPreflight {
    param([Parameter(Mandatory = $true)][string]$NodeModulesRoot)

    $name = 'npm-ci-native-binding-preflight'
    $logPath = Join-Path $runRoot ($name + '.log')
    try {
        $details = Assert-NpmCiNativeBindingsAvailable -NodeModulesRoot $NodeModulesRoot
        Write-Log -Path $logPath -Text ('PASS: checked {0} existing native binding file(s); npm ci has not started.' -f $details.nativeFilesChecked)
        return Add-Result -Name $name -Status 'passed' -ExitCode 0 -LogPath $logPath -Reason $null -Details $details
    } catch {
        $reason = $_.Exception.Message
        Write-Log -Path $logPath -Text $reason
        return Add-Result -Name $name -Status 'failed' -ExitCode 1 -LogPath $logPath -Reason $reason -Details @{ nodeModulesPresent = (Test-Path -LiteralPath $NodeModulesRoot -PathType Container) }
    }
}

function Invoke-NpmCiNativeBindingPreflightSelfTest {
    $tempBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
    $fixtureRoot = [IO.Path]::GetFullPath((Join-Path $tempBase ('yf-verify-npm-lock-' + [Guid]::NewGuid().ToString('N'))))
    $tempPrefix = $tempBase + [IO.Path]::DirectorySeparatorChar
    if (-not $fixtureRoot.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($fixtureRoot) -notmatch '^yf-verify-npm-lock-[a-f0-9]{32}$') {
        throw 'Unsafe npm preflight self-test directory.'
    }

    $holder = $null
    try {
        $nodeModules = Join-Path $fixtureRoot 'node_modules'
        $bindingDirectory = Join-Path $nodeModules 'fixture-native'
        New-Item -ItemType Directory -Path $bindingDirectory -Force | Out-Null
        $binding = Join-Path $bindingDirectory 'fixture.node'
        $content = [Text.Encoding]::UTF8.GetBytes('native-binding-fixture')
        [IO.File]::WriteAllBytes($binding, $content)
        $fixedWriteTime = [DateTime]::SpecifyKind([DateTime]'2026-01-02T03:04:05', [DateTimeKind]::Utc)
        [IO.File]::SetLastWriteTimeUtc($binding, $fixedWriteTime)
        $beforeHash = (Get-FileHash -LiteralPath $binding -Algorithm SHA256).Hash
        $beforeLength = (Get-Item -LiteralPath $binding).Length
        $beforeWriteTime = (Get-Item -LiteralPath $binding).LastWriteTimeUtc

        $holder = [IO.File]::Open($binding, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
        $blocked = $false
        $message = ''
        try {
            Assert-NpmCiNativeBindingsAvailable -NodeModulesRoot $nodeModules | Out-Null
        } catch {
            $blocked = $true
            $message = $_.Exception.Message
        } finally {
            $holder.Dispose()
            $holder = $null
        }

        if (-not $blocked -or $message -notmatch 'isolated worktree or workspace' -or
            -not (Test-Path -LiteralPath $binding -PathType Leaf) -or
            (Get-FileHash -LiteralPath $binding -Algorithm SHA256).Hash -ne $beforeHash -or
            (Get-Item -LiteralPath $binding).Length -ne $beforeLength -or
            (Get-Item -LiteralPath $binding).LastWriteTimeUtc -ne $beforeWriteTime) {
            throw 'npm ci native-binding preflight did not fail before changing the locked fixture.'
        }

        Remove-Item -LiteralPath $binding -Force
        $empty = Assert-NpmCiNativeBindingsAvailable -NodeModulesRoot $nodeModules
        $missing = Assert-NpmCiNativeBindingsAvailable -NodeModulesRoot (Join-Path $fixtureRoot 'missing-node_modules')
        if ($empty.nativeFilesChecked -ne 0 -or $missing.nativeFilesChecked -ne 0 -or $missing.nodeModulesPresent) {
            throw 'Empty or absent node_modules did not pass the npm ci preflight.'
        }
        if ($IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop') {
            # A child process whose command line names the fixture tree stands in for a Vite dev
            # server started from web/node_modules. Only this self-test's own child is stopped.
            $fixtureScript = Join-Path $bindingDirectory 'vite.js'
            $shellExe = (Get-Process -Id $PID).Path
            $holderProcess = Start-Process -FilePath $shellExe -PassThru -WindowStyle Hidden -ArgumentList @(
                '-NoProfile', '-Command', ('Start-Sleep -Seconds 60 # "{0}"' -f $fixtureScript))
            try {
                $pidPattern = '\(pid {0}\)$' -f $holderProcess.Id
                $deadline = [DateTime]::UtcNow.AddSeconds(15)
                $seen = $false
                while (-not $seen -and [DateTime]::UtcNow -lt $deadline) {
                    $seen = @(Get-ProcessesReferencingNodeModules -NodeModulesRoot $nodeModules |
                        Where-Object { $_ -match $pidPattern }).Count -gt 0
                    if (-not $seen) { Start-Sleep -Milliseconds 200 }
                }
                $processMessage = ''
                try {
                    Assert-NpmCiNativeBindingsAvailable -NodeModulesRoot $nodeModules | Out-Null
                } catch {
                    $processMessage = $_.Exception.Message
                }
                if (-not $seen -or $processMessage -notmatch 'Stop the Vite dev server' -or
                    $processMessage -notmatch ('pid {0}\)' -f $holderProcess.Id) -or
                    -not (Test-Path -LiteralPath $nodeModules -PathType Container)) {
                    throw 'npm ci preflight did not fail early for a running process that references node_modules.'
                }
            } finally {
                if (-not $holderProcess.HasExited) { Stop-Process -Id $holderProcess.Id -Force -ErrorAction SilentlyContinue }
                [void]$holderProcess.WaitForExit(10000)
            }
            if (@(Get-ProcessesReferencingNodeModules -NodeModulesRoot $nodeModules).Count -ne 0) {
                throw 'npm ci preflight still reports a process after the fixture process exited.'
            }
            Write-Host 'PASS npm ci preflight blocks a running process that references node_modules.'
        }
        Write-Host 'PASS npm ci native-binding preflight blocks a real locked file without changing it; empty node_modules passes.'
    } finally {
        if ($null -ne $holder) { $holder.Dispose() }
        if (Test-Path -LiteralPath $fixtureRoot) { Remove-Item -LiteralPath $fixtureRoot -Recurse -Force }
    }
}

function Mark-PendingStepsSkipped {
    param([Parameter(Mandatory = $true)][string]$Reason)

    $completed = @{}
    foreach ($result in $script:Results) { $completed[$result.name] = $true }
    foreach ($name in $script:PlanNames) {
        if (-not $completed.ContainsKey($name)) {
            [void](Add-SkippedResult -Name $name -Reason $Reason)
        }
    }
}

function Update-DotnetTestSummary {
    param(
        [Parameter(Mandatory = $true)][System.Collections.IDictionary]$Result,
        [Parameter(Mandatory = $true)][string]$TrxPath,
        [Parameter(Mandatory = $true)][bool]$DatabaseConfigured,
        [Parameter(Mandatory = $true)][bool]$PerformanceBenchmarkEnabled
    )

    if (-not (Test-Path -LiteralPath $TrxPath -PathType Leaf)) {
        $script:TestSummary = [ordered]@{ summary = 'TRX test result was not produced.'; trxPath = $TrxPath }
        $Result.details = $script:TestSummary
        $Result.status = 'failed'
        $Result.exitCode = 1
        $Result.reason = 'dotnet test did not produce the expected TRX result.'
        return
    }

    try {
        $document = [xml](Get-Content -LiteralPath $TrxPath -Raw)
        $counters = $document.SelectSingleNode("//*[local-name()='Counters']")
        $testResults = @($document.SelectNodes("//*[local-name()='UnitTestResult']"))
        if ($null -eq $counters) {
            throw 'TRX Counters element is missing.'
        }

        $skippedResults = @($testResults | Where-Object {
            $_.GetAttribute('outcome') -in @('Skipped', 'NotExecuted')
        })
        $optionalSkipped = @($skippedResults | Where-Object {
            ([string]$_.GetAttribute('testName')) -match 'PerformanceBenchmarks\.(HotReadEndpointsOverLargeHistory|AuthorizationSavesAndPreviews)'
        })
        $databaseSkipped = @($skippedResults | Where-Object {
            ([string]$_.GetAttribute('testName')) -notmatch 'PerformanceBenchmarks\.(HotReadEndpointsOverLargeHistory|AuthorizationSavesAndPreviews)'
        })
        $unexpectedSkipped = @()
        if ($DatabaseConfigured) {
            $unexpectedSkipped = @($databaseSkipped)
        }
        if ($PerformanceBenchmarkEnabled) {
            $unexpectedSkipped = @($unexpectedSkipped + $optionalSkipped)
        }

        $script:TestSummary = [ordered]@{
            passed = [int]$counters.GetAttribute('passed')
            failed = [int]$counters.GetAttribute('failed')
            skipped = $skippedResults.Count
            total = [int]$counters.GetAttribute('total')
            optionalSkipped = $optionalSkipped.Count
            databaseSkippedWithoutExplicitUrl = if ($DatabaseConfigured) { 0 } else { $databaseSkipped.Count }
            unexpectedSkipped = $unexpectedSkipped.Count
            trxPath = $TrxPath
        }
        $Result.details = $script:TestSummary
        if ($unexpectedSkipped.Count -gt 0) {
            $Result.status = 'failed'
            $Result.exitCode = 1
            $Result.reason = 'dotnet test skipped tests outside the explicitly optional performance benchmark.'
        }
    } catch {
        $script:TestSummary = [ordered]@{
            summary = 'TRX test result could not be parsed.'
            trxPath = $TrxPath
        }
        $Result.details = $script:TestSummary
        $Result.status = 'failed'
        $Result.exitCode = 1
        $Result.reason = 'dotnet test result parsing failed; inspect the TRX file and step log.'
    }
}

function Get-EnvironmentSnapshot {
    $snapshot = @{}
    $namesChanged = New-Object 'System.Collections.Generic.List[string]'
    $explicitNames = @(
        'YF_CONFIG_PATH',
        'YF_BOOTSTRAP_PASSWORD',
        'YF_EF_DESIGN_CONNECTION',
        'YF_TEST_RESULTS_PATH',
        'YF_TEST_API_DIR',
        'YF_UPDATE_OPENAPI',
        'ASPNETCORE_ENVIRONMENT',
        'DOTNET_ENVIRONMENT'
    )
    foreach ($entry in Get-ChildItem Env:) {
        if ($entry.Name -like 'App__*' -or $entry.Name -like 'App:*' -or $explicitNames -contains $entry.Name) {
            $snapshot[$entry.Name] = [string]$entry.Value
            [void]$namesChanged.Add($entry.Name)
        }
    }
    # Track explicit variables even when they were absent so values assigned by
    # this script (notably the design-time EF connection) are removed on exit.
    foreach ($name in $explicitNames) {
        if (-not $snapshot.ContainsKey($name)) {
            $snapshot[$name] = $null
            [void]$namesChanged.Add($name)
        }
    }
    return [ordered]@{ values = $snapshot; names = $namesChanged }
}

# PowerShell passes $null to a .NET string parameter as "", and on Linux an empty
# value leaves the variable defined. Remove it through the Env: drive instead.
function Set-ProcessEnvironmentValue {
    param([Parameter(Mandatory = $true)][string]$Name, [AllowNull()][string]$Value)

    if ($null -eq $Value -or $Value.Length -eq 0) {
        Remove-Item -LiteralPath "Env:$Name" -ErrorAction SilentlyContinue
    } else {
        [Environment]::SetEnvironmentVariable($Name, $Value, 'Process')
    }
}

function Clear-ConfigurationEnvironment {
    param([Parameter(Mandatory = $true)][hashtable]$Snapshot)

    foreach ($name in $Snapshot.names) {
        Set-ProcessEnvironmentValue -Name $name -Value $null
    }
}

function Restore-ConfigurationEnvironment {
    param([Parameter(Mandatory = $true)][hashtable]$Snapshot)

    foreach ($name in $Snapshot.names) {
        Set-ProcessEnvironmentValue -Name $name -Value $Snapshot.values[$name]
    }
}

if ($SelfTestNpmCiPreflight) {
    try {
        Invoke-NpmCiNativeBindingPreflightSelfTest
        exit 0
    } catch {
        Write-Error $_.Exception.Message
        exit 1
    }
}

$testDatabaseUrl = [Environment]::GetEnvironmentVariable('YF_TEST_DATABASE_URL', 'Process')
Add-RedactionValue $testDatabaseUrl
$originalDesignConnection = [Environment]::GetEnvironmentVariable('YF_EF_DESIGN_CONNECTION', 'Process')
Add-RedactionValue $originalDesignConnection
$openApiUpdateValue = [Environment]::GetEnvironmentVariable('YF_UPDATE_OPENAPI', 'Process')

# Protect the URL's user-info separately in case a child tool echoes only the
# credentials portion rather than the complete value.
if (-not [string]::IsNullOrWhiteSpace($testDatabaseUrl)) {
    try {
        $testUriForRedaction = [Uri]$testDatabaseUrl
        Add-RedactionValue $testUriForRedaction.UserInfo
    } catch { }
}

$environmentSnapshot = Get-EnvironmentSnapshot
$safeEfDesignConnection = 'Server=127.0.0.1;Port=3306;Database=yf_ef_model_check;User ID=unused;Password=unused;SslMode=None;Connection Timeout=1'
Add-RedactionValue $safeEfDesignConnection

try {
    Clear-ConfigurationEnvironment -Snapshot $environmentSnapshot

    if ($openApiUpdateValue -match '^(?i:1|true|yes)$') {
        [void](Add-Result -Name 'openapi-update-guard' -Status 'failed' -ExitCode 1 -LogPath $null -Reason 'YF_UPDATE_OPENAPI must not enable snapshot generation during verification.' -Details @{ updateDisabled = $false })
        throw 'A verification step failed.'
    }
    [void](Add-Result -Name 'openapi-update-guard' -Status 'passed' -ExitCode 0 -LogPath $null -Reason $null -Details @{ updateDisabled = $true })

    if (-not (Test-Part @('dotnet', 'http'))) {
        $script:DatabaseMode = 'not-required-for-part'
        [void](Add-SkippedResult -Name 'database-configuration' -Reason ('-Part ' + $Part + ' runs no database-backed checks.'))
    } elseif ([string]::IsNullOrWhiteSpace($testDatabaseUrl)) {
        $script:DatabaseMode = 'skipped-no-explicit-local-url'
        [void](Add-SkippedResult -Name 'database-configuration' -Reason 'YF_TEST_DATABASE_URL is not set; database-backed .NET and HTTP checks are skipped.')
        if (-not $AllowSkips) {
            throw 'Full coverage requires an explicit local YF_TEST_DATABASE_URL. Use -AllowSkips only for an intentional partial run.'
        }
    } else {
        $testDatabaseUri = $null
        $validUri = [Uri]::TryCreate($testDatabaseUrl, [UriKind]::Absolute, [ref]$testDatabaseUri)
        $localHost = $false
        if ($validUri) {
            # [Uri].Host keeps the brackets of an IPv6 literal and Windows PowerShell
            # expands it ([0000:...:0001]); normalize through IPAddress before comparing.
            $databaseHost = $testDatabaseUri.Host.Trim('[', ']')
            $databaseAddress = $null
            if ([Net.IPAddress]::TryParse($databaseHost, [ref]$databaseAddress)) {
                $databaseHost = $databaseAddress.ToString()
            }
            $localHost = $databaseHost -in @('127.0.0.1', 'localhost', '::1')
        }
        if (-not $validUri -or $testDatabaseUri.Scheme -ine 'mysql' -or -not $localHost) {
            $script:DatabaseMode = 'invalid-url'
            $invalid = Add-Result -Name 'database-configuration' -Status 'failed' -ExitCode 1 -LogPath $null -Reason 'YF_TEST_DATABASE_URL must be an explicit local mysql:// URL.' -Details @{ configured = $false }
            throw 'A verification step failed.'
        }
        $script:DatabaseMode = 'enabled-local-url-redacted'
        [void](Add-Result -Name 'database-configuration' -Status 'passed' -ExitCode 0 -LogPath $null -Reason $null -Details @{ configured = $true; host = 'loopback'; scheme = 'mysql' })
    }

    if (Test-Part @('dotnet', 'http')) {
        $sdkResult = Invoke-VerificationStep -Name 'dotnet-sdk' -FilePath 'dotnet' -Arguments @('--version') -WorkingDirectory $serverRoot
        Assert-Passed $sdkResult
        $sdkOutput = Get-Content -LiteralPath $sdkResult.logPath -Raw
        $sdkMatch = [Regex]::Match($sdkOutput, '(?m)^\s*(\d+\.\d+\.\d+)\s*$')
        if (-not $sdkMatch.Success) {
            $sdkMatch = [Regex]::Match($sdkOutput, '(\d+\.\d+\.\d+)')
        }
        if (-not $sdkMatch.Success -or -not $sdkMatch.Groups[1].Value.StartsWith('8.')) {
            $sdkResult.status = 'failed'
            $sdkResult.exitCode = 1
            $sdkResult.reason = 'The active SDK is not a .NET 8 SDK selected by server_dotnet/global.json.'
            throw 'A verification step failed.'
        }
        $script:DotnetSdkVersion = $sdkMatch.Groups[1].Value
        $sdkResult.details = @{ version = $script:DotnetSdkVersion; globalJson = (Join-Path $serverRoot 'global.json') }

        $apiProject = './Yf.Api/Yf.Api.csproj'
        $testHostProject = './TestHost/Yf.Api.TestHost.csproj'
        $testsProject = './tests/Yf.Api.Tests.csproj'
        $restoreArguments = @('--locked-mode', '--verbosity', 'minimal')
        $buildArguments = @('--configuration', 'Debug', '--no-restore', '--verbosity', 'minimal')

        # The test project and the EF tool are only needed by the .NET test part; the HTTP part runs the built API and TestHost.
        $needsTestProject = Test-Part @('dotnet')
        if ($needsTestProject) {
            $step = Invoke-VerificationStep -Name 'dotnet-tool-restore' -FilePath 'dotnet' -Arguments @('tool', 'restore') -WorkingDirectory $serverRoot
            Assert-Passed $step
        } else {
            [void](Add-SkippedResult -Name 'dotnet-tool-restore' -Reason ('-Part ' + $Part + ' does not use the EF tool.'))
        }

        $step = Invoke-VerificationStep -Name 'restore-api' -FilePath 'dotnet' -Arguments (@('restore', $apiProject) + $restoreArguments) -WorkingDirectory $serverRoot
        Assert-Passed $step
        $step = Invoke-VerificationStep -Name 'restore-testhost' -FilePath 'dotnet' -Arguments (@('restore', $testHostProject) + $restoreArguments) -WorkingDirectory $serverRoot
        Assert-Passed $step
        if ($needsTestProject) {
            $step = Invoke-VerificationStep -Name 'restore-tests' -FilePath 'dotnet' -Arguments (@('restore', $testsProject) + $restoreArguments) -WorkingDirectory $serverRoot
            Assert-Passed $step
        } else {
            [void](Add-SkippedResult -Name 'restore-tests' -Reason ('-Part ' + $Part + ' does not build the test project.'))
        }

        $step = Invoke-VerificationStep -Name 'build-api' -FilePath 'dotnet' -Arguments (@('build', $apiProject) + $buildArguments) -WorkingDirectory $serverRoot
        Assert-Passed $step
        $step = Invoke-VerificationStep -Name 'build-testhost' -FilePath 'dotnet' -Arguments (@('build', $testHostProject) + $buildArguments) -WorkingDirectory $serverRoot
        Assert-Passed $step
        if ($needsTestProject) {
            $step = Invoke-VerificationStep -Name 'build-tests' -FilePath 'dotnet' -Arguments (@('build', $testsProject) + $buildArguments) -WorkingDirectory $serverRoot
            Assert-Passed $step
        } else {
            [void](Add-SkippedResult -Name 'build-tests' -Reason ('-Part ' + $Part + ' does not build the test project.'))
        }

    }

    if (Test-Part @('dotnet')) {
        $testArguments = @('test', $testsProject, '--configuration', 'Debug', '--no-build', '--no-restore', '--results-directory', $runRoot, '--logger', 'console;verbosity=normal', '--logger', 'trx;LogFileName=dotnet-test.trx')
        if ($TestShard) {
            $shardParts = $TestShard.Split('/')
            $previousErrorAction = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $shardFilter = (& python (Join-Path $scriptDirectory 'test-shards.py') 'filter' '--shard' $shardParts[0] '--shards' $shardParts[1] 2>&1 | ForEach-Object { [string]$_ }) -join ''
                $shardExit = $LASTEXITCODE
            } finally {
                $ErrorActionPreference = $previousErrorAction
            }
            if ($shardExit -ne 0 -or [string]::IsNullOrWhiteSpace($shardFilter)) {
                throw ('test-shards.py could not build the filter for shard ' + $TestShard + ': ' + $shardFilter)
            }
            $testArguments += @('--filter', $shardFilter)
        }
        $step = Invoke-VerificationStep -Name 'dotnet-test' -FilePath 'dotnet' -Arguments $testArguments -WorkingDirectory $serverRoot
        Update-DotnetTestSummary -Result $step -TrxPath $script:TestResultsPath -DatabaseConfigured (-not [string]::IsNullOrWhiteSpace($testDatabaseUrl)) -PerformanceBenchmarkEnabled ([Environment]::GetEnvironmentVariable('YF_PERF_BENCHMARK', 'Process') -eq '1')
        if ($TestShard -and $null -ne $script:TestSummary -and $script:TestSummary.Contains('total')) {
            $script:TestSummary.shard = $TestShard
            if ([int]$script:TestSummary.total -eq 0) {
                $step.status = 'failed'
                $step.exitCode = 1
                $step.reason = 'The test shard ran no tests; regenerate tests/test-shards.json.'
            }
        }
        Assert-Passed $step

        # The design-time factory is deliberately pointed at a disposable-looking
        # loopback name.  has-pending-model-changes compares the compiled model and
        # snapshot; it must never apply a migration or use a project connection.
        [Environment]::SetEnvironmentVariable('YF_EF_DESIGN_CONNECTION', $safeEfDesignConnection, 'Process')
        $step = Invoke-VerificationStep -Name 'ef-model-check' -FilePath 'dotnet' -Arguments @('ef', 'migrations', 'has-pending-model-changes', '--project', $apiProject, '--startup-project', $apiProject, '--configuration', 'Debug', '--no-build') -WorkingDirectory $serverRoot
        Assert-Passed $step
    }

    if (-not (Test-Part @('http'))) {
        # Reported by Mark-PendingStepsSkipped below.
    } elseif ($SkipHttp) {
        [void](Add-SkippedResult -Name 'http-isolated' -Reason 'HTTP contract validation was disabled with -SkipHttp.')
        [void](Add-SkippedResult -Name 'http-audit-contracts' -Reason 'HTTP contract validation was disabled with -SkipHttp.')
        [void](Add-SkippedResult -Name 'http-signalr-contracts' -Reason 'HTTP contract validation was disabled with -SkipHttp.')
    } elseif ([string]::IsNullOrWhiteSpace($testDatabaseUrl)) {
        [void](Add-SkippedResult -Name 'http-isolated' -Reason 'YF_TEST_DATABASE_URL is not set; HTTP contract validation requires an explicit local test database.')
        [void](Add-SkippedResult -Name 'http-audit-contracts' -Reason 'YF_TEST_DATABASE_URL is not set; HTTP contract validation requires an explicit local test database.')
        [void](Add-SkippedResult -Name 'http-signalr-contracts' -Reason 'YF_TEST_DATABASE_URL is not set; HTTP contract validation requires an explicit local test database.')
    } else {
        $previousResultsPath = [Environment]::GetEnvironmentVariable('YF_TEST_RESULTS_PATH', 'Process')
        [Environment]::SetEnvironmentVariable('YF_TEST_RESULTS_PATH', (Join-Path $runRoot 'http-results.json'), 'Process')
        try {
            $step = Invoke-VerificationStep -Name 'http-isolated' -FilePath 'python' -Arguments @((Join-Path $serverRoot 'scripts/test-isolated.py')) -WorkingDirectory $repositoryRoot
        } finally {
            Set-ProcessEnvironmentValue -Name 'YF_TEST_RESULTS_PATH' -Value $previousResultsPath
        }
        Assert-Passed $step

        $apiOutputDir = Join-Path $serverRoot 'Yf.Api/bin/Debug/net8.0'
        $previousApiDir = [Environment]::GetEnvironmentVariable('YF_TEST_API_DIR', 'Process')
        [Environment]::SetEnvironmentVariable('YF_TEST_API_DIR', $apiOutputDir, 'Process')
        try {
            $step = Invoke-VerificationStep -Name 'http-audit-contracts' -FilePath 'python' -Arguments @((Join-Path $serverRoot 'scripts/test_audit_contracts.py')) -WorkingDirectory $repositoryRoot
            Assert-Passed $step

            $signalrPackage = Join-Path $webRoot 'node_modules/@microsoft/signalr/package.json'
            if ($null -eq (Get-Command 'node' -ErrorAction SilentlyContinue)) {
                [void](Add-SkippedResult -Name 'http-signalr-contracts' -Reason 'Node.js is not installed on PATH; SignalR contract checks require node and web/node_modules/@microsoft/signalr.')
            } elseif (-not (Test-Path -LiteralPath $signalrPackage -PathType Leaf)) {
                [void](Add-SkippedResult -Name 'http-signalr-contracts' -Reason 'web/node_modules/@microsoft/signalr is not installed; run npm ci in web/ to enable SignalR contract checks.')
            } else {
                $step = Invoke-VerificationStep -Name 'http-signalr-contracts' -FilePath 'python' -Arguments @((Join-Path $serverRoot 'scripts/test_signalr_contracts.py')) -WorkingDirectory $repositoryRoot
                Assert-Passed $step
            }
        } finally {
            Set-ProcessEnvironmentValue -Name 'YF_TEST_API_DIR' -Value $previousApiDir
        }
    }

    if (-not (Test-Part @('http'))) {
        # Reported by Mark-PendingStepsSkipped below.
    } elseif (-not $IncludeMaintenance) {
        [void](Add-SkippedResult -Name 'maintenance' -Reason 'Real MySQL maintenance validation is optional; use -IncludeMaintenance to run it.')
    } elseif ([string]::IsNullOrWhiteSpace($testDatabaseUrl)) {
        [void](Add-SkippedResult -Name 'maintenance' -Reason 'YF_TEST_DATABASE_URL is not set; maintenance validation requires an explicit local test database.')
    } else {
        $step = Invoke-VerificationStep -Name 'maintenance' -FilePath 'python' -Arguments @((Join-Path $serverRoot 'scripts/test-maintenance.py')) -WorkingDirectory $repositoryRoot
        Assert-Passed $step
        $maintenanceReport = Join-Path $repositoryRoot '.artifacts/tests/maintenance-results.json'
        if (Test-Path -LiteralPath $maintenanceReport -PathType Leaf) {
            Copy-Item -LiteralPath $maintenanceReport -Destination (Join-Path $runRoot 'maintenance-results.json') -Force
        }
    }

    if (Test-Part @('web', 'web-check')) {
        $scriptSelfTests = @(
            'test_script_safety',
            'test_publish_defaults',
            'test_browser_step_evidence',
            'test_test_host_artifacts',
            'test_maintenance_optimization_guard',
            'test_verify_all_guards',
            'test_test_shards',
            'test_ci_changes'
        )
        $step = Invoke-VerificationStep -Name 'python-script-self-tests' -FilePath 'python' -Arguments (@('-m', 'unittest') + $scriptSelfTests) -WorkingDirectory $scriptDirectory
        Assert-Passed $step
    }

    if (Test-Part @('web', 'web-check', 'web-test')) {
        $npmCommand = if ($IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop') { 'npm.cmd' } else { 'npm' }
        $step = Invoke-NpmCiNativeBindingPreflight -NodeModulesRoot (Join-Path $webRoot 'node_modules')
        Assert-Passed $step
        $step = Invoke-VerificationStep -Name 'npm-ci' -FilePath $npmCommand -Arguments @('ci') -WorkingDirectory $webRoot
        Assert-Passed $step
        if (Test-Part @('web', 'web-check')) {
            $step = Invoke-VerificationStep -Name 'npm-lint' -FilePath $npmCommand -Arguments @('run', 'lint') -WorkingDirectory $webRoot
            Assert-Passed $step
        }
        if (Test-Part @('web', 'web-test')) {
            $webTestArguments = @('test')
            if ($TestShard) { $webTestArguments += @('--', '--shard', $TestShard) }
            $step = Invoke-VerificationStep -Name 'npm-test' -FilePath $npmCommand -Arguments $webTestArguments -WorkingDirectory $webRoot
            Assert-Passed $step
        }
        if (Test-Part @('web', 'web-check')) {
            $step = Invoke-VerificationStep -Name 'npm-test-precompression' -FilePath $npmCommand -Arguments @('run', 'test:precompression') -WorkingDirectory $webRoot
            Assert-Passed $step
            $step = Invoke-VerificationStep -Name 'npm-build' -FilePath $npmCommand -Arguments @('run', 'build') -WorkingDirectory $webRoot
            Assert-Passed $step
        }
    }

    if ($Part -ne 'all') {
        Mark-PendingStepsSkipped -Reason ('Not part of -Part ' + $Part + '.')
    }
} catch {
    $script:ExitCode = 1
    $script:FailureMessage = 'A verification step failed; inspect the failed step log in the run directory.'
    $runtimeFailure = @($script:Results | Where-Object { $_.status -eq 'failed' })
    if ($runtimeFailure.Count -eq 0) {
        $runtimeLog = Join-Path $runRoot 'verification-runtime.log'
        Write-Log -Path $runtimeLog -Text ((@(
            'The verification runner stopped outside an external command.'
            'StartupOrRunnerError:'
            (Protect-Text $_.Exception.ToString())
        )) -join [Environment]::NewLine)
        [void](Add-Result -Name 'verification-runtime' -Status 'failed' -ExitCode 1 -LogPath $runtimeLog -Reason $script:FailureMessage -Details $null)
    }
    Mark-PendingStepsSkipped -Reason 'Not run because an earlier verification step failed.'
} finally {
    Restore-ConfigurationEnvironment -Snapshot $environmentSnapshot

    $failed = @($script:Results | Where-Object { $_.status -eq 'failed' })
    $skipped = @($script:Results | Where-Object { $_.status -eq 'skipped' })
    $testSkipped = 0
    if ($null -ne $script:TestSummary -and $script:TestSummary.Contains('skipped')) {
        $testSkipped = [int]$script:TestSummary.skipped
    }
    $databaseTestSkipped = 0
    $unexpectedTestSkipped = 0
    if ($null -ne $script:TestSummary) {
        if ($script:TestSummary.Contains('databaseSkippedWithoutExplicitUrl')) {
            $databaseTestSkipped = [int]$script:TestSummary.databaseSkippedWithoutExplicitUrl
        }
        if ($script:TestSummary.Contains('unexpectedSkipped')) {
            $unexpectedTestSkipped = [int]$script:TestSummary.unexpectedSkipped
        }
    }
    $coverageRequiredSteps = switch ($Part) {
        'dotnet' { @('database-configuration', 'dotnet-test') }
        'http' { @('database-configuration', 'http-isolated', 'http-audit-contracts', 'http-signalr-contracts') }
        'web' { @('python-script-self-tests', 'npm-test') }
        'web-check' { @('python-script-self-tests', 'npm-build') }
        'web-test' { @('npm-test') }
        default { @('database-configuration', 'http-isolated', 'http-audit-contracts', 'http-signalr-contracts') }
    }
    $coverageSkips = @($skipped | Where-Object { $_.name -in $coverageRequiredSteps })
    $fullCoverage = ($failed.Count -eq 0 -and $coverageSkips.Count -eq 0 -and
        $databaseTestSkipped -eq 0 -and $unexpectedTestSkipped -eq 0)
    if (-not $AllowSkips -and -not $fullCoverage) {
        $script:ExitCode = 1
    }
    $overall = if ($script:ExitCode -ne 0 -or $failed.Count -gt 0) { 'failed' } elseif (-not $fullCoverage) { 'passed-with-skips' } else { 'passed' }
    $report = [ordered]@{
        schemaVersion = 1
        generatedAtUtc = [DateTime]::UtcNow.ToString('o')
        repositoryRoot = $repositoryRoot
        runDirectory = $runRoot
        status = $overall
        fullCoverage = $fullCoverage
        allowSkips = [bool]$AllowSkips
        part = $Part
        testShard = if ($TestShard) { $TestShard } else { $null }
        databaseChecks = $script:DatabaseMode
        browserAutomation = 'not-run'
        dotnetSdk = $script:DotnetSdkVersion
        testSummary = $script:TestSummary
        steps = $script:Results.ToArray()
    }
    try {
        $json = $report | ConvertTo-Json -Depth 8
        Write-Log -Path $reportPath -Text ($json + [Environment]::NewLine)
    } catch {
        $script:ExitCode = 1
    }
}

if ($script:ExitCode -ne 0) {
    Write-Host ('verify-all FAILED. Report: ' + $reportPath)
    exit 1
}

Write-Host ('verify-all {0}. fullCoverage={1}. Report: {2}' -f $overall, $fullCoverage, $reportPath)
exit 0
