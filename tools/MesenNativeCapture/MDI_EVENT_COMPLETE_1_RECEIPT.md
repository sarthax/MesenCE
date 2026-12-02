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
