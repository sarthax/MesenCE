param(
    [string]$WatchdogPath = (Join-Path $PSScriptRoot "..\MesenNativeCapture\run-capture-watchdog.ps1"),
    [string]$EvidenceRoot = (Join-Path ([IO.Path]::GetTempPath()) ("mdi-watchdog-synthetic-" + [guid]::NewGuid().ToString("N"))),
    [switch]$Inner,
    [ValidateRange(30, 600)][int]$OuterTimeoutSeconds = 180
)

$ErrorActionPreference = "Stop"
$WatchdogPath = [IO.Path]::GetFullPath($WatchdogPath)
$EvidenceRoot = [IO.Path]::GetFullPath($EvidenceRoot)
if ($PSVersionTable.PSVersion.Major -lt 7 -or
    ($PSVersionTable.PSVersion.Major -eq 7 -and $PSVersionTable.PSVersion.Minor -lt 2)) {
    throw "Synthetic watchdog suite requires PowerShell 7.2 or later."
}
if (-not $Inner) {
    if (Test-Path -LiteralPath $EvidenceRoot) { throw "Evidence root already exists: $EvidenceRoot" }
    New-Item -ItemType Directory -Path $EvidenceRoot | Out-Null
    $pwshPath = Join-Path $PSHOME "pwsh.exe"
    $runner = [Diagnostics.ProcessStartInfo]::new()
    $runner.FileName = $pwshPath
    $runner.UseShellExecute = $false
    foreach ($arg in @(
        "-NoLogo", "-NoProfile", "-File", $PSCommandPath,
        "-WatchdogPath", $WatchdogPath, "-EvidenceRoot", $EvidenceRoot,
        "-OuterTimeoutSeconds", "$OuterTimeoutSeconds", "-Inner"
    )) { [void]$runner.ArgumentList.Add($arg) }
    $suite = [Diagnostics.Process]::new()
    $suite.StartInfo = $runner
    $outerTimedOut = $false
    $suiteExit = $null
    try {
        if (-not $suite.Start()) { throw "Could not start bounded inner synthetic suite" }
        if (-not $suite.WaitForExit($OuterTimeoutSeconds * 1000)) {
            $outerTimedOut = $true
            try { $suite.Kill($true); [void]$suite.WaitForExit(5000) } catch {}
        }
        if ($suite.HasExited) { $suiteExit = $suite.ExitCode }
    } finally {
        if (-not $suite.HasExited) {
            try { $suite.Kill($true); [void]$suite.WaitForExit(5000) } catch {}
        }
        $suite.Dispose()
        $syntheticExe = Join-Path $EvidenceRoot "SyntheticCaptureHost.exe"
        $tracked = [System.Collections.Generic.List[Diagnostics.Process]]::new()
        foreach ($pidFile in Get-ChildItem -LiteralPath $EvidenceRoot -Filter "child.pid" -File -Recurse -ErrorAction SilentlyContinue) {
            try {
                $parts = (Get-Content -LiteralPath $pidFile.FullName -Raw).Trim().Split("|", 2)
                $childPid = [int]$parts[0]
                if ($parts.Count -ne 2 -or [IO.Path]::GetFullPath($parts[1]) -ine [IO.Path]::GetFullPath($syntheticExe)) { continue }
                $child = [Diagnostics.Process]::GetProcessById($childPid)
                if ([IO.Path]::GetFullPath($child.MainModule.FileName) -ieq [IO.Path]::GetFullPath($syntheticExe)) {
                    try { $child.Kill($true) } catch {}
                    $tracked.Add($child)
                } else { $child.Dispose() }
            } catch {}
        }
        $cleanupClock = [Diagnostics.Stopwatch]::StartNew()
        foreach ($child in $tracked) {
            try {
                $left = [Math]::Max(0, 5000 - [int]$cleanupClock.ElapsedMilliseconds)
                if ($left -gt 0) { [void]$child.WaitForExit($left) }
            } catch {} finally { $child.Dispose() }
        }
        if ($outerTimedOut) {
            Set-Content -LiteralPath (Join-Path $EvidenceRoot "outer-timeout.txt") -Value "Suite exceeded $OuterTimeoutSeconds seconds; synthetic process cleanup attempted." -NoNewline
        }
    }
    if ($outerTimedOut) { throw "Synthetic suite exceeded outer deadline of $OuterTimeoutSeconds seconds; evidence retained at $EvidenceRoot" }
    if ($suiteExit -ne 0) { throw "Inner synthetic suite failed with exit code $suiteExit; evidence retained at $EvidenceRoot" }
    "OUTER_DEADLINE_SECONDS=$OuterTimeoutSeconds"
    "EvidenceRoot=$EvidenceRoot"
    exit 0
}
if (-not (Test-Path -LiteralPath $EvidenceRoot -PathType Container)) { throw "Inner suite evidence root missing: $EvidenceRoot" }

