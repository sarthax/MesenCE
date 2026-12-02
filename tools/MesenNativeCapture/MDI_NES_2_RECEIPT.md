# MDI-NES-2 — Bounded Debugger Event Capture Window: Consolidated Engineering Receipt

Date: 2026-12-01. Scope: NES native debugger event retrieval with the existing fixture and a separately pinned successor diagnostic host. No emulator core change, no fixture change, no ROM beyond the original CC0 fixture.

## Verdicts (scoped)
- **GO (scoped):** bounded positive native NES debugger event retrieval was observed in one attempt, for this fixture/host/core only.
- **Not claimed:** event completeness, determinism (single run), NES/PCE parity, CET-enabled execution, IL equality with the original host.

## Identities
| Item | Value |
|---|---|
| Original host (preserved, untouched) | `MesenCE-MDI-1B` @ `8b0dfb02`, branch `feature/mdi-1b-native-capture` |
| Successor host | `MesenCE-MDI-NES2` @ `af45b39a`, branch `feature/mdi-nes-2-capture-window` (cut from `8b0dfb02`) |
| Successor patch (2 files, +145/-8) SHA-256 | `23796a80a483cda9ca6c9a5f4b782dc67fdd6b30967fa3104a799655c6b47a32` |
| Successor exe | `43CE9FB77AE0DD5959AD6A8851D21A6523E3241D867FD799A063F6DC340F302C` |
| Successor dll | `48079E97B33C2E8CB49E0DEA4237BBABFCBB48D8E902926AEBDBBAF826104C43` |
| deps.json / runtimeconfig | `F7A08C88…92C9F7` / `86F305AC…A606483` |
| Core DLL (unchanged, verified pre and post) | `E5C6F79F8B7F4A3A5818A2AE572B25412C2E3558217B9B26E405C39517CA1997` |
| Fixture `nes_event_fixture1.nes` (unchanged, verified pre and post) | `71ee664cfcde1c21b9c07666d59e490d7657da9b6fea10a29f6862aaecaf1b1c` |
| Pre-registration SHA-256 (written before the run) | `11a49ecadd776ff0f74d7df097057ed0848007558e65d3caa7d3a10f237ae990` |
| MDI-NES-2 capture.json SHA-256 | `C65A64091BB79280E09BE820CA8C1AF8F8748952D1CFD830403D6DE8C010FAC1` |
| Original MDI-NES-1 capture.json (preserved) | `B3F1041D6353F8632E1236A7E9C1B31D2239B52D2D4E13ACA49639070586DF6C` |
Build: .NET SDK 9.0.312, `-p:CETCompat=false`, runtime 9.0.23 (portable), PowerShell 7.4.22 watchdog (120 s).

## Host change
Opt-in `--stop-scanline <n>` (0..311), NES only. One `StepType.SpecificScanline` (7) step, stopping at cycle 0 of scanline n. Fail-closed gates: start raster phase known/stable and scanline >= 0; target after start and within the frame (no wrap); end scanline == target, end cycle <= 2, CPU progress positive and bounded by one frame. Outcome classes BOUNDARY_FAILURE / EMPTY_EVENT_RETRIEVAL / POSITIVE_EVENT_RETRIEVAL; boundary failure gives exit 3. Original single-PpuFrame mode and JSON schema unchanged when the flag is absent (`captureWindow` omitted when null). `--self-test` including new window tests: SELF_TEST_PASS.

## Why MDI-NES-1 had zero rows
PpuFrame = 341 x scanlineCount PPU steps, so it ends at the same raster phase (240.12 -> 240.12). The NMI at 241 happened inside the step, and the scanline -1 StartFrame wrap then moved current events into the hidden previous-frame list. Stopping at a scanline after 241 and before the wrap keeps the events.

## Native attempt (single, no retry)
- Start: frame 16, scanline 240 cycle 12, CPU 444212. End: frame 16, scanline 250 cycle 0, CPU 445344 (same frame; delta 1132 CPU cycles). Gate passed; `captureWindow.outcome = POSITIVE_EVENT_RETRIEVAL`, no failureReason.
- Step: SpecificScanline, count 250, completion PpuStep.
- 7 events retrieved (capacity 7/7 reported by host as copied==filtered==7).
- Watchdog: PROCESS_EXITED_ZERO, not timed out, pinned inputs stable, cleanup PASS, core/fixture hashes unchanged after run.

### Rows (all not previous-frame)
| # | Type | PC | Scanline.cycle | Operation |
|---|---|---|---|---|
| 1 | Nmi (debugger-generated) | 0xC04F | 241.25 | — |
| 2 | Register | 0xC050 | 241.45 | read $2002 (value 0x85, unpinned) |
| 3 | Register | 0xC058 | 241.75 | write $2005 = 0x00 |
| 4 | Register | 0xC05B | 241.87 | write $2005 = 0x00 |
| 5 | Register | 0xC060 | 241.105 | write $2006 = 0x20 |
| 6 | Register | 0xC065 | 241.123 | write $2006 = 0x00 |
| 7 | Register | 0xC06A | 241.141 | write $2007 = 0xA5 (target PPU 0x2000 value 0xA5) |
Row PCs are the event PC as reported by the core (0xC04F = 49231 etc.).

## Evaluation against pre-registration
(a) boundary gate: PASS. (b) Nmi row near 241: PASS (241.25). (c) guest register ops in the expected order with expected values: PASS (the $2002 value is unpinned and not counted). (d) no Irq row: PASS. (e) BgColorChange kept separate: vacuous, none observed in this window (not a mismatch). (f) profiler NMI-handler entry (PRG offset 0x4F): callCount 1, 55 cycles, consistent with one Nmi row: PASS. (g) exit 0, cleanup PASS, hashes stable: PASS.

## Remaining limitations
- One run: determinism and completeness unqualified. Event buffer capacity use was 7 of 7 reported; overflow cannot be excluded from this evidence alone, though the 6 expected guest operations plus the Nmi are all present.
- SpecificScanline halts at scanline T cycle 0; it is not a general sub-scanline breakpoint.
- NES scanline count 262; the PCE 262/263 discrepancy remains open. No NES/PCE parity claim.
- Original host revision mismatch (1e4b984 vs 8b0dfb0), IL equality unproven, CET-enabled execution unqualified.
- Hashes are preflight/post-run identities; a privileged concurrent writer is not excluded.

## Recommendation
Integrate the window mode into the analytical pipeline only as an opt-in, NES-only, fixture-scoped diagnostic: keep the fail-closed gates, record the window boundary in every receipt, label debugger-generated Nmi/BgColorChange separately from guest Register rows, and require an independent repeat run before treating event retrieval as deterministic.

## Status
Draft PRs only; no merge authorization granted for #497 or the successor PR.
