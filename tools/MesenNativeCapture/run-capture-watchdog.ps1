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
    [switch]$EventAccounting
)

$ErrorActionPreference = "Stop"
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

function Assert-Hash([string]$Path, [string]$Expected, [string]$Label) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "$Label is missing: $Path" }
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne $Expected.ToUpperInvariant()) { throw "$Label SHA-256 mismatch: $actual" }
}

Assert-Hash $hostFull $HostSha256 "Host apphost"
Assert-Hash $assembly $AssemblySha256 "Host assembly"
Assert-Hash $deps $DepsSha256 "Host dependency manifest"
Assert-Hash $runtimeConfig $RuntimeConfigSha256 "Host runtime config"
Assert-Hash $coreFull $CoreSha256 "MesenCE core"
Assert-Hash $fixtureFull $FixtureSha256 "Original synthetic fixture"
$hostIdentityBefore = @(
    (Get-FileHash -LiteralPath $hostFull -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $deps -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $runtimeConfig -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $coreFull -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $fixtureFull -Algorithm SHA256).Hash
)
foreach ($path in @($outputFull, $outputFull + ".partial.json", $runReceiptPath, $watchdogPath, $stdoutPath, $stderrPath)) {
    if (Test-Path -LiteralPath $path) { throw "Attempt output already exists: $path" }
}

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
foreach ($argument in $captureArgs) {
    [void]$startInfo.ArgumentList.Add($argument)
}

$process = [Diagnostics.Process]::new()
$process.StartInfo = $startInfo
$timedOut = $false
$exitCode = $null
$processId = $null
$stdout = ""
$stderr = ""
try {
    if (-not $process.Start()) { throw "Host process did not start" }
    $processId = $process.Id
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        $timedOut = $true
        $process.Kill($true)
        [void]$process.WaitForExit(10000)
    }
    if (-not $process.HasExited) { throw "Watchdog kill did not reap host process within 10 seconds" }
    $exitCode = $process.ExitCode
    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()
}
finally {
    $process.Dispose()
}

[IO.File]::WriteAllText($stdoutPath, $stdout)
[IO.File]::WriteAllText($stderrPath, $stderr)
$hostRun = $null
if (Test-Path -LiteralPath $runReceiptPath -PathType Leaf) {
    $hostRun = Get-Content -LiteralPath $runReceiptPath -Raw | ConvertFrom-Json
}
$hostIdentityAfter = @(
    (Get-FileHash -LiteralPath $hostFull -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $deps -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $runtimeConfig -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $coreFull -Algorithm SHA256).Hash,
    (Get-FileHash -LiteralPath $fixtureFull -Algorithm SHA256).Hash
)
$hostInputsStable = (($hostIdentityBefore -join ",") -ceq ($hostIdentityAfter -join ","))
$coreHashAfter = $hostIdentityAfter[4]
$fixtureHashAfter = $hostIdentityAfter[5]
$receipt = [ordered]@{
    result = if ($timedOut) { "WATCHDOG_TIMEOUT" } elseif (-not $hostInputsStable) { "PINNED_INPUT_CHANGED" } elseif ($exitCode -eq 0) { "PROCESS_EXITED_ZERO" } else { "PROCESS_EXITED_NONZERO" }
    started = $true
    processId = $processId
    observedProcessExitCode = $exitCode
    timedOut = $timedOut
    timeoutSeconds = $TimeoutSeconds
    hostSha256 = (Get-FileHash -LiteralPath $hostFull -Algorithm SHA256).Hash
    assemblySha256 = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash
    depsSha256 = (Get-FileHash -LiteralPath $deps -Algorithm SHA256).Hash
    runtimeConfigSha256 = (Get-FileHash -LiteralPath $runtimeConfig -Algorithm SHA256).Hash
    coreSha256After = $coreHashAfter
    originalFixtureSha256After = $fixtureHashAfter
    pinnedInputsStable = $hostInputsStable
    capturePublished = Test-Path -LiteralPath $outputFull -PathType Leaf
    captureSha256 = if (Test-Path -LiteralPath $outputFull -PathType Leaf) { (Get-FileHash -LiteralPath $outputFull -Algorithm SHA256).Hash } else { "NOT_PUBLISHED" }
    hostCleanupOutcome = if ($null -eq $hostRun) { "NOT_REPORTED" } else { $hostRun.cleanupOutcome }
    hostRunReceipt = if ($null -eq $hostRun) { "NOT_PUBLISHED" } else { $runReceiptPath }
    stdoutPath = $stdoutPath
    stderrPath = $stderrPath
    externalWriterLimitation = "Hashes are preflight and post-run identities; a privileged concurrent writer can still mutate source paths between checks."
}
$receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $watchdogPath -Encoding utf8
if ($timedOut) { exit 124 }
if (-not $hostInputsStable) { exit 125 }
exit $exitCode