function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERTION FAILED: $Message (evidence: $EvidenceRoot)" }
}
function Get-Sha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

$compiler = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw "Synthetic .NET Framework compiler not found: $compiler"
}
$hostExe = Join-Path $EvidenceRoot "SyntheticCaptureHost.exe"
$source = Join-Path $PSScriptRoot "SyntheticCaptureHost.cs"
& $compiler /nologo "/out:$hostExe" $source
if ($LASTEXITCODE -ne 0) { throw "Synthetic child compilation failed: $LASTEXITCODE" }
$hostDll = [IO.Path]::ChangeExtension($hostExe, ".dll")
$deps = [IO.Path]::ChangeExtension($hostDll, ".deps.json")
$runtime = [IO.Path]::ChangeExtension($hostDll, ".runtimeconfig.json")
Set-Content -LiteralPath $hostDll -Value "synthetic assembly sidecar" -NoNewline
Set-Content -LiteralPath $deps -Value "{}" -NoNewline
Set-Content -LiteralPath $runtime -Value "{}" -NoNewline
$fixtureRoot = Join-Path $EvidenceRoot "synthetic paths with spaces"
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
$core = Join-Path $fixtureRoot "synthetic core.dll"
Set-Content -LiteralPath $core -Value "synthetic core bytes only" -NoNewline
$fixtureTemplate = Join-Path $fixtureRoot "original fixture.nes"
Set-Content -LiteralPath $fixtureTemplate -Value "synthetic fixture bytes only" -NoNewline
$coreHash = Get-Sha256 $core
$pwsh = Join-Path $PSHOME "pwsh.exe"
$results = [System.Collections.Generic.List[object]]::new()

function Invoke-SyntheticCase(
    [string]$Name, [string]$Mode, [switch]$StartupGate,
    [int]$TimeoutSeconds = 10, [switch]$WrongCoreHash, [string]$HostPath = $hostExe,
    [ValidateSet("NES", "PCE")][string]$Cpu = "NES", [int]$Scanline = 250
) {
    $case = Join-Path $fixtureRoot $Name
    New-Item -ItemType Directory -Path $case | Out-Null
    $output = Join-Path $case "capture output.json"
    $fixture = Join-Path $case "fixture input.nes"
    Copy-Item -LiteralPath $fixtureTemplate -Destination $fixture
    $argsPath = Join-Path $case "effective-argv.json"
    $countPath = Join-Path $case "launch-count.txt"
    $pidPath = Join-Path $case "child.pid"
    $wrapperLog = Join-Path $case "wrapper-output.log"
    $env:SYNTH_MODE = $Mode
    $env:SYNTH_ARGS_OUT = $argsPath
    $env:SYNTH_LAUNCH_COUNT = $countPath
    $env:SYNTH_CHILD_PID = $pidPath

    $hostAssembly = [IO.Path]::ChangeExtension($HostPath, ".dll")
    $hostDeps = [IO.Path]::ChangeExtension($hostAssembly, ".deps.json")
    $hostRuntime = [IO.Path]::ChangeExtension($hostAssembly, ".runtimeconfig.json")
    $expectedCoreHash = if ($WrongCoreHash) { "0" * 64 } else { $coreHash }
    $childArgs = @(
        "-NoLogo", "-NoProfile", "-File", $WatchdogPath,
        "-HostExe", $HostPath, "-HostSha256", (Get-Sha256 $HostPath),
        "-AssemblySha256", (Get-Sha256 $hostAssembly),
        "-DepsSha256", (Get-Sha256 $hostDeps),
        "-RuntimeConfigSha256", (Get-Sha256 $hostRuntime),
        "-CoreDll", $core, "-CoreSha256", $expectedCoreHash,
        "-Cpu", $Cpu, "-OriginalFixture", $fixture,
        "-FixtureSha256", (Get-Sha256 $fixture), "-OutputJson", $output,
        "-TimeoutSeconds", "$TimeoutSeconds", "-StopScanline", "$Scanline", "-EventAccounting"
    )
    if ($StartupGate) { $childArgs += "-StartupGate" }
    $wrapperOutput = @(& $pwsh @childArgs 2>&1)
    $processExit = $LASTEXITCODE
    Set-Content -LiteralPath $wrapperLog -Value ($wrapperOutput -join [Environment]::NewLine)
    $receiptPath = $output + ".watchdog.json"
    $receipt = $null
    if (Test-Path -LiteralPath $receiptPath) {
        try { $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json } catch { $receipt = $null }
    }
    $argv = if (Test-Path -LiteralPath $argsPath) {
        Get-Content -LiteralPath $argsPath -Raw | ConvertFrom-Json
    } else { $null }
    [pscustomobject]@{
        Name = $Name; Mode = $Mode; Exit = $processExit; Result = $receipt.result
        Receipt = $receipt; Args = $argv
        GateCount = if ($null -eq $argv) { 0 } else { @($argv | Where-Object { $_ -eq "--startup-gate" }).Count }
        LaunchCount = if (Test-Path -LiteralPath $countPath) { [int](Get-Content $countPath) } else { 0 }
        WrapperLog = $wrapperLog
        Output = $output; PidPath = $pidPath
    }
}

