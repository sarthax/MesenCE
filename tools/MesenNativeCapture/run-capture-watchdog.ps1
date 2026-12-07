param(
    [Parameter(Mandatory = $true)][string]$HostExe,
    [Parameter(Mandatory = $true)][string]$HostSha256,
    [Parameter(Mandatory = $true)][string]$AssemblySha256,
    [Parameter(Mandatory = $true)][string]$DepsSha256,
    [Parameter(Mandatory = $true)][string]$RuntimeConfigSha256,
    [Parameter(Mandatory = $true)][string]$CoreDll,
    [Parameter(Mandatory = $true)][string]$CoreSha256,
    [Parameter(Mandatory = $true)][ValidateSet("NES", "PCE")][string]$Cpu,
    [Parameter(Mandatory = $true)][string]$OriginalFixture,
    [Parameter(Mandatory = $true)][string]$FixtureSha256,
    [Parameter(Mandatory = $true)][string]$OutputJson,
    [ValidateRange(1, 600)][int]$TimeoutSeconds = 120,
    [ValidateRange(-1, 311)][int]$StopScanline = -1,
    [ValidateRange(-1, 311)][int]$StartScanline = -1,
    [switch]$EventAccounting,
    [switch]$StartupGate,
    [ValidateSet("AppHost", "DotNet")][string]$LaunchMode = "AppHost",
    [string]$DotNetExe,
    [string]$DotNetSha256,
    [string]$ManagedAssemblyPath,
    [string]$DepsPath,
    [string]$RuntimeConfigPath,
    [string]$ExpectedRuntime,
    [string]$CampaignOutputRoot,
    [ValidateRange(1, 16777216)][long]$MaxStdoutBytes = 1048576,
    [ValidateRange(1, 16777216)][long]$MaxStderrBytes = 1048576,
    [ValidateRange(1, 67108864)][long]$MaxCampaignOutputBytes = 67108864
)

$ErrorActionPreference = "Stop"
if ($PSVersionTable.PSVersion.Major -lt 7 -or ($PSVersionTable.PSVersion.Major -eq 7 -and $PSVersionTable.PSVersion.Minor -lt 2)) {
    throw "This watchdog requires PowerShell 7.2 or later; Windows PowerShell 5.1 is unsupported."
}
$hostFull = [IO.Path]::GetFullPath($HostExe)
$assembly = if($ManagedAssemblyPath) { [IO.Path]::GetFullPath($ManagedAssemblyPath) } else { [IO.Path]::ChangeExtension($hostFull, ".dll") }
$deps = if($DepsPath) { [IO.Path]::GetFullPath($DepsPath) } else { [IO.Path]::ChangeExtension($assembly, ".deps.json") }
$runtimeConfig = if($RuntimeConfigPath) { [IO.Path]::GetFullPath($RuntimeConfigPath) } else { [IO.Path]::ChangeExtension($assembly, ".runtimeconfig.json") }
$dotnetFull = if($DotNetExe) { [IO.Path]::GetFullPath($DotNetExe) } else { $null }
$coreFull = [IO.Path]::GetFullPath($CoreDll)
$fixtureFull = [IO.Path]::GetFullPath($OriginalFixture)
$outputFull = [IO.Path]::GetFullPath($OutputJson)
$campaignRootFull = if($CampaignOutputRoot) { [IO.Path]::GetFullPath($CampaignOutputRoot) } else { $null }
$stdoutPath = $outputFull + ".stdout.log"
$stderrPath = $outputFull + ".stderr.log"
$runReceiptPath = $outputFull + ".host-run.json"
$watchdogPath = $outputFull + ".watchdog.json"
$partialPath = $outputFull + ".partial.json"
$startupPath = $outputFull + ".startup-readback.json"
$stagingPath = $outputFull + ".inputs"
$homePath = $outputFull + ".home"

if ($LaunchMode -eq "DotNet") {
    if ([string]::IsNullOrWhiteSpace($dotnetFull) -or $DotNetSha256 -notmatch '^[0-9a-fA-F]{64}$' -or
        [string]::IsNullOrWhiteSpace($ManagedAssemblyPath) -or
        [string]::IsNullOrWhiteSpace($DepsPath) -or
        [string]::IsNullOrWhiteSpace($RuntimeConfigPath) -or
        [string]::IsNullOrWhiteSpace($ExpectedRuntime) -or
        [string]::IsNullOrWhiteSpace($campaignRootFull)) {
        throw "DotNet launch requires pinned DotNetExe/DotNetSha256, explicit managed/deps/runtimeconfig paths, ExpectedRuntime and CampaignOutputRoot."
    }
    $relativeOutput = [IO.Path]::GetRelativePath($campaignRootFull, $outputFull)
    if ([IO.Path]::IsPathRooted($relativeOutput) -or $relativeOutput -eq ".." -or $relativeOutput.StartsWith(".." + [IO.Path]::DirectorySeparatorChar)) {
        throw "OutputJson must be inside CampaignOutputRoot."
    }
    if ($MaxCampaignOutputBytes -le 65536) { throw "MaxCampaignOutputBytes must leave at least 64 KiB for final receipts." }
}

