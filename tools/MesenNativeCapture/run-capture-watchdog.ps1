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
    [switch]$EventAccounting,
    [switch]$StartupGate
)

$ErrorActionPreference = "Stop"
if ($PSVersionTable.PSVersion.Major -lt 7 -or ($PSVersionTable.PSVersion.Major -eq 7 -and $PSVersionTable.PSVersion.Minor -lt 2)) {
    throw "This watchdog requires PowerShell 7.2 or later; Windows PowerShell 5.1 is unsupported."
}
$hostFull = [IO.Path]::GetFullPath($HostExe)
$assembly = [IO.Path]::ChangeExtension($hostFull, ".dll")
$deps = [IO.Path]::ChangeExtension($assembly, ".deps.json")
$runtimeConfig = [IO.Path]::ChangeExtension($assembly, ".runtimeconfig.json")
$coreFull = [IO.Path]::GetFullPath($CoreDll)
$fixtureFull = [IO.Path]::GetFullPath($OriginalFixture)
$outputFull = [IO.Path]::GetFullPath($OutputJson)
$stdoutPath = $outputFull + ".stdout.log"
$stderrPath = $outputFull + ".stderr.log"
$runReceiptPath = $outputFull + ".host-run.json"
$watchdogPath = $outputFull + ".watchdog.json"
$partialPath = $outputFull + ".partial.json"
$startupPath = $outputFull + ".startup-readback.json"
$stagingPath = $outputFull + ".inputs"
$homePath = $outputFull + ".home"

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
    Write-Error "Preflight refused: one or more attempt destinations already exist."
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
try {
    Assert-Hash $hostFull $HostSha256 "Host apphost"
    Assert-Hash $assembly $AssemblySha256 "Host assembly"
    Assert-Hash $deps $DepsSha256 "Host dependency manifest"
    Assert-Hash $runtimeConfig $RuntimeConfigSha256 "Host runtime config"
    Assert-Hash $coreFull $CoreSha256 "MesenCE core"
    Assert-Hash $fixtureFull $FixtureSha256 "Original fixture"
} catch {
    if (-not (Test-Path -LiteralPath $watchdogPath)) {
        $preflightReceipt = [ordered]@{
            schema = "mesence-capture-watchdog/2"; result = "PREFLIGHT_REFUSAL"
            refusal = $_.Exception.Message; started = $false
            strictStartupGateRequested = [bool]$StartupGate; effectiveArguments = @()
        }
        Write-TextCreateNew $watchdogPath ($preflightReceipt | ConvertTo-Json -Depth 8)
    }
    Write-Error "Preflight refused: $($_.Exception.Message)"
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
$startInfo = [Diagnostics.ProcessStartInfo]::new()
$startInfo.FileName = $hostFull
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$captureArgs = @(
    "--capture", $coreFull, $CoreSha256, $Cpu, $fixtureFull, $FixtureSha256, $outputFull
)
if ($StopScanline -ge 0) { $captureArgs += @("--stop-scanline", [string]$StopScanline) }
if ($EventAccounting) { $captureArgs += "--event-accounting" }
if ($StartupGate) { $captureArgs += "--startup-gate" }
foreach ($argument in $captureArgs) {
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
$exitCode = $null
$processId = $null
$stdout = ""
$stderr = ""
try {
    if (-not $process.Start()) { throw "Host process did not start" }
    $started = $true
    $processId = $process.Id
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        $timedOut = $true
        $processTreeStatus = "UNKNOWN"
        for ($attempt = 1; $attempt -le 2; $attempt++) {
            $cleanupAttempts++
            try {
                $treeKillRequested = $false
                if (-not $process.HasExited) { $process.Kill($true); $treeKillRequested = $true }
                if ($process.WaitForExit(5000)) {
                    $processTreeStatus = if ($treeKillRequested) { "TREE_KILL_REQUESTED_ROOT_EXITED" } else { "ROOT_EXITED_TREE_UNVERIFIED" }
                    break
                }
                $cleanupFailure = "Process remained alive after bounded cleanup attempt $attempt"
            } catch {
                $cleanupFailure = $_.Exception.Message
                if ($process.HasExited) {
                    $processTreeStatus = "UNKNOWN_ROOT_EXITED_AFTER_KILL_ERROR"
                    break
                }
            }
        }
        if (-not $process.HasExited) {
            $processTreeStatus = "ROOT_STILL_ALIVE_TREE_MAY_REMAIN"
            if (-not $cleanupFailure) { $cleanupFailure = "Process tree remained alive after two bounded cleanup attempts" }
        }
    }
    if ($process.HasExited) {
        $exitCode = $process.ExitCode
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
    }
} catch {
    $processFailure = $_.Exception.Message
    if (-not $started) { $result = "PROCESS_LAUNCH_FAILURE" }
    else {
        $result = "PROCESS_MONITOR_FAILURE"
        $processTreeStatus = "UNKNOWN"
        for ($attempt = 1; $attempt -le 2; $attempt++) {
            $cleanupAttempts++
            try {
                $treeKillRequested = $false
                if (-not $process.HasExited) { $process.Kill($true); $treeKillRequested = $true }
                if ($process.WaitForExit(5000)) {
                    $processTreeStatus = if ($treeKillRequested) { "TREE_KILL_REQUESTED_ROOT_EXITED" } else { "ROOT_EXITED_TREE_UNVERIFIED" }
                    break
                }
                $cleanupFailure = "Process remained alive after bounded monitor-failure cleanup attempt $attempt"
            } catch {
                $cleanupFailure = $_.Exception.Message
                if ($process.HasExited) {
                    $processTreeStatus = "UNKNOWN_ROOT_EXITED_AFTER_KILL_ERROR"
                    break
                }
            }
        }
        if (-not $process.HasExited) {
            $processTreeStatus = "ROOT_STILL_ALIVE_TREE_MAY_REMAIN"
            if (-not $cleanupFailure) { $cleanupFailure = "Process tree remained alive after two bounded cleanup attempts" }
        }
    }
}
finally {
    $process.Dispose()
}

$outputWriteError = $null
try {
    Write-TextCreateNew $stdoutPath $stdout
    Write-TextCreateNew $stderrPath $stderr
} catch { $outputWriteError = $_.Exception.Message }
$hostRun = $null
if (Test-Path -LiteralPath $runReceiptPath -PathType Leaf) {
    try { $hostRun = Get-Content -LiteralPath $runReceiptPath -Raw | ConvertFrom-Json }
    catch { $hostRun = $null }
}
$inputPaths = @($hostFull, $assembly, $deps, $runtimeConfig, $coreFull, $fixtureFull)
$hostIdentityAfter = @($inputPaths | ForEach-Object { Get-ObservedIdentity $_ })
$hostInputsStable = $true
for ($i = 0; $i -lt $hostIdentityBefore.Count; $i++) {
    if ($hostIdentityAfter[$i].sha256 -ne $hostIdentityBefore[$i]) { $hostInputsStable = $false }
}
$coreHashAfter = $hostIdentityAfter[4].sha256
$fixtureHashAfter = $hostIdentityAfter[5].sha256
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
$expectedBoundHash = if ($captureHash -ne "NOT_PUBLISHED") { $captureHash } else { $partialHash }
$bindingValid = $null -ne $startupDoc -and ($startupDoc.captureSha256 -eq $expectedBoundHash)
$result = if ($timedOut) { "WATCHDOG_TIMEOUT" } elseif ($cleanupFailure) { "CLEANUP_FAILURE" } elseif (-not $hostInputsStable) { "PINNED_INPUT_CHANGED" } elseif ($outputWriteError) { "EVIDENCE_LOG_WRITE_FAILURE" } elseif ($null -eq $hostRun -and (Test-Path -LiteralPath $runReceiptPath)) { "MALFORMED_HOST_RUN_RECEIPT" } elseif ($null -eq $hostRun -and $started) { "MISSING_HOST_RUN_RECEIPT" } elseif ($null -ne $hostRun -and $hostRun.captureStatus -match "STARTUP") { "STARTUP_REFUSAL" } elseif ($null -ne $hostRun -and $hostRun.captureStatus -match "BOUNDARY") { "BOUNDARY_REFUSAL" } elseif ($processFailure -and -not $started) { "PROCESS_LAUNCH_FAILURE" } elseif ($processFailure) { "PROCESS_MONITOR_FAILURE" } elseif ($exitCode -ne 0) { "PROCESS_EXITED_NONZERO" } elseif ($null -eq $hostRun) { "PROCESS_EXITED_ZERO_WITHOUT_RECEIPT" } elseif ($StartupGate -and -not $bindingValid) { "STARTUP_SIDECAR_BINDING_INVALID" } else { "SUCCESSFUL_PROCESS_EXIT" }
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
    timeoutSeconds = $TimeoutSeconds
    strictStartupGateRequested = [bool]$StartupGate
    effectiveArguments = @($captureArgs)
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
    hostRunReceiptStatus = if (Test-Path -LiteralPath $runReceiptPath -PathType Leaf) { if ($null -eq $hostRun) { "MALFORMED" } else { "PARSED" } } else { "MISSING" }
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