$case = Invoke-SyntheticCase "legacy" "success"
Assert ($case.Result -eq "SUCCESSFUL_PROCESS_EXIT" -and $case.GateCount -eq 0 -and $case.LaunchCount -eq 1) "Legacy invocation unchanged, one child launch"
$results.Add("legacy invocation: PASS")
$case = Invoke-SyntheticCase "strict-gate" "success" -StartupGate
Assert ($case.Result -eq "SUCCESSFUL_PROCESS_EXIT" -and $case.GateCount -eq 1 -and $case.LaunchCount -eq 1) "Strict gate forwarded exactly once without retry/fallback"
Assert $case.Receipt.startupSidecarBindingValid "Successful sidecar-to-capture digest binding"
$results.Add("strict gate and digest binding: PASS")
$case = Invoke-SyntheticCase "pce-fixed-window" "success" -StartupGate -Cpu PCE -Scanline 260
Assert ($case.Result -eq "SUCCESSFUL_PROCESS_EXIT" -and $case.GateCount -eq 1) "PCE strict invocation"
Assert ($case.Args -contains "PCE" -and $case.Args[7] -eq "--stop-scanline" -and $case.Args[8] -eq "260") "PCE fixed target passed through"
$results.Add("PCE strict fixed-window contract: PASS")
$case = Invoke-SyntheticCase "bad-sidecar-binding" "badbinding" -StartupGate
Assert ($case.Result -eq "STARTUP_SIDECAR_BINDING_INVALID" -and -not $case.Receipt.startupSidecarBindingValid) "Bad digest cannot become positive"
$results.Add("sidecar mismatch negative control: PASS")
$case = Invoke-SyntheticCase "startup-refusal" "startup" -StartupGate
Assert ($case.Result -eq "STARTUP_REFUSAL" -and (Test-Path ($case.Output + ".partial.json"))) "Startup refusal preserves partial evidence"
$results.Add("startup refusal: PASS")
$case = Invoke-SyntheticCase "boundary-refusal" "boundary"
Assert ($case.Result -eq "BOUNDARY_REFUSAL") "Boundary refusal is distinct"
$results.Add("boundary refusal: PASS")
$case = Invoke-SyntheticCase "missing-receipt" "missing"
Assert ($case.Result -eq "MISSING_HOST_RUN_RECEIPT") "Missing host receipt is distinct"
$results.Add("missing receipt: PASS")
$case = Invoke-SyntheticCase "malformed-receipt" "malformed"
Assert ($case.Result -eq "MALFORMED_HOST_RUN_RECEIPT") "Malformed host receipt is distinct"
$results.Add("malformed receipt: PASS")
$case = Invoke-SyntheticCase "structurally-invalid-receipt" "structurally-invalid"
Assert ($case.Result -eq "INVALID_HOST_RUN_RECEIPT" -and -not $case.Receipt.operationalReceiptValid) "JSON alone is not a valid operational receipt"
$results.Add("structurally invalid receipt: PASS")
$case = Invoke-SyntheticCase "missing-capture-evidence" "missingcapture"
Assert ($case.Result -eq "INVALID_HOST_RUN_RECEIPT" -and -not $case.Receipt.operationalReceiptValid) "Missing completed-capture bytes cannot qualify"
$results.Add("missing capture evidence: PASS")
$case = Invoke-SyntheticCase "cleanup-failure-receipt" "cleanupfailed"
Assert ($case.Result -eq "CLEANUP_FAILURE" -and $case.Receipt.operationalReceiptValid) "Explicit host cleanup failure blocks success"
$results.Add("host cleanup failure: PASS")
$case = Invoke-SyntheticCase "sentinel-digest-receipt" "sentinelbinding" -StartupGate
Assert ($case.Result -eq "STARTUP_SIDECAR_BINDING_INVALID" -and -not $case.Receipt.startupSidecarBindingValid) "Sentinel sidecar digest cannot bind to a real output"
$results.Add("sentinel sidecar digest rejection: PASS")
$case = Invoke-SyntheticCase "sentinel-digest-receipt-claim" "receiptsentinel"
Assert ($case.Result -eq "INVALID_HOST_RUN_RECEIPT" -and -not $case.Receipt.operationalReceiptValid) "Sentinel capture claim cannot validate a present output"
$results.Add("sentinel receipt digest rejection: PASS")
$case = Invoke-SyntheticCase "nonzero-exit" "nonzero"
Assert ($case.Exit -eq 17 -and $case.Result -eq "PROCESS_EXITED_NONZERO") "Nonzero child exit remains distinct"
$results.Add("nonzero exit: PASS")
$case = Invoke-SyntheticCase "input-mutation" "mutate"
Assert ($case.Result -eq "PINNED_INPUT_CHANGED" -and -not $case.Receipt.pinnedInputsStable) "Input mutation is detected"
$results.Add("input mutation: PASS")
$case = Invoke-SyntheticCase "hash-mismatch" "success" -WrongCoreHash
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started) "Input hash mismatch refused before launch"
$results.Add("preflight hash mismatch: PASS")

