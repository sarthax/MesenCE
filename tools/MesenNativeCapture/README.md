# MesenCE native capture host (MDI-1B)

## Capture watchdog runtime

`run-capture-watchdog.ps1` supports **PowerShell 7.2 or later (`pwsh.exe`)**
only. It relies on `ProcessStartInfo.ArgumentList` for lossless argument
forwarding and `Process.Kill(true)` for bounded process-tree cleanup. Windows
PowerShell 5.1 on .NET Framework does not provide these APIs and is explicitly
unsupported; the watchdog must fail closed rather than fall back to a
single-string argument command or child-only termination. PowerShell 7 must be
present on the selected operational machine before invoking the wrapper. No
PowerShell installation or runtime upgrade is performed by this script.
The watchdog synthetic subprocess suite has been qualified with portable
PowerShell 7.4.22 (42 synthetic controls, including the corrective and capture-start positioning regressions).
PowerShell 7.6.0 portable failed during startup on the
currently selected Windows build with a CET compatibility fatal error; do not
select that runtime on this machine. Windows PowerShell 5.1 remains unsupported.

The watchdog's optional `-StartupGate` switch appends exactly one
`--startup-gate` argument. When omitted, the legacy capture argument vector is
unchanged. The watchdog receipt records the effective argument vector and
whether strict startup gating was requested. Redirected stdout/stderr completion
is bounded; if a descendant retains a pipe after the host root exits, the
watchdog reports incomplete output and uncertain tree cleanup instead of
waiting indefinitely or claiming success. The host-run receipt must match the
source-defined `HostRunReceipt` structure, and its capture/partial digest claims
must match the observed files. Partial output, sentinels, missing evidence,
cleanup failure, or invalid startup binding cannot reach process-success status.

The Packet C wrapper parameter contract is:

```powershell
& '<pwsh-7.2+-executable>' -NoProfile -File '<run-capture-watchdog.ps1>' `
  -HostExe '<approved-host.exe>' -HostSha256 '<host-sha256>' `
  -AssemblySha256 '<assembly-sha256>' -DepsSha256 '<deps-sha256>' `
  -RuntimeConfigSha256 '<runtimeconfig-sha256>' `
  -CoreDll '<approved-core.dll>' -CoreSha256 '<core-sha256>' `
  -Cpu NES -OriginalFixture '<approved-fixture.nes>' `
  -FixtureSha256 '<fixture-sha256>' -OutputJson '<fresh-capture.json>' `
  -TimeoutSeconds 120 -StopScanline 250 -EventAccounting -StartupGate
```

For PCE, use `-Cpu PCE`, the approved PCE fixture/output, and the fixed
`-StopScanline 260`. The wrapper maps these to the host vector in this order:
`--capture <core> <core-sha256> <cpu> <fixture> <fixture-sha256> <capture>`,
then `--stop-scanline <target>`, (when `-StartScanline` is given)
`--start-scanline <start>`, `--event-accounting`, and (when requested)
one `--startup-gate`. Do not invoke the wrapper under Windows PowerShell 5.1.

### Capture-start positioning (`--start-scanline` / `-StartScanline`)

Without `--start-scanline` the capture is unchanged: the observation window
starts at the startup Pause boundary (NES 240:12, PCE 256:18 as observed).
With `--start-scanline S --stop-scanline T` the producer runs, in order:

1. startup Pause and boundary (`startupBoundary`; `startStopReason` stays
   `Pause`), optional startup readback and strict gate;
2. positioning plan gate (refuses: unknown/unstable startup; `S` outside
   `0..last` (NES 260, PCE 261); `S` equal to the frame-counter transition line
   (NES 240, PCE 256); `T <= S`; `T > last`; `S < transition <= T`);
3. one `SpecificScanline(S)` positioning step, which may cross the raster
   wrap; stop reason must be `PpuStep` within 30 s;
4. positioning end gate (scanline `S`, clock at line start (NES cycle <= 2,
   PCE HClock <= 12), CPU progress, frame-identity delta 0 or 1, one-frame
   master/CPU bound);
5. the top-level `start` becomes the positioned boundary, then the profiler
   is reset and the unchanged observation window `S -> T` runs.

The `positioning` object records the request, startup boundary, step,
observed boundary, `frameIdentityDelta`, `crossedRasterWrap`, and outcome
(`POSITIONED`, `POSITIONING_REFUSED`, `POSITIONING_FAILURE`). Any positioning
failure ends with capture status `POSITIONING_FAILURE` (exit 3; watchdog
result `POSITIONING_REFUSAL`) and no observation step. The debugger event
list is never cleared: rows created during positioning since the last
StartFrame clear stay retained and are not observation-interval members.
Event-list clear points differ from the frame counter: NES clears at
StartFrame on pre-render line -1 and increments `_frameCount` at 240 cycle 0;
PCE clears at StartFrame on the wrap to line 0 and increments VDC
`FrameCount` on entering line 256. Both new fields are omitted when
positioning is not requested.

Run the offline synthetic watchdog controls with:

```powershell
& '<pwsh-7.2+-executable>' -NoProfile -File `
  tools\MesenNativeCapture.Tests\run-capture-watchdog-synthetic.ps1
```

