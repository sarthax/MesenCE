# MesenCE native capture host (MDI-1B)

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

## Run gate and limits

`--capture` requires explicit core and fixture SHA-256 values, exact CPU
selection (`NES` or `PCE`), a fresh output path, and one PPU-frame step. The
host uses a private per-attempt home, disables video/audio/input devices,
disables previous-frame event fill, validates the held start/end/readback timing
tuples, bounds events to 200,000 rows, allocates the full 100,000 profiler
buffer, and caps serialized output at 16 MiB. Output is atomically published;
errors attempt a `.partial.json` receipt. `CAPTURED_UNQUALIFIED` is not semantic
qualification. A process watchdog must wrap the executable because native
calls may block; kill only the isolated host process.

`--validate-core` verifies AMD64 PE identity, the caller-pinned core digest,
required exports, and managed ABI layout without initializing the emulator.

Fixture execution remains conditional on separate owner authorization and was
**NOT RUN** for this assignment. The `--capture` path is source-only at this
stage: initial debugger-held state, `Step(PpuFrame)` behavior, event-counter
stability, and shutdown duration require that later authorized smoke.

MesenCE is GPL-3.0. Keep its notices and provide Corresponding Source and
license terms as required before distributing linked binaries or modified
source.