foreach ($collision in @("startup-readback.json", "inputs", "home")) {
    $casePath = Join-Path $fixtureRoot ("collision-" + $collision)
    New-Item -ItemType Directory -Path $casePath | Out-Null
    $output = Join-Path $casePath "capture output.json"
    $occupied = $output + $(if ($collision -eq "startup-readback.json") { ".startup-readback.json" } else { "." + $collision })
    Set-Content -LiteralPath $occupied -Value "PRESERVE THIS EVIDENCE" -NoNewline
    $beforeHash = Get-Sha256 $occupied
    $fixture = Join-Path $casePath "fixture.nes"
    Set-Content -LiteralPath $fixture -Value "synthetic fixture only" -NoNewline
    $env:SYNTH_MODE = "success"
    $env:SYNTH_ARGS_OUT = Join-Path $casePath "effective-argv.json"
    $env:SYNTH_LAUNCH_COUNT = Join-Path $casePath "launch-count.txt"
    $null = & $pwsh -NoLogo -NoProfile -File $WatchdogPath `
        -HostExe $hostExe -HostSha256 (Get-Sha256 $hostExe) `
        -AssemblySha256 (Get-Sha256 $hostDll) -DepsSha256 (Get-Sha256 $deps) `
        -RuntimeConfigSha256 (Get-Sha256 $runtime) -CoreDll $core -CoreSha256 $coreHash `
        -Cpu NES -OriginalFixture $fixture -FixtureSha256 (Get-Sha256 $fixture) -OutputJson $output 2>&1
    $collisionReceipt = Get-Content -LiteralPath ($output + ".watchdog.json") -Raw | ConvertFrom-Json
    Assert ($collisionReceipt.result -eq "PREFLIGHT_REFUSAL") "$collision collision refused"
    Assert ((Get-Sha256 $occupied) -eq $beforeHash) "$collision evidence not overwritten"
    Assert (-not (Test-Path -LiteralPath $env:SYNTH_ARGS_OUT)) "$collision child not launched"
    $results.Add("$collision collision: PASS")
}

