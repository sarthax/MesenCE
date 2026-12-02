# MDI-PCE-HOST-1 — PCE capture host ABI and window qualification (engineering receipt)

Scope: host tooling only (`tools/MesenNativeCapture`). No Core/, InteropDLL/, fixture or interop-ABI change. **No native emulator execution**; only the non-native `--self-test` (no core loaded).

## Baseline and dependencies
- Stacked on `feature/mdi-event-complete-1` `5e3b48f5` (MesenCE PR #3, draft) -> `96a6b23b` (PR #2) -> `8b0dfb02` (PR #1). Chosen because it already contains #1, #2 and the opt-in event accounting; avoids a parallel edit of the same host.
- SOL-26 ADR (NES2PCE PR #471, merged, `7df574202d55d88a0d97fc30d5ff53d0cd6a4fb9`): architecture only, not an emulator pin. Used for: PCE StartFrame clears at VDC1 wrap to 0; no per-row frame/loss counter; previous-frame fill kept off; profiler cycles are CPU `CycleCount`, not master ticks.
- MDI-NES-3 accepted config (host exe `43CE9FB7...302C`, core `E5C6F79F...1997`) preserved; NES path unchanged. MDI-EVENT-COMPLETE-1 accounting preserved (completeness still UNQUALIFIED).
- **MDI-HOST-REPRO-1: no disposition artifact found locally; source-to-binary rebuild of the accepted host stays unreproduced.** This PR replaces no accepted artifact.

## P1 ABI findings
- `PceCpuState` (size 16): u64 CycleCount@0, **u16 PC@8**, u8 SP@10, u8 A@11, X@12, Y@13, PS@14. The old host read a u32 at offset 8, so PC included SP/A.
- Historical evidence (MDI-EVENT-1): boundary PC read `0x05FFE134` / `0x05FFE136` (SP=0xFF, A=0x05 in the high bytes); true PC `0xE134` / `0xE136`. Event-row PCs (`0xE136`) were unaffected (separate field).
- **Finding for owner:** `NesCpuState` has the same shape (u16 PC@8, SP@10, A@11; size 24), so the existing NES u32 read has the same pollution. Per "preserve NES decoding" it is kept byte-for-byte as a labelled LEGACY path so accepted NES receipts stay comparable. Correcting it is an owner decision.
- Fix: `CpuStateLayout.DecodeProgramCounter(cpu, bytes)`: PCE masks to u16; NES legacy u32; any other CPU throws (fail closed); short buffer throws. `abi_probe.cpp` gains static_asserts for PC/SP/A offsets and sizes of both CPUs (compile-time only; the probe was not built here against core headers).

## P2 timing semantics (source inspection; raw values preserved)
- `PceConstants::ScanlineCount=263` feeds timing metadata; VCE/PpuFrame use 262 unless VCE CR bit 2 (then 263). Historical capture shows `snapshotScanlineCount=262` vs `timingScanlineCount=263`. **Unresolved, not normalized**; raw 263 is kept in every boundary record.
- VDC HClock is in master-clock units, 1365 per scanline; scanline 0-based; wrap to 0 = StartFrame / event clear.
- CPU `CycleCount` units/speed: **UNQUALIFIED** (observed CPU +119,208 vs master +357,630 per frame, ratio 3; slow-mode behavior unverified). No NES-style `cycles/3` conversion is used for PCE.

## P3 host changes
- `--stop-scanline` accepted for NES and PCE (other CPUs rejected). Original capture (no flag) and NES window logic unchanged (new `cpu` parameters default to NES).
- PCE plan gate: start phase known and stable; start scanline >= 0; target > start scanline; target <= min(reported last line, **261**), so a 262/263-ambiguous line is never a target.
- PCE end gate: master clock stable; same VDC frame identity (wrap detector); scanline == target; HClock <= 12 (one slowest CPU cycle; expected 0); CPU and master progress > 0; master delta <= (lines+1)*1365; CPU delta <= master delta (unit-agnostic sanity only). Failure -> `BOUNDARY_FAILURE`, distinct from `EMPTY_EVENT_RETRIEVAL`.
- No claim of IRQ-vector identity (event carries PC at IRQ entry only).

## P4 non-native tests (`--self-test` -> SELF_TEST_PASS)
PCE PC with nonzero SP/A (0xFF/0xAB); zero SP/A; legacy NES decode; unsupported CPU; short buffer; valid PCE plans (258, 261); rejected 262, equal-to-start, before-start, unknown start, unsupported CPU, 262-count metadata; end-gate cases (valid, HClock slack edge 12/13, wrong scanline, frame wrap, no CPU/master progress, master over bound, CPU > master, unstable, unknown); NES default checks unchanged; raw 263 preserved; empty vs failed disposition. Pre-existing CLI/schema/accounting tests run in the same self-test.

## Successor artifacts (not committed; `builds/` untracked)
Build: .NET SDK 9.0.312, `-c Release -p:CETCompat=false`, output `builds/mdi-pce-host-1/out`.
exe `8c08a5c40f8071e7...`, dll `b3950a6b0ce76441...` (prefixes; full hashes to be recorded in the pre-registration), deps.json `f7a08c88...` and runtimeconfig `86f305ac...` identical to the accepted host. Source commit = this PR head.

## P5 native acceptance proposal (NOT executed; each attempt needs separate authorization)
- Fixture PERF-FIXTURE-2 (32768 B), SHA-256 `a488e569b142b4c277539f73ef51eaf37eb7f675af50607aca0afd3a2978b008` (matches `fx2/PERF_FIXTURE_2.md`, `manifest.json` and MDI-EVENT-1 capture). Core `E5C6F79F8B7F4A3A5818A2AE572B25412C2E3558217B9B26E405C39517CA1997`.
- Historical MDI-EVENT-1 (PCE, PpuFrame step, 13 rows, none previous-frame), in order: Irq @E136 242.126; Register read val 0x20 (VDC status) @E13A; Register val 0x10 @E163; then writes register IDs 16 (0x00 then 0x12), 17 (0x00 then 0x13), 18 (0x03 then 0x00) with interleaved select writes, ending @E18B; second Irq @E136 242.627; VDC status read val 0x10 @E13A. Required ORDER is that sequence; the 13-row total is observed history, not an arbitrary gate (the accounting proves consistency).
- Attempt 1 (positive): `-Cpu PCE -StopScanline 260 -EventAccounting`. Historical Pause stop is scanline 256, so target 260 is after both IRQ sequences (<= 242.7) and before the scanline-0 clear. Pass: POSITIVE_EVENT_RETRIEVAL, same frame identity, the ordered rows above present, no previous-frame rows, accounting consistent, 16-bit boundary PC. If the start phase differs, the plan gate refuses before stepping (HOLD, no retry).
- Attempt 2 (negative controls): (a) #449 CPU-call fixture (8192 B), same window: expect no IRQ / register-ID 16-18 rows; not BOUNDARY_FAILURE. (b) Targets 10 and 262 refused before stepping.
- Attempt 3 (independent repeat): fresh attempt dir, same configuration; compare semantic rows to attempt 1.
- Identity rules as MDI-NES-3: pre-registration hash before launch, host/core/fixture hashes before and after, 120 s watchdog, one attempt each, no retry.

## Dispositions
- PCE PC ABI correction: scoped **GO** (non-native).
- PCE window host support: scoped **GO** (non-native); native behavior **UNVERIFIED**.
- PCE CPU-cycle bound: **UNQUALIFIED** (master-clock bound substituted). 262/263: **UNRESOLVED**.
- Native PCE-1 acceptance: **HOLD** pending owner authorization. MDI-HOST-REPRO-1 / rebuild reproducibility: **HOLD** (not addressed).

## Owner decisions remaining
1. Authorize native attempts 1/2/3 separately.
2. Correct the NES boundary PC pollution (changes the NES `pc` boundary field) or keep legacy.
3. Resolve 262/263 via an independent VCE CR bit-2 observation (needs a native read or interop change).
4. Window target 260 vs 261.

---
**Supersession note (2026-12-01, MDI-STACK-DOC-1).** Statements above that predate the owner-authorized native attempts ("no native run", native HOLD, "not run" for later attempts, missing MDI-HOST-REPRO-1 disposition, NES-worded `coverageNote`, `sourceCommit` meaning, boolean-vs-tri-state accounting shape) are historical and are superseded by `MDI_PCE_HOST_1_FINAL_QUALIFICATION_RECEIPT.md`. Original text is intentionally left unchanged.