if (-not ('MdiCaptureWatchdog.BoundedPipeDrain' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MdiCaptureWatchdog
{
    public sealed class PipeDrainResult
    {
        public long BytesObserved { get; set; }
        public long BytesRetained { get; set; }
        public bool Overflowed { get; set; }
        public bool Completed { get; set; }
        public string Error { get; set; }
    }

    public static class BoundedPipeDrain
    {
        public static Task<PipeDrainResult> Start(Stream source, string outputPath, long maxBytes, ManualResetEvent overflowSignal)
        {
            return Task.Run(async delegate {
                var result = new PipeDrainResult();
                var buffer = new byte[8192];
                try
                {
                    using (var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    {
                        while (true)
                        {
                            int count = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                            if (count == 0) break;
                            result.BytesObserved += count;
                            int remaining = (int)Math.Max(0, Math.Min(Int32.MaxValue, maxBytes - result.BytesRetained));
                            int keep = Math.Min(count, remaining);
                            if (keep > 0)
                            {
                                await output.WriteAsync(buffer, 0, keep).ConfigureAwait(false);
                                result.BytesRetained += keep;
                            }
                            if (keep < count && !result.Overflowed)
                            {
                                result.Overflowed = true;
                                overflowSignal.Set();
                            }
                        }
                        await output.FlushAsync().ConfigureAwait(false);
                    }
                    result.Completed = true;
                }
                catch (Exception ex)
                {
                    result.Error = ex.GetType().Name + ": " + ex.Message;
                }
                return result;
            });
        }
    }
}
'@
}

function Assert-Hash([string]$Path, [string]$Expected, [string]$Label) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "$Label is missing: $Path" }
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne $Expected.ToUpperInvariant()) { throw "$Label SHA-256 mismatch: $actual" }
}
function Write-TextCreateNew([string]$Path, [string]$Text) {
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Text)
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
}