$case = Invoke-SyntheticCase "timeout-tree" "timeout" -TimeoutSeconds 1
Assert ($case.Result -eq "WATCHDOG_TIMEOUT") "Watchdog timeout is distinct"
Assert ($case.Receipt.cleanupAttempts -ge 1 -and $case.Receipt.cleanupAttempts -le 2) "Cleanup retries bounded to two"
$childAlive = $true
if (Test-Path -LiteralPath $case.PidPath) {
    $childPid = [int]((Get-Content -LiteralPath $case.PidPath -Raw).Trim().Split("|", 2)[0])
    try { Get-Process -Id $childPid -ErrorAction Stop | Out-Null }
    catch { $childAlive = $false }
}
Assert (-not $childAlive) "Synthetic descendant terminated"
$results.Add("timeout and descendant cleanup: PASS")
$case = Invoke-SyntheticCase "root-exits-pipe-holder-survives" "pipe-holder"
Assert ($case.Result -eq "INCOMPLETE_OUTPUT_CLEANUP_UNCERTAIN" -and $case.Receipt.outputIncomplete) "Root exit with inherited pipe held by descendant is bounded and not positive"
Assert ($case.Receipt.processTreeStatus -eq "ROOT_EXITED_OUTPUT_STREAMS_INCOMPLETE_TREE_UNVERIFIED") "Incomplete streams preserve uncertain tree status"
if (Test-Path -LiteralPath $case.PidPath) {
    $childPid = [int]((Get-Content -LiteralPath $case.PidPath -Raw).Trim().Split("|", 2)[0])
    try {
        $orphan = [Diagnostics.Process]::GetProcessById($childPid)
        if ([IO.Path]::GetFullPath($orphan.MainModule.FileName) -ieq [IO.Path]::GetFullPath($hostExe)) {
            $orphan.Kill($true)
            [void]$orphan.WaitForExit(5000)
        }
        $orphan.Dispose()
    } catch {}
}
$results.Add("root exit with descendant-held redirected pipe: PASS")
$case = Invoke-SyntheticCase "receipt-publication-collision" "watchdog-collision"
$competingReceipt = Get-Content -LiteralPath ($case.Output + ".watchdog.json") -Raw
Assert ($case.Exit -eq 126 -and $competingReceipt -eq "PRESERVE COMPETING RECEIPT") "Receipt write failure is reported without overwriting competing evidence"
Assert ((Get-Content -LiteralPath $case.WrapperLog -Raw) -match "WATCHDOG_RECEIPT_PUBLICATION_FAILURE") "Receipt write failure uses stderr fallback"
$results.Add("receipt publication failure/no-overwrite: PASS")

$badDir = Join-Path $fixtureRoot "invalid-executable"
New-Item -ItemType Directory -Path $badDir | Out-Null
$badExe = Join-Path $badDir "invalid-host.exe"
[IO.File]::WriteAllBytes($badExe, [byte[]](1, 2, 3, 4))
$badDll = [IO.Path]::ChangeExtension($badExe, ".dll")
Set-Content -LiteralPath $badDll -Value "synthetic" -NoNewline
Set-Content -LiteralPath ([IO.Path]::ChangeExtension($badDll, ".deps.json")) -Value "{}" -NoNewline
Set-Content -LiteralPath ([IO.Path]::ChangeExtension($badDll, ".runtimeconfig.json")) -Value "{}" -NoNewline
$case = Invoke-SyntheticCase "launch-failure" "success" -HostPath $badExe
Assert ($case.Result -eq "PROCESS_LAUNCH_FAILURE") "Process launch failure is distinct"
$results.Add("process launch failure: PASS")

$results | Set-Content -LiteralPath (Join-Path $EvidenceRoot "results.txt")
Remove-Item Env:SYNTH_MODE, Env:SYNTH_ARGS_OUT, Env:SYNTH_LAUNCH_COUNT, Env:SYNTH_CHILD_PID -ErrorAction SilentlyContinue
"SYNTHETIC_TESTS=$($results.Count) PASS"
"EvidenceRoot=$EvidenceRoot"
