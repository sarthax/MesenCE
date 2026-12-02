# MDI-EVENT-COMPLETE-1 — Bounded host event accounting (engineering receipt)

Scope: host tooling only (`tools/MesenNativeCapture`). No Core/, InteropDLL/, fixture or interop-ABI change. **No native emulator execution was performed**; only the non-native `--self-test` was run.

Stacked on `feature/mdi-nes-2-capture-window` (`96a6b23b`, MesenCE PR #2) which is stacked on `feature/mdi-1b-native-capture` (`8b0dfb02`, PR #1). Accepted successor-host binaries (exe `43CE9FB7…302C`, dll `48079E97…4C43`) and historical captures are untouched.

## Field semantics (existing interfaces only)
| Field | Meaning |
|---|---|
| requested config | What the host sends via `SetEventViewerConfig` (all categories visible, previous-frame hidden). |
| effective readback | **Unsupported**: interop has a setter but no getter. Recorded as `UNSUPPORTED_NO_GETTER_IN_INTEROP`, never inferred. |
| reportedCount | `GetDebugEventCount` after snapshot+filter = visible events in the snapshot (post-filter; pre-filter total is not observable). |
| allocationRecords / maxCopyRequested | Destination capacity; derived from reportedCount (+1 sentinel record) and capped at 200000. |
| copiedCount | Value written back to `max` by `GetDebugEvents` (= min(max, size)). No truncation flag exists. |
| serializedRowCount | Rows emitted to JSON; must equal copied. Per-type and previous-frame counts split debugger-generated rows from guest Register rows. |
| sentinel | One extra pre-filled (0xA5) record: shows the copy stayed within what it reported and that the count did not grow between two reads. It is **not** evidence of complete guest activity. |

`eventAccounting` is emitted only with `--event-accounting` (optional watchdog `-EventAccounting`); `completeness` is always `NOT_ESTABLISHED`; any observed inconsistency fails the capture as partial.

## Self-tests added (non-native)
Zero events; exact-size plus sentinel; count mismatch; count change between reads; more events than reported; copy over request; excessive count (>200000); sentinel overwrite; serialization mismatch; row classification; no readback/completeness claim; flag parsing (original 7-arg, `--stop-scanline`, both orders, duplicates, unknown); `eventAccounting` absent when disabled.

## Build/pins
Build: .NET SDK 9.0.312, `-c Release -p:CETCompat=false`, output `builds/mdi-event-complete-1/out`. New exe `2dcad148…`, dll `fefb88f6…`; deps.json and runtimeconfig hashes identical to the accepted host. `--self-test` → `SELF_TEST_PASS`.

## Native acceptance proposal (NOT executed; needs separate owner authorization)
One run, same fixture/core/window (`-Cpu NES -StopScanline 250 -EventAccounting`), fresh attempt dir, pre-registered. Compare semantic rows to MDI-NES-2/3 (expect 1 Nmi + 6 Register); `eventAccounting.consistent=true`, reportedCount==recheck==copied==serialized==7, sentinelIntact. Could establish: count/copy/serialization consistency and no over-return in that run. Remains unqualified: universal completeness, pre-window and previous-frame events, effective config, truncation in the core, PCE parity.

## Disposition
Scoped **GO** for the opt-in accounting extension (non-native). Event completeness **UNQUALIFIED**. MDI-HOST-REPRO-1 disposition not available at time of writing; accepted host binaries preserved.

## R1 closeout (MDI-EVENT-COMPLETE-1-R1)

### Host reproduction findings (MDI-HOST-REPRO-1)
- Accepted host exe, deps.json and runtimeconfig.json reproduced byte-identically; the managed DLL did **not** (PE/debug-directory timestamps, module ID, PDB ID/checksum differed; IL and managed metadata matched within that review's scope). Whole-file DLL reproducibility remains **HOLD**.
- Successor artifact hashes below identify those specific builds only; no attempt was made to force historical hashes. Accepted MDI-NES-2/3 binaries are untouched.
- Successor build: .NET SDK 9.0.312, `dotnet build MesenNativeCapture.csproj -c Release -p:CETCompat=false -o <dir>`; run with .NET 9.0.23 runtime.

### Accounting semantics corrections
| Finding | Disposition |
|---|---|
| Empty tail reported as intact | Fixed: `sentinelStatus` is `INTACT_INSPECTED` / `MODIFIED` / `UNAVAILABLE_CONSUMED` (/`NOT_ALLOCATED`), with `sentinelBytesInspected`. Consumed sentinel is never "intact" and is an inconsistency. Replaces the earlier boolean (field never published beyond this draft). |
| maxCopyRequested includes sentinel | Clarified: new `requestedCapacityRecords` (excludes sentinel). `sentinelDetects` / `sentinelDoesNotDetect` state scope: detects count growth between reads, over-return, and writes past the returned count inside the allocation; does **not** detect writes beyond the allocation or hidden events. `copied > maxRequested` is labeled a returned-value contract violation. |
| serialized vs min(copied, reported) | Fixed to the documented strict contract `serialized == copied`; growth/reduction and over/under-return are labeled distinctly. Previously already rejected via `copied != reported`; now each field is individually correct. |

### Non-native tests
`--self-test` (no core loaded): `SELF_TEST_PASS`. New cases: zero events; copy consuming the sentinel; copy over requested capacity; empty/unavailable sentinel; count growth and reduction; serialized shorter/longer than copied, and equal to reported but not copied; excessive count; disabled behavior (flag parsing, `eventAccounting` omitted).

### Artifacts
- R1 build (`builds/mdi-event-complete-1-r1/out`): exe `8c08a5c4…`, dll `a4dfab2d…`; deps.json/runtimeconfig identical to accepted host.
- First PR #3 build (`builds/mdi-event-complete-1/out`, exe `2dcad148…`, dll `fefb88f6…`) preserved, superseded.
- Accepted host (`builds/mdi-nes-2/out`) exe `43CE9FB7…` unchanged.

### Limitations (unchanged)
Completeness UNQUALIFIED; effective config unreadable; pre-filter count, pre-window and previous-frame events not covered; DLL provenance HOLD; no native acceptance performed.

---
**Supersession note (2026-12-01, MDI-STACK-DOC-1).** Statements above that predate the owner-authorized native attempts ("no native run", native HOLD, "not run" for later attempts, missing MDI-HOST-REPRO-1 disposition, NES-worded `coverageNote`, `sourceCommit` meaning, boolean-vs-tri-state accounting shape) are historical and are superseded by `MDI_PCE_HOST_1_FINAL_QUALIFICATION_RECEIPT.md`. Original text is intentionally left unchanged.