This standalone Windows x64 host loads one exact `MesenCore.dll`, owns that
emulator instance from initialization through release, and writes one bounded
JSON evidence file. It does not attach to another process or provide a socket,
MCP, UI, or Workbench surface.

## Build

Local validated environment:

- MesenCE source `775651628f7c7339f22200746d80114ca6ba0deb`
- Visual Studio 2026 Community / MSBuild 18.9.1
- MSVC v143 default toolset `14.44.35207`
- Windows SDK `10.0.26100`
- .NET SDK `9.0.312` for this host

Build the core from the solution root (the `SolutionDir` property is needed
when building the VC project directly):

```powershell
& 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe' `
  InteropDLL\InteropDLL.vcxproj /m `
  /p:SolutionDir=D:\Claude\NES2PCE-Emulator-Dev\MesenCE-MDI-1B\ `
  /p:Configuration=Release /p:Platform=x64 /p:BuildProjectReferences=true
```

Build and run host-only rejection/layout tests:

```powershell
dotnet build tools\MesenNativeCapture\MesenNativeCapture.csproj -c Release
dotnet run --project tools\MesenNativeCapture\MesenNativeCapture.csproj -c Release -- --self-test
dotnet run --project tools\MesenNativeCapture\MesenNativeCapture.csproj -c Release -- --validate-core bin\win-x64\Release\MesenCore.dll <core-sha256>
```

Append `--startup-readback` to an explicitly requested capture to emit
`<output>.startup-readback.json`. Without that flag the capture path and native
export requirements are unchanged. The opt-in path reads only the typed backing
domains (`NesInternalRam` 48 or `PceWorkRam` 59) while stopped, and records
before/after pause-boundary identities plus a separate `GetProgramCounter`
witness. It does not call `Step`, `ResumeExecution`, or any memory setter.

`--startup-readback` is observational and preserves the existing one-step
capture behavior even when its startup disposition is unavailable or ambiguous.
Use the separate `--startup-gate` flag to require pre-step eligibility. This
flag implies readback; failed, missing, or ambiguous evidence writes a
`STARTUP_REFUSED` `.partial.json` and an unbound startup sidecar, returns refusal
status, and does not request `Native.Step`. Refusal records have
`stepRequested=false`, an explicit no-step disposition, and no capture digest.
Eligible runs bind the sidecar to the actual completed or partial capture bytes
after those bytes are written.

The sidecar uses the exact source-derived steady-loop PCs at pinned source
`775651628f7c7339f22200746d80114ca6ba0deb`: NES `$C04C` (`main_loop`, JMP to
itself), PCE `$E134` (`main_idle`, BRA to itself). The PCE fixture source
declares MPR1=`$F8`; the sidecar records that declaration separately and leaves
numeric runtime MPR contents `NOT_OBSERVED`. When requested, the host uses the
existing `GetAbsoluteAddress(AddressInfo)` export to resolve guest `$2000` and
the observed PC through the current runtime translation. PCE readiness requires
effective mappings `$2000 -> PceWorkRam:0` and `$E134 -> PcePrgRom:0x134`.
Several numeric MPR banks may resolve to the same effective backing address;
this proves the address mapping, not a specific MPR value. Missing or
contradictory translations remain ambiguous.

Interop is `AddressInfo __stdcall GetAbsoluteAddress(AddressInfo)`, with an
8-byte sequential record (`int32 Address`, `int32 MemoryType`). The relevant
values are `PceMemory=10`, `PcePrgRom=58`, and `PceWorkRam=59`. Translation is a
lookup only; no memory setter, execution step, or resume is called. A matching
marker without the exact PC witness, cold-start record, effective backing
translations, and stable stopped-state checks is ambiguous, not readiness.
Even `established-limited` does not qualify full initialization or gameplay.

This is source-only host work: the sidecar/native ABI path has not been run
against protected binaries. Native compatibility and Packet C remain HOLD.

The MesenCE UI targets `net10.0`; this machine has no .NET 10 SDK/reference
packs. The native core target builds independently. The host targets available
.NET 9 and uses the C ABI from the pinned source.

## Native ABI

`abi_probe.cpp` is compiled against the pinned native headers and static-asserts
the native structure sizes/offsets. `NativeAbi.cs` checks corresponding managed
layouts at process start. `ProfiledFunction` is 56 bytes; MesenCE's
`Profiler::GetProfilerData` still caps at 100,000 rows, and the host allocates
that full native capacity. `DebugEventInfo` is 80 bytes. The MesenCE PCE event
configuration is 248 bytes (30 category entries, 32-bit SuperGrafx selector,
one-byte previous-frame flag), not the archived Mesen2 228-byte layout.

Every raw event retains native fields and flags. An operation is explicitly
marked valid only when `ReadWriteOp` is set; a target is valid only when
`WithTargetMemory` is set. Invalid zero-filled records are not represented as
memory accesses. The exported event rows have no absolute timestamp or loss
counter.

## Capture protocol, receipts, and limitations

The host uses MesenCE's notification API. It first observes a fresh
`CodeBreak(Pause)` before recording the start state. It then submits one
`Step(PpuFrame)` and waits (30-second in-host timeout) for a subsequent
`CodeBreak(PpuStep)`. It never calls `Pause()` after requesting the frame step:
in this revision Pause itself submits a one-instruction step. The stopped
boolean is only a secondary held-state check after the matching notification.
The capture records requested/completed state, stop reason, CPU-cycle progress,
and end/readback boundary equality. An external watchdog is still mandatory;
native calls may block outside the host's notification wait.

The reported CPU cycle counter comes from `GetCpuState`; master clock and rate
come from `TimingInfo` and retain separate fields. NES scanline/cycle/frame come
from `NesPpuState`; PCE primary VDC scanline/HClock/frame come from
`PceVideoState`. `TimingInfo` scanline count, first scanline, and cycles per
scanline are explicitly geometry, not current raster phase. CPU, PPU and timing
reads are sequential and are **not an atomic multi-device snapshot**. PCE
SuperGrafx VDC2 phase is not separately read. Capture starts only after the
debugger has been initialized and a Pause break observed; activity before that
point is unknown and is not included in claimed coverage.

The event filter is recorded: every NES category (22) or PCE category (30) is
enabled, previous-frame fill is disabled, and PCE SGX selection is `Both`.
Reported/capacity/copied event counts are recorded before incomplete-copy
rejection. Profiler count is likewise retained before bounds checks. DMA
configuration is explicitly mapped to JSON properties; invalid zero-filled
memory operations remain guarded by their native validity flags.

Inputs are copied to a unique `<output>.inputs` directory, marked read-only and
hashed before/after. The capture records requested/staged core and fixture
digests, host assembly/apphost, `.deps.json`, runtime config, Windows native
dependency digests, runtime/OS, and explicit filter configuration. Read-only
attributes are not a security boundary: a privileged or concurrent external
writer can still modify files between checks. Outputs include the capture or
`.partial.json`, a post-cleanup `.host-run.json`, and the external
`.watchdog.json` with observed process exit code. Cleanup exceptions are not
swallowed; a capture file alone is not proof of successful shutdown. Output
quota is 16 MiB and event capacity is 200,000 rows. `CAPTURED_UNQUALIFIED` does
not imply semantic qualification or complete event coverage.

### Exact authorized smoke procedure (not run)

1. Obtain explicit owner authorization for the exact original **synthetic**
   NES or PCE fixture and retain its expected SHA-256. Do not use commercial
   ROMs.
2. Build the standalone host and use the already validated pinned
   `MesenCore.dll`; verify its digest with `--validate-core`. Do not rebuild the
   core unless one of its inputs changes.
3. Hash the host apphost, assembly, `.deps.json`, `.runtimeconfig.json`, core,
   and approved fixture. Choose a fresh output path on an isolated local volume.
4. From PowerShell 7.2 or later, invoke the wrapper below with those exact
   hashes and `-TimeoutSeconds 120 -StartupGate`. The wrapper enforces
   identities, launches one host, requests bounded process-tree cleanup at
   timeout, bounds redirected-output completion, and writes stdout/stderr and
   observed receipts. A descendant-held pipe or uncertain tree cleanup remains
   an explicit non-success disposition. Review host cleanup status separately.

```powershell
$app = (Resolve-Path .\tools\MesenNativeCapture\bin\Release\net9.0\win-x64\MesenNativeCapture.exe).Path
$assembly = [IO.Path]::ChangeExtension($app, '.dll')
$deps = [IO.Path]::ChangeExtension($assembly, '.deps.json')
$runtime = [IO.Path]::ChangeExtension($assembly, '.runtimeconfig.json')
$core = (Resolve-Path .\bin\win-x64\Release\MesenCore.dll).Path
$fixture = (Resolve-Path $env:MESENCE_APPROVED_FIXTURE).Path
$fixtureSha256 = $env:MESENCE_APPROVED_FIXTURE_SHA256
if (-not $fixtureSha256) { throw 'Set the owner-authorized fixture SHA-256' }
if ((Get-FileHash $fixture -Algorithm SHA256).Hash -ne $fixtureSha256.ToUpperInvariant()) { throw 'Authorized fixture hash mismatch' }
$coreSha256 = 'E5C6F79F8B7F4A3A5818A2AE572B25412C2E3558217B9B26E405C39517CA1997'
if ((Get-FileHash $core -Algorithm SHA256).Hash -ne $coreSha256) { throw 'Pinned core hash mismatch' }
$attempt = Join-Path $env:TEMP ("MesenCapture-" + [guid]::NewGuid().ToString('N'))
$out = Join-Path $attempt 'capture.json'
.\tools\MesenNativeCapture\run-capture-watchdog.ps1 `
  -HostExe $app `
  -HostSha256 (Get-FileHash $app -Algorithm SHA256).Hash `
  -AssemblySha256 (Get-FileHash $assembly -Algorithm SHA256).Hash `
  -DepsSha256 (Get-FileHash $deps -Algorithm SHA256).Hash `
  -RuntimeConfigSha256 (Get-FileHash $runtime -Algorithm SHA256).Hash `
  -CoreDll $core -CoreSha256 $coreSha256 `
  -Cpu PCE -OriginalFixture $fixture `
  -FixtureSha256 $fixtureSha256 `
  -OutputJson $out -TimeoutSeconds 120 -StartupGate
```

The `--capture` path and watchdog were not run for this correction; no owner
fixture authorization was provided. The procedure is a qualification handoff,
not a claim that native lifecycle behavior has been smoke-tested.

MesenCE is GPL-3.0. Keep its notices and provide Corresponding Source and
license terms as required before distributing linked binaries or modified
source.
