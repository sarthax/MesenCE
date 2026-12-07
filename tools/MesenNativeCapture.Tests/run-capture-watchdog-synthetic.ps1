param(
    [string]$WatchdogPath = (Join-Path $PSScriptRoot "..\MesenNativeCapture\run-capture-watchdog.ps1"),
    [string]$EvidenceRoot = (Join-Path ([IO.Path]::GetTempPath()) ("mdi-watchdog-synthetic-" + [guid]::NewGuid().ToString("N"))),
    [string]$ManagedTestBuildRoot = "",
    [switch]$ReuseManagedTestBuild,
    [switch]$Inner,
    [ValidateRange(30, 600)][int]$OuterTimeoutSeconds = 180
)

$ErrorActionPreference = "Stop"
$WatchdogPath = [IO.Path]::GetFullPath($WatchdogPath)
$EvidenceRoot = [IO.Path]::GetFullPath($EvidenceRoot)
if ([string]::IsNullOrWhiteSpace($ManagedTestBuildRoot)) {
    $ManagedTestBuildRoot = Join-Path $EvidenceRoot "managed-test-build"
}
$ManagedTestBuildRoot = [IO.Path]::GetFullPath($ManagedTestBuildRoot)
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
        "-ManagedTestBuildRoot", $ManagedTestBuildRoot,
        "-OuterTimeoutSeconds", "$OuterTimeoutSeconds", "-Inner"
    )) { [void]$runner.ArgumentList.Add($arg) }
    if ($ReuseManagedTestBuild) { [void]$runner.ArgumentList.Add("-ReuseManagedTestBuild") }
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
        $syntheticManagedExe = Join-Path $ManagedTestBuildRoot "bin\Release\net9.0\win-x64\SyntheticManagedCapture.exe"
        $dotnetExeForCleanup = Join-Path $env:ProgramFiles "dotnet\dotnet.exe"
        $tracked = [System.Collections.Generic.List[Diagnostics.Process]]::new()
        foreach ($pidFile in Get-ChildItem -LiteralPath $EvidenceRoot -Filter "child.pid" -File -Recurse -ErrorAction SilentlyContinue) {
            try {
                $parts = (Get-Content -LiteralPath $pidFile.FullName -Raw).Trim().Split("|", 3)
                $childPid = [int]$parts[0]
                if ($parts.Count -ne 3) { continue }
                $recordedPath = [IO.Path]::GetFullPath($parts[1])
                [long]$recordedStartTicks = 0
                if (-not [long]::TryParse($parts[2], [ref]$recordedStartTicks)) { continue }
                $allowedPaths = @(
                    [IO.Path]::GetFullPath($syntheticExe),
                    [IO.Path]::GetFullPath($syntheticManagedExe),
                    [IO.Path]::GetFullPath($dotnetExeForCleanup)
                )
                if ($allowedPaths -notcontains $recordedPath) { continue }
                $child = [Diagnostics.Process]::GetProcessById($childPid)
                $actualStartTicks = $child.StartTime.ToUniversalTime().Ticks
                if ([IO.Path]::GetFullPath($child.MainModule.FileName) -ieq $recordedPath -and
                    $actualStartTicks -eq $recordedStartTicks) {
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
$dotnetExe = Join-Path $env:ProgramFiles "dotnet\dotnet.exe"
if (-not (Test-Path -LiteralPath $dotnetExe -PathType Leaf)) {
    $dotnetCommand = Get-Command dotnet.exe -ErrorAction Stop
    $dotnetExe = [IO.Path]::GetFullPath($dotnetCommand.Source)
}
$dotnetHash = Get-Sha256 $dotnetExe
$managedProject = Join-Path $PSScriptRoot "SyntheticManagedCapture.csproj"
$managedOutput = Join-Path $ManagedTestBuildRoot "bin\Release\net9.0\win-x64"
$managedHostExe = Join-Path $managedOutput "SyntheticManagedCapture.exe"
$managedAssembly = Join-Path $managedOutput "SyntheticManagedCapture.dll"
$managedDeps = Join-Path $managedOutput "SyntheticManagedCapture.deps.json"
$managedRuntime = Join-Path $managedOutput "SyntheticManagedCapture.runtimeconfig.json"
$expectedRuntime = ".NET 9.0.14"
if ($ReuseManagedTestBuild) {
    foreach ($artifact in @($managedHostExe, $managedAssembly, $managedDeps, $managedRuntime)) {
        if (-not (Test-Path -LiteralPath $artifact -PathType Leaf)) {
            throw "Cannot reuse incomplete managed synthetic test build: $artifact"
        }
    }
    $runtimeConfigDocument = Get-Content -LiteralPath $managedRuntime -Raw | ConvertFrom-Json
    if ($runtimeConfigDocument.runtimeOptions.framework.name -ne "Microsoft.NETCore.App" -or
        $runtimeConfigDocument.runtimeOptions.framework.version -ne "9.0.0") {
        throw "Managed synthetic test build runtimeconfig identity changed."
    }
    $runtimeList = @(& $dotnetExe --list-runtimes)
    $matchingRuntimes = @($runtimeList | Where-Object { $_ -match '^Microsoft\.NETCore\.App 9\.0\.14 \[' })
    if ($LASTEXITCODE -ne 0 -or $matchingRuntimes.Count -ne 1) {
        throw "Required .NET runtime 9.0.14 is not uniquely available for the managed synthetic child."
    }
} else {
    if (Test-Path -LiteralPath $ManagedTestBuildRoot) {
        throw "Managed synthetic build root already exists: $ManagedTestBuildRoot"
    }
    New-Item -ItemType Directory -Path $ManagedTestBuildRoot | Out-Null
    $managedTestObj = Join-Path $ManagedTestBuildRoot "obj"
    $managedTestOut = Join-Path $ManagedTestBuildRoot "bin"
    $managedTestFeed = Join-Path $ManagedTestBuildRoot "empty-feed"
    $managedTestPackages = Join-Path $ManagedTestBuildRoot "packages"
    New-Item -ItemType Directory -Path $managedTestObj,$managedTestOut,$managedTestFeed,$managedTestPackages | Out-Null
    $env:TEMP = Join-Path $ManagedTestBuildRoot "scratch"
    $env:TMP = $env:TEMP
    New-Item -ItemType Directory -Path $env:TEMP | Out-Null
    $env:Configuration = "Release"
    $env:BaseIntermediateOutputPath = ($managedTestObj.Replace("\", "/") + "/")
    $env:MSBuildProjectExtensionsPath = $env:BaseIntermediateOutputPath
    $env:BaseOutputPath = ($managedTestOut.Replace("\", "/") + "/")
    $env:RestorePackagesPath = ($managedTestPackages.Replace("\", "/") + "/")
    $env:RestoreSources = $managedTestFeed
    $env:NuGetAudit = "false"
    $managedRestoreLog = Join-Path $EvidenceRoot "managed-synthetic-restore.log"
    & $dotnetExe msbuild $managedProject "-t:Restore" "-m:1" "-v:minimal" *> $managedRestoreLog
    if ($LASTEXITCODE -ne 0) { throw "Managed synthetic test restore failed; see $managedRestoreLog" }
    $managedBuildLog = Join-Path $EvidenceRoot "managed-synthetic-build.log"
    & $dotnetExe msbuild $managedProject "-t:Build" "-m:1" "-v:minimal" *> $managedBuildLog
    if ($LASTEXITCODE -ne 0) { throw "Managed synthetic test build failed; see $managedBuildLog" }
}
$pwsh = Join-Path $PSHOME "pwsh.exe"
$results = [System.Collections.Generic.List[object]]::new()
$results.Add("managed synthetic child build: PASS")
$fixtureRoot = Join-Path $EvidenceRoot "synthetic paths with spaces"
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
$core = Join-Path $fixtureRoot "synthetic core.dll"
Set-Content -LiteralPath $core -Value "synthetic core bytes only" -NoNewline
$fixtureTemplate = Join-Path $fixtureRoot "original fixture.nes"
Set-Content -LiteralPath $fixtureTemplate -Value "synthetic fixture bytes only" -NoNewline
$coreHash = Get-Sha256 $core
function Invoke-SyntheticCase(
    [string]$Name, [string]$Mode, [switch]$StartupGate,
    [int]$TimeoutSeconds = 10, [switch]$WrongCoreHash, [string]$HostPath = $hostExe,
    [ValidateSet("NES", "PCE")][string]$Cpu = "NES", [int]$Scanline = 250, [int]$StartScanline = -1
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
    if ($StartScanline -ge 0) { $childArgs += @("-StartScanline", "$StartScanline") }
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

function Invoke-DotNetSyntheticCase(
    [string]$Name, [string]$Mode,
    [int]$TimeoutSeconds = 10,
    [long]$StdoutBytes = 0,
    [long]$StderrBytes = 0,
    [long]$MaxStdout = 1048576,
    [long]$MaxStderr = 1048576,
    [long]$CampaignLimit = 67108864,
    [switch]$WrongExpectedRuntime,
    [switch]$WrongDotNetHash,
    [switch]$WrongAssemblyHash,
    [switch]$WrongDepsHash,
    [switch]$WrongRuntimeConfigHash,
    [switch]$WrongCoreHash,
    [switch]$WrongFixtureHash,
    [switch]$MissingAssembly,
    [switch]$MissingRuntimeConfig,
    [switch]$ParallelStreams,
    [switch]$Collision
) {
    $case = Join-Path $fixtureRoot $Name
    New-Item -ItemType Directory -Path $case | Out-Null
    $campaign = Join-Path $case "campaign root with spaces"
    $output = Join-Path $campaign "capture output.json"
    $fixture = Join-Path $case "fixture input.nes"
    Copy-Item -LiteralPath $fixtureTemplate -Destination $fixture
    $argvPath = Join-Path $case "effective-argv.json"
    $pidPath = Join-Path $case "child.pid"
    $wrapperLog = Join-Path $case "wrapper-output.log"
    $env:SYNTH_MODE = $Mode
    $env:SYNTH_ARGV_OUT = $argvPath
    $env:SYNTH_CHILD_PID = $pidPath
    $env:SYNTH_STDOUT_BYTES = "$StdoutBytes"
    $env:SYNTH_STDERR_BYTES = "$StderrBytes"
    $env:SYNTH_PARALLEL_STREAMS = if ($ParallelStreams) { "1" } else { "0" }

    $appHostPath = $managedHostExe
    $assemblyPath = if ($MissingAssembly) { Join-Path $case "missing managed assembly.dll" } else { $managedAssembly }
    $depsPath = $managedDeps
    $runtimePath = if ($MissingRuntimeConfig) { Join-Path $case "missing runtime config.json" } else { $managedRuntime }
    $dotnetExpectedHash = if ($WrongDotNetHash) { "0" * 64 } else { $dotnetHash }
    $assemblyExpectedHash = if ($WrongAssemblyHash) { "0" * 64 } else { Get-Sha256 $managedAssembly }
    $depsExpectedHash = if ($WrongDepsHash) { "0" * 64 } else { Get-Sha256 $depsPath }
    $runtimeExpectedHash = if ($WrongRuntimeConfigHash) { "0" * 64 } else { Get-Sha256 $managedRuntime }
    $coreExpectedHash = if ($WrongCoreHash) { "0" * 64 } else { $coreHash }
    $fixtureExpectedHash = if ($WrongFixtureHash) { "0" * 64 } else { Get-Sha256 $fixture }
    $runtimeIdentityExpected = if ($WrongExpectedRuntime) { ".NET 9.0.13" } else { $expectedRuntime }
    if ($Collision) {
        New-Item -ItemType Directory -Force -Path $campaign | Out-Null
        Set-Content -LiteralPath $output -Value "preserve synthetic collision" -NoNewline
    }
    $childArgs = @(
        "-NoLogo", "-NoProfile", "-File", $WatchdogPath,
        "-HostExe", $appHostPath, "-HostSha256", (Get-Sha256 $appHostPath),
        "-AssemblySha256", $assemblyExpectedHash,
        "-DepsSha256", $depsExpectedHash,
        "-RuntimeConfigSha256", $runtimeExpectedHash,
        "-CoreDll", $core, "-CoreSha256", $coreExpectedHash,
        "-Cpu", "PCE", "-OriginalFixture", $fixture,
        "-FixtureSha256", $fixtureExpectedHash, "-OutputJson", $output,
        "-TimeoutSeconds", "$TimeoutSeconds", "-StopScanline", "260",
        "-EventAccounting", "-StartupGate",
        "-LaunchMode", "DotNet", "-DotNetExe", $dotnetExe,
        "-DotNetSha256", $dotnetExpectedHash,
        "-ManagedAssemblyPath", $assemblyPath,
        "-DepsPath", $depsPath,
        "-RuntimeConfigPath", $runtimePath,
        "-ExpectedRuntime", $runtimeIdentityExpected,
        "-CampaignOutputRoot", $campaign,
        "-MaxStdoutBytes", "$MaxStdout", "-MaxStderrBytes", "$MaxStderr",
        "-MaxCampaignOutputBytes", "$CampaignLimit"
    )
    $wrapperOutput = @(& $pwsh @childArgs 2>&1)
    $processExit = $LASTEXITCODE
    Set-Content -LiteralPath $wrapperLog -Value ($wrapperOutput -join [Environment]::NewLine)
    $receiptPath = $output + ".watchdog.json"
    $receipt = $null
    if (Test-Path -LiteralPath $receiptPath) {
        try { $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json } catch { $receipt = $null }
    }
    $argv = if (Test-Path -LiteralPath $argvPath) { Get-Content -LiteralPath $argvPath -Raw | ConvertFrom-Json } else { $null }
    [pscustomobject]@{
        Name = $Name; Mode = $Mode; Exit = $processExit
        Result = if ($null -eq $receipt) { $null } else { $receipt.result }
        Receipt = $receipt; Args = $argv; WrapperLog = $wrapperLog
        Output = $output; Campaign = $campaign; PidPath = $pidPath
        CaptureBefore = if (Test-Path -LiteralPath $output) { Get-Sha256 $output } else { $null }
    }
}

$case = Invoke-SyntheticCase "legacy" "success"
Assert ($case.Result -eq "SUCCESSFUL_PROCESS_EXIT" -and $case.GateCount -eq 0 -and $case.LaunchCount -eq 1) "Legacy invocation unchanged, one child launch"
Assert ($case.Args[0] -eq "--capture" -and $case.Args[1] -eq $core -and $case.Args[3] -eq "NES") "Legacy apphost argument construction remains unchanged"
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
$case = Invoke-SyntheticCase "legacy-no-start" "success" -StartupGate -Cpu PCE -Scanline 260
Assert ($case.Result -eq "SUCCESSFUL_PROCESS_EXIT" -and $case.Args -notcontains "--start-scanline" -and $null -eq $case.Receipt.startScanlineRequested) "Legacy window passes no start and records none"
$case = Invoke-SyntheticCase "pce-positioned-window" "success" -StartupGate -Cpu PCE -Scanline 250 -StartScanline 240
$si = [array]::IndexOf([string[]]$case.Args, "--start-scanline")
Assert ($case.Result -eq "SUCCESSFUL_PROCESS_EXIT" -and $si -gt 0 -and $case.Args[$si + 1] -eq "240" -and $case.Args[7] -eq "--stop-scanline" -and $case.Args[8] -eq "250" -and @($case.Args | Where-Object { $_ -eq "--start-scanline" }).Count -eq 1) "Positioned start forwarded exactly once with stop"
Assert ($case.Receipt.startScanlineRequested -eq 240) "Watchdog receipt records requested start"
$case = Invoke-SyntheticCase "positioning-failure" "positioning" -Cpu PCE -Scanline 250 -StartScanline 240
Assert ($case.Result -eq "POSITIONING_REFUSAL" -and (Test-Path ($case.Output + ".partial.json"))) "Positioning failure is distinct and preserves partial evidence"
$case = Invoke-SyntheticCase "start-without-stop" "success" -Scanline -1 -StartScanline 240
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started -and $case.LaunchCount -eq 0) "Start without stop refuses before child launch"
$results.Add("capture-start positioning propagation and refusals: PASS")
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

$case = Invoke-DotNetSyntheticCase "dotnet-spaces-and-receipt-binding" "success" -StdoutBytes 4096 -StderrBytes 6144 -MaxStdout 8192 -MaxStderr 8192
Assert ($case.Exit -eq 0 -and $case.Result -eq "SUCCESSFUL_PROCESS_EXIT") "Dotnet host launches the managed assembly successfully through paths containing spaces"
Assert ($case.Receipt.launchMode -eq "DotNet" -and $case.Receipt.launchExecutable -eq $dotnetExe) "Dotnet mode and executable are recorded"
Assert ($case.Receipt.effectiveArguments[0] -eq $managedAssembly -and $case.Receipt.effectiveArguments[1] -eq "--capture") "Dotnet receives the assembly before the structured capture arguments"
Assert ($case.Receipt.dotNetExecutableSha256 -eq $dotnetHash -and $case.Receipt.actualRuntime -eq $expectedRuntime) "Dotnet executable digest and actual runtime are recorded"
Assert ($case.Receipt.operationalReceiptValid -and $case.Receipt.pinnedInputsStable) "Managed assembly, deps, runtimeconfig, apphost, core, fixture and dotnet identities bind"
Assert ($case.Receipt.stdout.bytesRetained -eq 4096 -and $case.Receipt.stderr.bytesRetained -eq 6144 -and -not $case.Receipt.stdout.truncated -and -not $case.Receipt.stderr.truncated) "Bounded stdout/stderr prefixes retained without truncation"
$caseArgs = $case.Args
Assert ($caseArgs[0] -eq "--capture" -and $caseArgs[1] -eq $core -and $caseArgs[3] -eq "PCE" -and $caseArgs[-1] -eq "--startup-gate") "Structured child argument vector preserves capture flag order and values"
$results.Add("dotnet launch, spaces, receipt identities and bounded logs: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-concurrent-streams" "success" -StdoutBytes 262144 -StderrBytes 262144 -MaxStdout 1048576 -MaxStderr 1048576 -ParallelStreams
Assert ($case.Result -eq "SUCCESSFUL_PROCESS_EXIT" -and $case.Receipt.stdout.bytesRetained -eq 262144 -and $case.Receipt.stderr.bytesRetained -eq 262144) "Concurrent streams drain without pipe deadlock"
$results.Add("concurrent stdout/stderr production: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-stream-limit" "partial" -StdoutBytes 20000 -StderrBytes 0 -MaxStdout 4096 -MaxStderr 4096
Assert ($case.Result -eq "OUTPUT_LIMIT_EXCEEDED" -and $case.Receipt.streamLimitExceeded -and $case.Receipt.stdout.truncated) "Stream overflow stops the child and blocks positive qualification"
Assert ($case.Receipt.stdout.bytesRetained -eq 4096 -and $case.Receipt.stdout.truncated) "Overflow retains exactly the bounded stdout prefix and marks truncation"
Assert (Test-Path -LiteralPath ($case.Output + ".partial.json")) "Partial output survives stream-limit termination"
$results.Add("stream-limit cleanup, truncation receipt and partial retention: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-stderr-stream-limit" "partial" -StdoutBytes 0 -StderrBytes 20000 -MaxStdout 4096 -MaxStderr 4096
Assert ($case.Result -eq "OUTPUT_LIMIT_EXCEEDED" -and $case.Receipt.stderr.truncated -and $case.Receipt.stderr.bytesRetained -eq 4096) "Stderr overflow retains only its bounded prefix and blocks qualification"
$results.Add("stderr stream-limit disposition: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-campaign-monitor-limit" "success" -StdoutBytes 100000 -MaxStdout 200000 -MaxStderr 4096 -CampaignLimit 131072
Assert ($case.Result -eq "OUTPUT_LIMIT_EXCEEDED" -and $case.Receipt.campaignOutputLimitExceeded -and -not $case.Receipt.campaignOutput.hardEnforced) "Monitored aggregate threshold is distinct from hard stream limits and cannot qualify"
Assert ($case.Receipt.campaignOutput.bytesBeforeReceipt -gt $case.Receipt.campaignOutput.monitoredStopThresholdBytes) "Campaign monitor test records threshold overshoot and does not imply a hard storage cap"
$results.Add("monitored campaign output threshold: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-wrong-executable-digest" "success" -WrongDotNetHash
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started -and -not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $case.Output) "effective-argv.json"))) "Wrong dotnet executable digest refuses before child launch"
$results.Add("dotnet executable digest refusal: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-wrong-assembly-digest" "success" -WrongAssemblyHash
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started) "Wrong managed assembly digest refuses before child launch"
$results.Add("managed assembly digest refusal: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-wrong-deps-digest" "success" -WrongDepsHash
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started) "Wrong deps manifest digest refuses before child launch"
$results.Add("deps manifest digest refusal: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-wrong-runtimeconfig-digest" "success" -WrongRuntimeConfigHash
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started) "Wrong runtimeconfig digest refuses before child launch"
$results.Add("runtimeconfig digest refusal: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-wrong-core-digest" "success" -WrongCoreHash
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started) "Wrong core digest refuses before child launch"
$results.Add("core digest refusal: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-wrong-fixture-digest" "success" -WrongFixtureHash
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started) "Wrong fixture digest refuses before child launch"
$results.Add("fixture digest refusal: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-missing-assembly" "success" -MissingAssembly
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started) "Missing managed assembly refuses before child launch"
$results.Add("missing managed assembly refusal: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-missing-runtimeconfig" "success" -MissingRuntimeConfig
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started) "Missing runtime configuration refuses before child launch"
$results.Add("missing runtime configuration refusal: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-expected-runtime-mismatch" "success" -WrongExpectedRuntime
Assert ($case.Result -eq "RUNTIME_IDENTITY_MISMATCH" -and $case.Receipt.actualRuntime -eq ".NET 9.0.14" -and $case.Receipt.expectedRuntime -eq ".NET 9.0.13") "Observed runtime mismatch remains distinct and cannot qualify"
$results.Add("dotnet expected runtime mismatch: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-output-collision" "success" -Collision
Assert ($case.Result -eq "PREFLIGHT_REFUSAL" -and -not $case.Receipt.started -and $case.Exit -eq 2) "Output collision refuses and preserves existing destination"
Assert ((Get-Content -LiteralPath $case.Output -Raw) -eq "preserve synthetic collision") "Output collision content remains unchanged"
$results.Add("dotnet output collision: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-nonzero-exit" "nonzero"
Assert ($case.Exit -eq 17 -and $case.Result -eq "PROCESS_EXITED_NONZERO" -and $case.Receipt.observedProcessExitCode -eq 17) "Dotnet child nonzero exit remains distinct"
$results.Add("dotnet nonzero exit: PASS")

$case = Invoke-DotNetSyntheticCase "dotnet-timeout-cleanup" "timeout" -TimeoutSeconds 1
Assert ($case.Exit -eq 124 -and $case.Result -eq "WATCHDOG_TIMEOUT") "Dotnet child timeout is distinct"
Assert ($case.Receipt.cleanupAttempts -ge 1 -and $case.Receipt.cleanupAttempts -le 2 -and $case.Receipt.cleanupFailure -eq $null) "Dotnet process-tree cleanup is bounded and reports no cleanup error"
Assert (Test-Path -LiteralPath ($case.Output + ".partial.json")) "Dotnet timeout preserves partial output"
if (Test-Path -LiteralPath $case.PidPath) {
    $childPidRecord = (Get-Content -LiteralPath $case.PidPath -Raw).Trim().Split("|", 3)
    $childPid = [int]$childPidRecord[0]
    $childAlive = $true
    try {
        $child = [Diagnostics.Process]::GetProcessById($childPid)
        try {
            $childPath = [IO.Path]::GetFullPath($child.MainModule.FileName)
            $childStartTicks = $child.StartTime.ToUniversalTime().Ticks
            $recordedStartTicks = [long]$childPidRecord[2]
            $childAlive = $childPath -ieq [IO.Path]::GetFullPath($childPidRecord[1]) -and
                $childStartTicks -eq $recordedStartTicks
        } finally { $child.Dispose() }
    } catch { $childAlive = $false }
    Assert (-not $childAlive) "Dotnet descendant is terminated by bounded process-tree cleanup"
}
$results.Add("dotnet timeout, bounded cleanup and partial retention: PASS")

$results | Set-Content -LiteralPath (Join-Path $EvidenceRoot "results.txt")
Remove-Item Env:SYNTH_MODE, Env:SYNTH_ARGS_OUT, Env:SYNTH_LAUNCH_COUNT, Env:SYNTH_CHILD_PID, Env:SYNTH_ARGV_OUT, Env:SYNTH_STDOUT_BYTES, Env:SYNTH_STDERR_BYTES, Env:SYNTH_PARALLEL_STREAMS -ErrorAction SilentlyContinue
"SYNTHETIC_TESTS=$($results.Count) PASS"
"EvidenceRoot=$EvidenceRoot"