$outputDirectory = [IO.Path]::GetDirectoryName($outputFull)
if ([string]::IsNullOrWhiteSpace($outputDirectory)) { throw "OutputJson must have a parent directory." }
[IO.Directory]::CreateDirectory($outputDirectory) | Out-Null
$outputPaths = @($outputFull, $partialPath, $startupPath, $runReceiptPath, $watchdogPath, $stdoutPath, $stderrPath, $stagingPath, $homePath)
$collisions = @($outputPaths | Where-Object { Test-Path -LiteralPath $_ })
if ($collisions.Count -gt 0) {
    if (-not (Test-Path -LiteralPath $watchdogPath)) {
        $preflightReceipt = [ordered]@{
            schema = "mesence-capture-watchdog/2"; result = "PREFLIGHT_REFUSAL"
            refusal = "OUTPUT_COLLISION"; collidingPaths = $collisions
            started = $false; strictStartupGateRequested = [bool]$StartupGate
            effectiveArguments = @()
        }
        Write-TextCreateNew $watchdogPath ($preflightReceipt | ConvertTo-Json -Depth 8)
    }
    [Console]::Error.WriteLine("Preflight refused: one or more attempt destinations already exist.")
    exit 2
}
function Get-ObservedIdentity([string]$Path) {
    try {
        if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
            return [ordered]@{ path = $Path; bytes = $null; sha256 = "NOT_PUBLISHED"; error = $null }
        }
        $item = Get-Item -LiteralPath $Path -Force
        return [ordered]@{
            path = $Path; bytes = [long]$item.Length
            sha256 = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
            error = $null
        }
    } catch {
        return [ordered]@{ path = $Path; bytes = $null; sha256 = "UNAVAILABLE"; error = $_.Exception.Message }
    }
}
function Test-Sha256([object]$Value) {
    return ($Value -is [string] -and $Value -match '^[0-9a-fA-F]{64}$')
}
function Get-TreeBytes([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return [long]0 }
    [long]$total = 0
    foreach ($item in Get-ChildItem -LiteralPath $Path -File -Recurse -Force -ErrorAction Stop) {
        if ($item.Length -gt ([long]::MaxValue - $total)) { return [long]::MaxValue }
        $total += [long]$item.Length
    }
    return $total
}
function Test-HostRunReceipt(
    [object]$Receipt, [string]$ExpectedCapturePath, [object]$CaptureIdentity,
    [object]$PartialIdentity, [object]$ObservedExitCode, [string]$ExpectedRuntime,
    [string]$ExpectedAssemblySha256, [string]$ExpectedDepsSha256,
    [string]$ExpectedRuntimeConfigSha256, [string]$ExpectedAppHostSha256
) {
    $required = @(
        "capturePath", "captureSha256", "partialCaptureSha256", "captureStatus",
        "captureError", "hostReturnCode", "cleanupOutcome", "cleanupErrors",
        "operatingSystem", "runtime", "hostAssemblySha256", "depsJsonSha256",
        "runtimeConfigSha256", "appHostSha256", "nativeDependencies"
    )
    if ($Receipt -isnot [System.Management.Automation.PSCustomObject]) {
        return [pscustomobject]@{ valid = $false; error = "receipt root is not a JSON object"; cleanupFailed = $false; status = $null; hostReturnCode = $null }
    }
    $names = @($Receipt.PSObject.Properties.Name)
    foreach ($name in $required) {
        if ($names -notcontains $name) {
            return [pscustomobject]@{ valid = $false; error = "required receipt field is missing: $name"; cleanupFailed = $false; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
        }
    }
    try {
        if ([IO.Path]::GetFullPath([string]$Receipt.capturePath) -ine $ExpectedCapturePath) {
            throw "receipt capturePath does not match requested output"
        }
    } catch {
        return [pscustomobject]@{ valid = $false; error = $_.Exception.Message; cleanupFailed = $false; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    $statuses = @(
        "NOT_STARTED", "ERROR", "STARTUP_REFUSED", "PARTIAL", "PARTIAL_OUTPUT_CAP",
        "PARTIAL_OR_CAP_REACHED", "PARTIAL_UNSTABLE_BOUNDARY", "PARTIAL_NO_PROGRESS",
        "BOUNDARY_FAILURE", "CAPTURED_UNQUALIFIED", "PARTIAL_ERROR", "POSITIONING_FAILURE"
    )
    if ($Receipt.captureStatus -isnot [string] -or $statuses -notcontains $Receipt.captureStatus) {
        return [pscustomobject]@{ valid = $false; error = "captureStatus is absent or unknown"; cleanupFailed = $false; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    if ($Receipt.hostReturnCode -isnot [int] -and $Receipt.hostReturnCode -isnot [long]) {
        return [pscustomobject]@{ valid = $false; error = "hostReturnCode is not an integer"; cleanupFailed = $false; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    if ($ExpectedRuntime -and $Receipt.runtime -cne $ExpectedRuntime) {
        return [pscustomobject]@{ valid = $false; error = "runtime identity mismatch: expected '$ExpectedRuntime', received '$($Receipt.runtime)'"; cleanupFailed = $false; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    if ($Receipt.cleanupOutcome -notin @("PASS", "FAILED") -or $Receipt.cleanupErrors -isnot [array]) {
        return [pscustomobject]@{ valid = $false; error = "cleanupOutcome/cleanupErrors have invalid types or values"; cleanupFailed = $false; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    if ($null -ne $Receipt.captureError -and $Receipt.captureError -isnot [string]) {
        return [pscustomobject]@{ valid = $false; error = "captureError has an invalid type"; cleanupFailed = $false; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    $cleanupFailed = $Receipt.cleanupOutcome -eq "FAILED" -or $Receipt.cleanupErrors.Count -gt 0
    if ($Receipt.cleanupOutcome -eq "PASS" -and $Receipt.cleanupErrors.Count -gt 0) {
        return [pscustomobject]@{ valid = $false; error = "cleanupOutcome PASS contradicts non-empty cleanupErrors"; cleanupFailed = $true; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    foreach ($field in @("operatingSystem", "runtime")) {
        if ([string]::IsNullOrWhiteSpace([string]$Receipt.$field)) {
            return [pscustomobject]@{ valid = $false; error = "required runtime metadata is empty: $field"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
        }
    }
    if (-not (Test-Sha256 $Receipt.hostAssemblySha256) -or
        ($Receipt.depsJsonSha256 -ne "UNAVAILABLE" -and -not (Test-Sha256 $Receipt.depsJsonSha256)) -or
        ($Receipt.runtimeConfigSha256 -ne "UNAVAILABLE" -and -not (Test-Sha256 $Receipt.runtimeConfigSha256)) -or
        ($Receipt.appHostSha256 -ne "UNAVAILABLE" -and -not (Test-Sha256 $Receipt.appHostSha256)) -or
        $Receipt.nativeDependencies -isnot [System.Management.Automation.PSCustomObject]) {
        return [pscustomobject]@{ valid = $false; error = "host/runtime/dependency identity fields are invalid"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    if ($Receipt.hostAssemblySha256 -ine $ExpectedAssemblySha256 -or
        $Receipt.depsJsonSha256 -ine $ExpectedDepsSha256 -or
        $Receipt.runtimeConfigSha256 -ine $ExpectedRuntimeConfigSha256 -or
        $Receipt.appHostSha256 -ine $ExpectedAppHostSha256) {
        return [pscustomobject]@{ valid = $false; error = "host-run receipt executable/dependency/runtimeconfig identities do not match the pinned inputs"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    foreach ($dependency in $Receipt.nativeDependencies.PSObject.Properties) {
        if ($dependency.Value -isnot [System.Management.Automation.PSCustomObject] -or
            [string]::IsNullOrWhiteSpace([string]$dependency.Value.loadedPath) -or
            -not (Test-Sha256 $dependency.Value.sha256)) {
            return [pscustomobject]@{ valid = $false; error = "native dependency identity entry is invalid: $($dependency.Name)"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
        }
    }
    if ($Receipt.captureStatus -eq "CAPTURED_UNQUALIFIED" -and $Receipt.nativeDependencies.PSObject.Properties.Count -eq 0) {
        return [pscustomobject]@{ valid = $false; error = "completed capture has no observed native dependency identities"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    foreach ($claim in @(
        [pscustomobject]@{ label = "capture"; value = $Receipt.captureSha256; identity = $CaptureIdentity },
        [pscustomobject]@{ label = "partial capture"; value = $Receipt.partialCaptureSha256; identity = $PartialIdentity }
    )) {
        if ($claim.identity.error) {
            return [pscustomobject]@{ valid = $false; error = "$($claim.label) is unreadable: $($claim.identity.error)"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
        }
        if ($null -eq $claim.identity.bytes) {
            if ($claim.value -cne "NOT_PUBLISHED") {
                return [pscustomobject]@{ valid = $false; error = "$($claim.label) digest claims absent output"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
            }
        } elseif (-not (Test-Sha256 $claim.value) -or $claim.value -ine $claim.identity.sha256) {
            return [pscustomobject]@{ valid = $false; error = "$($claim.label) digest is missing, sentinel, or mismatched"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
        }
    }
    if ($null -ne $CaptureIdentity.bytes -and $null -ne $PartialIdentity.bytes) {
        return [pscustomobject]@{ valid = $false; error = "capture and partial outputs are both present"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    if ($Receipt.captureStatus -eq "CAPTURED_UNQUALIFIED" -and $null -eq $CaptureIdentity.bytes) {
        return [pscustomobject]@{ valid = $false; error = "completed capture status has no capture output"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    if ($null -ne $ObservedExitCode -and [int]$Receipt.hostReturnCode -ne [int]$ObservedExitCode) {
        return [pscustomobject]@{ valid = $false; error = "hostReturnCode contradicts observed process exit"; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
    }
    return [pscustomobject]@{ valid = $true; error = $null; cleanupFailed = $cleanupFailed; status = $Receipt.captureStatus; hostReturnCode = $Receipt.hostReturnCode }
}
function Invoke-BoundedTreeCleanup([Diagnostics.Process]$Process) {
    if ($null -eq $script:cleanupStopwatch) {
        $script:cleanupStopwatch = [Diagnostics.Stopwatch]::StartNew()
    }
    while ($script:cleanupAttempts -lt 2 -and
        $script:cleanupStopwatch.ElapsedMilliseconds -lt $script:cleanupBudgetMilliseconds) {
        $script:cleanupAttempts++
        $killRequested = $false
        try {
            if (-not $Process.HasExited) {
                $Process.Kill($true)
                $killRequested = $true
            }
        } catch {
            $script:cleanupFailure = $_.Exception.Message
        }

        $remaining = $script:cleanupBudgetMilliseconds - [int]$script:cleanupStopwatch.ElapsedMilliseconds
        if ($remaining -le 0) { break }
        try {
            if ($Process.WaitForExit([Math]::Min(5000, $remaining))) {
                $script:processTreeStatus = if ($killRequested) {
                    "TREE_KILL_REQUESTED_ROOT_EXITED"
                } else {
                    "ROOT_EXITED_TREE_UNVERIFIED"
                }
                return
            }
            $script:cleanupFailure = "Root process remained alive after bounded cleanup attempt $($script:cleanupAttempts)"
        } catch {
            $script:cleanupFailure = $_.Exception.Message
        }
    }
    try {
        if ($Process.HasExited) {
            if ($script:processTreeStatus -eq "UNKNOWN") { $script:processTreeStatus = "ROOT_EXITED_TREE_UNVERIFIED" }
        } else {
            $script:processTreeStatus = "ROOT_STILL_ALIVE_TREE_MAY_REMAIN"
            if (-not $script:cleanupFailure) { $script:cleanupFailure = "Cleanup budget exhausted with root still alive" }
        }
    } catch {
        $script:processTreeStatus = "PROCESS_STATE_UNAVAILABLE"
        if (-not $script:cleanupFailure) { $script:cleanupFailure = $_.Exception.Message }
    }
}
try {
    if ($StartScanline -ge 0 -and $StopScanline -lt 0) {
        throw "StartScanline requires StopScanline (positioning precedes a bounded observation window)."
    }
    Assert-Hash $hostFull $HostSha256 "Host apphost"
    Assert-Hash $assembly $AssemblySha256 "Host assembly"
    Assert-Hash $deps $DepsSha256 "Host dependency manifest"
    Assert-Hash $runtimeConfig $RuntimeConfigSha256 "Host runtime config"
    Assert-Hash $coreFull $CoreSha256 "MesenCE core"
    Assert-Hash $fixtureFull $FixtureSha256 "Original fixture"
    if ($LaunchMode -eq "DotNet") {
        Assert-Hash $dotnetFull $DotNetSha256 "DotNet executable"
        if ($ExpectedRuntime -notmatch '^\.NET [0-9]+\.[0-9]+\.[0-9]+([\-+][A-Za-z0-9.-]+)?$') {
            throw "ExpectedRuntime must be an exact FrameworkDescription such as '.NET 9.0.14'."
        }
    }
} catch {
    if (-not (Test-Path -LiteralPath $watchdogPath)) {
        $preflightReceipt = [ordered]@{
            schema = "mesence-capture-watchdog/2"; result = "PREFLIGHT_REFUSAL"
            refusal = $_.Exception.Message; started = $false
            strictStartupGateRequested = [bool]$StartupGate; effectiveArguments = @()
        }
        Write-TextCreateNew $watchdogPath ($preflightReceipt | ConvertTo-Json -Depth 8)
    }
    [Console]::Error.WriteLine("Preflight refused: $($_.Exception.Message)")
    exit 2
}
$hostIdentityBefore = @(
    (Get-FileHash -LiteralPath $hostFull -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $deps -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $runtimeConfig -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $coreFull -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $fixtureFull -Algorithm SHA256).Hash
)
if ($LaunchMode -eq "DotNet") {
    $hostIdentityBefore += (Get-FileHash -LiteralPath $dotnetFull -Algorithm SHA256).Hash
}
$campaignBytesBefore = if ($LaunchMode -eq "DotNet") { Get-TreeBytes $campaignRootFull } else { $null }
$campaignMonitorLimit = if ($LaunchMode -eq "DotNet") { $MaxCampaignOutputBytes - 65536 } else { $null }
if ($LaunchMode -eq "DotNet" -and $campaignBytesBefore -ge $campaignMonitorLimit) {
    $preflightReceipt = [ordered]@{
        schema = "mesence-capture-watchdog/2"; result = "PREFLIGHT_REFUSAL"
        refusal = "CAMPAIGN_OUTPUT_ROOT_AT_OR_ABOVE_MONITORED_THRESHOLD"
        started = $false; campaignOutputRoot = $campaignRootFull
        campaignOutputBytes = $campaignBytesBefore; campaignOutputThresholdBytes = $campaignMonitorLimit
        launchMode = $LaunchMode; launchExecutable = $dotnetFull
        managedAssemblyPath = $assembly; strictStartupGateRequested = [bool]$StartupGate
        effectiveArguments = @()
    }
    Write-TextCreateNew $watchdogPath ($preflightReceipt | ConvertTo-Json -Depth 8)
    [Console]::Error.WriteLine("Preflight refused: campaign output root is at or above the monitored stop threshold.")
    exit 2
}
$startInfo = [Diagnostics.ProcessStartInfo]::new()
$launchFile = if ($LaunchMode -eq "DotNet") { $dotnetFull } else { $hostFull }
$startInfo.FileName = $launchFile
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$captureArgs = @(
    "--capture", $coreFull, $CoreSha256, $Cpu, $fixtureFull, $FixtureSha256, $outputFull
)
if ($StopScanline -ge 0) { $captureArgs += @("--stop-scanline", [string]$StopScanline) }
if ($StartScanline -ge 0) { $captureArgs += @("--start-scanline", [string]$StartScanline) }
if ($EventAccounting) { $captureArgs += "--event-accounting" }
if ($StartupGate) { $captureArgs += "--startup-gate" }
$processArguments = if ($LaunchMode -eq "DotNet") { @($assembly) + $captureArgs } else { $captureArgs }
foreach ($argument in $processArguments) {
    [void]$startInfo.ArgumentList.Add($argument)
}

$process = [Diagnostics.Process]::new()
$process.StartInfo = $startInfo
$timedOut = $false
$started = $false
$processFailure = $null
$cleanupFailure = $null
$cleanupAttempts = 0
$processTreeStatus = "NOT_APPLICABLE"
$outputIncomplete = $false
$streamReadError = $null
$stdoutComplete = $false
$stderrComplete = $false
$stdoutDrain = $null
$stderrDrain = $null
$stdoutDrainTask = $null
$stderrDrainTask = $null
$streamOverflow = $false
$stdoutOverflowed = $false
$stderrOverflowed = $false
$campaignLimitExceeded = $false
$campaignBytesLastObserved = $campaignBytesBefore
$campaignMonitorError = $null
$stdoutOverflowSignal = [Threading.ManualResetEvent]::new($false)
$stderrOverflowSignal = [Threading.ManualResetEvent]::new($false)
$outputWaitMilliseconds = 2000
$cleanupBudgetMilliseconds = 10000
$cleanupStopwatch = $null
$script:cleanupFailure = $null
$script:cleanupAttempts = 0
$script:processTreeStatus = "NOT_APPLICABLE"
$script:cleanupBudgetMilliseconds = $cleanupBudgetMilliseconds
$script:cleanupStopwatch = $null
$exitCode = $null
$processId = $null
try {
    if (-not $process.Start()) { throw "Host process did not start" }
    $started = $true
    $processId = $process.Id
    $stdoutDrainTask = [MdiCaptureWatchdog.BoundedPipeDrain]::Start(
        $process.StandardOutput.BaseStream, $stdoutPath, $MaxStdoutBytes, $stdoutOverflowSignal)
    $stderrDrainTask = [MdiCaptureWatchdog.BoundedPipeDrain]::Start(
        $process.StandardError.BaseStream, $stderrPath, $MaxStderrBytes, $stderrOverflowSignal)

    $runClock = [Diagnostics.Stopwatch]::StartNew()
    while (-not $process.HasExited) {
        $stdoutOverflowed = $stdoutOverflowSignal.WaitOne(0)
        $stderrOverflowed = $stderrOverflowSignal.WaitOne(0)
        if ($stdoutOverflowed -or $stderrOverflowed) {
            $streamOverflow = $true
            $script:processTreeStatus = "UNKNOWN"
            Invoke-BoundedTreeCleanup $process
            break
        }
        if ($LaunchMode -eq "DotNet") {
            try {
                $campaignBytesLastObserved = Get-TreeBytes $campaignRootFull
                if ($campaignBytesLastObserved -gt $campaignMonitorLimit) {
                    $campaignLimitExceeded = $true
                    $script:processTreeStatus = "UNKNOWN"
                    Invoke-BoundedTreeCleanup $process
                    break
                }
            } catch {
                $campaignMonitorError = $_.Exception.Message
                $campaignLimitExceeded = $true
                $script:processTreeStatus = "UNKNOWN"
                Invoke-BoundedTreeCleanup $process
                break
            }
        }
        if ($runClock.ElapsedMilliseconds -ge ($TimeoutSeconds * 1000)) {
            $timedOut = $true
            $script:processTreeStatus = "UNKNOWN"
            Invoke-BoundedTreeCleanup $process
            break
        }
        [void]$process.WaitForExit(50)
    }
    if ($process.HasExited) {
        $exitCode = $process.ExitCode
        if ($null -ne $script:cleanupStopwatch) {
            $budgetRemaining = [Math]::Max(0, $script:cleanupBudgetMilliseconds - [int]$script:cleanupStopwatch.ElapsedMilliseconds)
            $outputWaitMilliseconds = [Math]::Min($outputWaitMilliseconds, $budgetRemaining)
        }
        $drainClock = [Diagnostics.Stopwatch]::StartNew()
        while ((-not $stdoutDrainTask.IsCompleted -or -not $stderrDrainTask.IsCompleted) -and
            $drainClock.ElapsedMilliseconds -lt $outputWaitMilliseconds) {
            $stdoutOverflowed = $stdoutOverflowed -or $stdoutOverflowSignal.WaitOne(0)
            $stderrOverflowed = $stderrOverflowed -or $stderrOverflowSignal.WaitOne(0)
            if ($stdoutOverflowed -or $stderrOverflowed) { $streamOverflow = $true }
            if ($LaunchMode -eq "DotNet" -and -not $campaignLimitExceeded) {
                try {
                    $campaignBytesLastObserved = Get-TreeBytes $campaignRootFull
                    if ($campaignBytesLastObserved -gt $campaignMonitorLimit) { $campaignLimitExceeded = $true }
                } catch {
                    $campaignMonitorError = $_.Exception.Message
                    $campaignLimitExceeded = $true
                }
            }
            if (($streamOverflow -or $campaignLimitExceeded) -and $script:cleanupAttempts -eq 0) {
                $script:processTreeStatus = "ROOT_EXITED_TREE_UNVERIFIED"
                Invoke-BoundedTreeCleanup $process
            }
            [void]$drainClock.ElapsedMilliseconds
            Start-Sleep -Milliseconds 25
        }
        if ($stdoutDrainTask.IsCompleted) {
            $stdoutDrain = $stdoutDrainTask.GetAwaiter().GetResult()
            $stdoutComplete = $stdoutDrain.Completed
        }
        if ($stderrDrainTask.IsCompleted) {
            $stderrDrain = $stderrDrainTask.GetAwaiter().GetResult()
            $stderrComplete = $stderrDrain.Completed
        }
        if (-not $stdoutComplete -or -not $stderrComplete) {
            $outputIncomplete = $true
            if (-not $streamReadError) { $streamReadError = "One or both redirected streams did not reach EOF inside the bounded output wait." }
            $script:processTreeStatus = "ROOT_EXITED_OUTPUT_STREAMS_INCOMPLETE_TREE_UNVERIFIED"
            try { $process.StandardOutput.Close() } catch {}
            try { $process.StandardError.Close() } catch {}
            $drainJoin = [Diagnostics.Stopwatch]::StartNew()
            while ((-not $stdoutDrainTask.IsCompleted -or -not $stderrDrainTask.IsCompleted) -and $drainJoin.ElapsedMilliseconds -lt 1000) {
                Start-Sleep -Milliseconds 25
            }
            if ($stdoutDrainTask.IsCompleted -and $null -eq $stdoutDrain) { $stdoutDrain = $stdoutDrainTask.GetAwaiter().GetResult() }
            if ($stderrDrainTask.IsCompleted -and $null -eq $stderrDrain) { $stderrDrain = $stderrDrainTask.GetAwaiter().GetResult() }
        }
    } else {
        $outputIncomplete = $true
    }
} catch {
    $processFailure = $_.Exception.Message
    if (-not $started) { $result = "PROCESS_LAUNCH_FAILURE" }
    else {
        $result = "PROCESS_MONITOR_FAILURE"
        $script:processTreeStatus = "UNKNOWN"
        Invoke-BoundedTreeCleanup $process
    }
}
finally {
    try { $process.StandardOutput.Close() } catch {}
    try { $process.StandardError.Close() } catch {}
    $process.Dispose()
    $stdoutOverflowSignal.Dispose()
    $stderrOverflowSignal.Dispose()
}
$cleanupFailure = $script:cleanupFailure
$cleanupAttempts = $script:cleanupAttempts
$processTreeStatus = $script:processTreeStatus

$stdoutOverflowed = $stdoutOverflowed -or ($null -ne $stdoutDrain -and $stdoutDrain.Overflowed)
$stderrOverflowed = $stderrOverflowed -or ($null -ne $stderrDrain -and $stderrDrain.Overflowed)
$streamOverflow = $streamOverflow -or $stdoutOverflowed -or $stderrOverflowed
$outputErrors = @()
foreach ($drain in @($stdoutDrain, $stderrDrain)) {
    if ($null -ne $drain -and $drain.Error) { $outputErrors += $drain.Error }
}
$outputWriteError = $outputErrors -join "; "
$stdoutLogInfo = Get-ObservedIdentity $stdoutPath
$stderrLogInfo = Get-ObservedIdentity $stderrPath
$hostRun = $null
if (Test-Path -LiteralPath $runReceiptPath -PathType Leaf) {
    try { $hostRun = Get-Content -LiteralPath $runReceiptPath -Raw | ConvertFrom-Json }
    catch { $hostRun = $null }
}
$inputPaths = @($hostFull, $assembly, $deps, $runtimeConfig, $coreFull, $fixtureFull)
if ($LaunchMode -eq "DotNet") { $inputPaths += $dotnetFull }
$hostIdentityAfter = @($inputPaths | ForEach-Object { Get-ObservedIdentity $_ })
$hostInputsStable = $true
for ($i = 0; $i -lt $hostIdentityBefore.Count; $i++) {
    if ($hostIdentityAfter[$i].sha256 -ne $hostIdentityBefore[$i]) { $hostInputsStable = $false }
}
$coreHashAfter = $hostIdentityAfter[4].sha256
$fixtureHashAfter = $hostIdentityAfter[5].sha256
$dotnetHashAfter = if ($LaunchMode -eq "DotNet") { $hostIdentityAfter[6].sha256 } else { $null }
$partialInfo = Get-ObservedIdentity $partialPath
$startupInfo = Get-ObservedIdentity $startupPath
$captureInfo = Get-ObservedIdentity $outputFull
$captureHash = $captureInfo.sha256
$partialHash = $partialInfo.sha256
$startupHash = $startupInfo.sha256
$captureDoc = $null
if ($captureHash -ne "NOT_PUBLISHED") { try { $captureDoc = Get-Content -LiteralPath $outputFull -Raw | ConvertFrom-Json } catch {} }
$startupDoc = $null
if ($startupHash -ne "NOT_PUBLISHED") { try { $startupDoc = Get-Content -LiteralPath $startupPath -Raw | ConvertFrom-Json } catch {} }
$bindingValid = $null -ne $startupDoc -and
    $startupDoc.schema -eq "mdi-startup-readback-v1" -and
    $startupDoc.preStepEligibility -eq "ELIGIBLE" -and
    $startupDoc.captureBindingStatus -eq "CAPTURE_SHA256_BOUND" -and
    $startupDoc.captureStepDisposition -eq "CAPTURE_OUTPUT_BOUND_AFTER_STEP" -and
    $startupDoc.readinessDisposition -eq "established-limited" -and
    (Test-Sha256 $startupDoc.captureSha256) -and
    (Test-Sha256 $captureHash) -and
    $startupDoc.captureSha256 -ieq $captureHash -and
    $null -ne $captureInfo.bytes -and
    -not $captureInfo.error
$receiptAssessment = $null
if ($null -ne $hostRun) {
    $expectedRuntimeReceipt = if ($LaunchMode -eq "DotNet") { $ExpectedRuntime } else { $null }
    $receiptAssessment = Test-HostRunReceipt $hostRun $outputFull $captureInfo $partialInfo $exitCode $expectedRuntimeReceipt `
        $AssemblySha256 $DepsSha256 $RuntimeConfigSha256 $HostSha256
}
$hostRunFileExists = Test-Path -LiteralPath $runReceiptPath -PathType Leaf
$campaignBytesBeforeReceipt = $null
$campaignOutputSizeError = $null
if ($LaunchMode -eq "DotNet") {
    try {
        $campaignBytesBeforeReceipt = Get-TreeBytes $campaignRootFull
        if ($campaignBytesBeforeReceipt -gt $campaignMonitorLimit) { $campaignLimitExceeded = $true }
    } catch {
        $campaignMonitorError = $_.Exception.Message
        $campaignOutputSizeError = $campaignMonitorError
        $campaignLimitExceeded = $true
    }
}
$result = if ($campaignMonitorError) { "CAMPAIGN_OUTPUT_MONITOR_FAILURE" }
    elseif ($streamOverflow -or $campaignLimitExceeded) { "OUTPUT_LIMIT_EXCEEDED" }
    elseif ($timedOut) { "WATCHDOG_TIMEOUT" }
    elseif ($outputIncomplete) { "INCOMPLETE_OUTPUT_CLEANUP_UNCERTAIN" }
    elseif ($processFailure -and -not $started) { "PROCESS_LAUNCH_FAILURE" }
    elseif ($processFailure) { "PROCESS_MONITOR_FAILURE" }
    elseif ($null -ne $receiptAssessment -and $receiptAssessment.valid -and $receiptAssessment.status -eq "STARTUP_REFUSED") { "STARTUP_REFUSAL" }
    elseif ($null -ne $receiptAssessment -and $receiptAssessment.valid -and $receiptAssessment.status -eq "BOUNDARY_FAILURE") { "BOUNDARY_REFUSAL" }
    elseif ($null -ne $receiptAssessment -and $receiptAssessment.valid -and $receiptAssessment.status -eq "POSITIONING_FAILURE") { "POSITIONING_REFUSAL" }
    elseif ($null -ne $exitCode -and $exitCode -ne 0) { "PROCESS_EXITED_NONZERO" }
    elseif ($hostRunFileExists -and $null -eq $hostRun) { "MALFORMED_HOST_RUN_RECEIPT" }
    elseif (-not $hostRunFileExists -and $started) { "MISSING_HOST_RUN_RECEIPT" }
    elseif ($receiptAssessment.cleanupFailed) { "CLEANUP_FAILURE" }
    elseif ($LaunchMode -eq "DotNet" -and $null -ne $hostRun -and $hostRun.runtime -cne $ExpectedRuntime) { "RUNTIME_IDENTITY_MISMATCH" }
    elseif (-not $hostInputsStable) { "PINNED_INPUT_CHANGED" }
    elseif ($cleanupFailure -or $processTreeStatus -in @("ROOT_STILL_ALIVE_TREE_MAY_REMAIN", "PROCESS_STATE_UNAVAILABLE", "OUTPUT_STREAM_READ_FAILURE_TREE_UNVERIFIED")) { "CLEANUP_FAILURE" }
    elseif ($outputIncomplete -or -not $stdoutComplete -or -not $stderrComplete) { "INCOMPLETE_OUTPUT_CLEANUP_UNCERTAIN" }
    elseif ($outputWriteError) { "EVIDENCE_LOG_WRITE_FAILURE" }
    elseif ($null -eq $receiptAssessment -or -not $receiptAssessment.valid) { "INVALID_HOST_RUN_RECEIPT" }
    elseif ($receiptAssessment.status -ne "CAPTURED_UNQUALIFIED") { "PARTIAL_CAPTURE_ONLY" }
    elseif ($receiptAssessment.hostReturnCode -ne 0) { "PROCESS_EXITED_NONZERO" }
    elseif ($StartupGate -and -not $bindingValid) { "STARTUP_SIDECAR_BINDING_INVALID" }
    else { "SUCCESSFUL_PROCESS_EXIT" }
$hostRunReceiptStatus = if (-not $hostRunFileExists) { "MISSING" }
    elseif ($null -eq $hostRun) { "MALFORMED_JSON" }
    elseif ($null -eq $receiptAssessment -or -not $receiptAssessment.valid) { "INVALID_OPERATIONAL_RECEIPT" }
    else { "VALID_OPERATIONAL_RECEIPT" }
$receipt = [ordered]@{
    schema = "mesence-capture-watchdog/2"
    result = $result
    started = $started
    processFailure = $processFailure
    cleanupFailure = $cleanupFailure
    cleanupAttempts = $cleanupAttempts
    processTreeStatus = $processTreeStatus
    processId = $processId
    observedProcessExitCode = $exitCode
    timedOut = $timedOut
    outputLimitExceeded = ($streamOverflow -or $campaignLimitExceeded)
    streamLimitExceeded = $streamOverflow
    campaignOutputLimitExceeded = $campaignLimitExceeded
    campaignOutputMonitorError = $campaignMonitorError
    outputIncomplete = $outputIncomplete
    stdoutComplete = $stdoutComplete
    stderrComplete = $stderrComplete
    streamReadError = $streamReadError
    operationalReceiptValid = ($null -ne $receiptAssessment -and $receiptAssessment.valid)
    operationalReceiptError = if ($null -eq $receiptAssessment) { "NOT_AVAILABLE" } else { $receiptAssessment.error }
    captureStatus = if ($null -eq $receiptAssessment) { "NOT_AVAILABLE" } else { $receiptAssessment.status }
    captureDisposition = if ($result -eq "SUCCESSFUL_PROCESS_EXIT") { "COMPLETED_CAPTURE" } elseif ($result -eq "PARTIAL_CAPTURE_ONLY") { "PARTIAL_OR_UNQUALIFIED_CAPTURE" } else { "NOT_QUALIFIED" }
    timeoutSeconds = $TimeoutSeconds
    launchMode = $LaunchMode
    launchExecutable = $launchFile
    dotNetExecutablePath = if ($LaunchMode -eq "DotNet") { $dotnetFull } else { $null }
    dotNetExecutableSha256 = $dotnetHashAfter
    managedAssemblyPath = $assembly
    expectedRuntime = if ($LaunchMode -eq "DotNet") { $ExpectedRuntime } else { $null }
    actualRuntime = if ($null -eq $hostRun) { $null } else { $hostRun.runtime }
    pinnedInputPaths = [ordered]@{
        hostAppHost = $hostFull; managedAssembly = $assembly; deps = $deps
        runtimeConfig = $runtimeConfig; core = $coreFull; fixture = $fixtureFull
        dotNet = if ($LaunchMode -eq "DotNet") { $dotnetFull } else { $null }
    }
    strictStartupGateRequested = [bool]$StartupGate
    startScanlineRequested = if ($StartScanline -ge 0) { $StartScanline } else { $null }
    effectiveArguments = @($processArguments)
    stdout = [ordered]@{
        path = $stdoutPath; bytesObserved = if ($null -eq $stdoutDrain) { $null } else { $stdoutDrain.BytesObserved }
        bytesRetained = if ($null -eq $stdoutDrain) { $stdoutLogInfo.bytes } else { $stdoutDrain.BytesRetained }
        byteLimit = $MaxStdoutBytes; truncated = $stdoutOverflowed
        completed = $stdoutComplete; error = if ($null -eq $stdoutDrain) { $null } else { $stdoutDrain.Error }
        sha256 = $stdoutLogInfo.sha256
    }
    stderr = [ordered]@{
        path = $stderrPath; bytesObserved = if ($null -eq $stderrDrain) { $null } else { $stderrDrain.BytesObserved }
        bytesRetained = if ($null -eq $stderrDrain) { $stderrLogInfo.bytes } else { $stderrDrain.BytesRetained }
        byteLimit = $MaxStderrBytes; truncated = $stderrOverflowed
        completed = $stderrComplete; error = if ($null -eq $stderrDrain) { $null } else { $stderrDrain.Error }
        sha256 = $stderrLogInfo.sha256
    }
        campaignOutput = if ($LaunchMode -eq "DotNet") {
        [ordered]@{
            root = $campaignRootFull; hardEnforced = $false
            monitoredStopThresholdBytes = $campaignMonitorLimit
            requestedMaximumBytes = $MaxCampaignOutputBytes
            bytesBefore = $campaignBytesBefore; bytesBeforeReceipt = $campaignBytesBeforeReceipt
            bytesObservedDuringRun = $campaignBytesLastObserved
            monitorError = $campaignOutputSizeError
        }
    } else { $null }
    hostSha256 = $hostIdentityAfter[0].sha256
    assemblySha256 = $hostIdentityAfter[1].sha256
    depsSha256 = $hostIdentityAfter[2].sha256
    runtimeConfigSha256 = $hostIdentityAfter[3].sha256
    postRunInputIdentities = $hostIdentityAfter
    coreSha256After = $coreHashAfter
    originalFixtureSha256After = $fixtureHashAfter
    pinnedInputsStable = $hostInputsStable
    capturePublished = ($captureHash -ne "NOT_PUBLISHED")
    capture = $captureInfo
    capturePath = $outputFull
    captureSha256 = $captureHash
    partialCapture = $partialInfo
    startupReadback = $startupInfo
    startupSidecarBindingValid = $bindingValid
    hostRunReceiptStatus = $hostRunReceiptStatus
    hostCleanupOutcome = if ($null -eq $hostRun) { "NOT_REPORTED" } else { $hostRun.cleanupOutcome }
    hostRunReceipt = if ($null -eq $hostRun) { "NOT_PUBLISHED" } else { $runReceiptPath }
    stdoutPath = $stdoutPath
    stderrPath = $stderrPath
    outputWriteError = $outputWriteError
    stagingDestination = $stagingPath
    emulatorHomeDestination = $homePath
    externalWriterLimitation = "Hashes are preflight and post-run identities; a privileged concurrent writer can still mutate source paths between checks."
}
$receiptWriteFailure = $null
try {
    $receiptJson = $receipt | ConvertTo-Json -Depth 8
    $receiptBytes = [Text.UTF8Encoding]::new($false).GetBytes($receiptJson + [Environment]::NewLine)
    $receiptStream = [IO.File]::Open($watchdogPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $receiptStream.Write($receiptBytes, 0, $receiptBytes.Length) } finally { $receiptStream.Dispose() }
} catch {
    $receiptWriteFailure = $_.Exception.Message
    [Console]::Error.WriteLine("WATCHDOG_RECEIPT_PUBLICATION_FAILURE: " + $receiptWriteFailure)
}
if ($timedOut) { exit 124 }
if ($result -eq "PROCESS_LAUNCH_FAILURE") { exit 3 }
if (-not $hostInputsStable) { exit 125 }
if ($receiptWriteFailure) { exit 126 }
if ($result -ne "SUCCESSFUL_PROCESS_EXIT") { if ($exitCode -ne 0 -and $null -ne $exitCode) { exit $exitCode }; exit 1 }
exit $exitCode
