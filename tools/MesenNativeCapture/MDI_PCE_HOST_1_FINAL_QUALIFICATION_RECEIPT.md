# MDI-STACK-DOC-1 — Final qualification receipt for the PCE capture host (documentation only)

Date: 2026-12-01. Scope: documentation only, `tools/MesenNativeCapture/*.md`. No implementation file, binary, core, fixture or capture was changed, built, executed or byte-read for this receipt. Hashes below are copied from preserved approved metadata (`params.json`, `*.host-run.json`, `*.watchdog.json`, pre-registrations); no artifact bytes were opened.

Stack (all drafts, verified 2026-12-01): #1 `8b0dfb025f315ddc929a3bf159293c94a9c247ef` -> #2 `96a6b23bbdedd78c0d610b506b810b9fec731834` -> #3 `a0d9140058772f107e4fce464029f403d9e44552` -> #4 (code head before this doc commit) `b49064b0624fda8eb760d5814c016c382397ba86`. Independent QA input: MDI-STACK-QA-1 receipt (SHA-256 `28963E63D379D1816C34F4941D511811860B4F7BB0AD7B50D13DF09E1A861C26`, 11,135 bytes). Related: NES2PCE #471 (SOL-26 ADR, merged `7df574202d55d88a0d97fc30d5ff53d0cd6a4fb9`, architecture only) and NES2PCE #497 (draft: SOL-26 docs, generator, test).

## 1. Authorization chronology (reconciles earlier "no native run" statements)
1. MDI-PCE-HOST-1 original authorization: host-only ABI/window implementation, non-native tests, scoped draft PR. Native execution was NOT authorized at that point; the PR body and `MDI_PCE_HOST_1_RECEIPT.md` correctly said "no native run" for that phase.
2. Subsequent direct owner authorizations (separate, one per allocation, given in chat): attempt 1, then attempt 2 (negative controls), then attempt 3 (repeat on R1). All three allocations are now **consumed**; none remains.
3. Those statements in the original PR description and receipts were true when written and are superseded (not rewritten) by this receipt.

## 2. Native launches actually executed
Three allocations, five individual native launches. One earlier attempt-1 command failed at parameter binding (bad JSON escapes) before any native process started; it consumed nothing and is not a launch.

| # | Allocation | Launch | Host | Fixture | StopScanline | Process / exit | Outcome |
|---|---|---|---|---|---|---|---|
| 1 | Attempt 1 | positive | pre-R1 (source 956268cd) | PERF-FIXTURE-2 | 260 | pid 77504, exit 0 | POSITIVE, 13 rows |
| 2 | Attempt 2 | 2A CPU-call fixture | R1 | CPU-call (#449) | 260 | pid 47624, exit 0 | EMPTY_EVENT_RETRIEVAL (expected; not a failure) |
| 3 | Attempt 2 | 2B early target | R1 | PERF-FIXTURE-2 | 10 | pid 66248, exit 3 | refused before stepping (partial only) |
| 4 | Attempt 2 | 2C 262 target | R1 | PERF-FIXTURE-2 | 262 | pid 43752, exit 3 | refused before stepping (partial only) |
| 5 | Attempt 3 | repeat positive | R1 | PERF-FIXTURE-2 | 260 | pid 54436, exit 0 | POSITIVE, 13 rows |

All: 120 s watchdog, `PROCESS_EXITED_ZERO` or expected non-zero (3) for refusals, pinned inputs stable, host cleanup PASS, Windows 10.0.19043, .NET 9.0.23, `-p:CETCompat=false`, EventAccounting on, no retries.

## 3. Recorded identities (full SHA-256, from preserved metadata)
| Item | Value |
|---|---|
| Core `MesenCore.dll` (all 5 launches) | `E5C6F79F8B7F4A3A5818A2AE572B25412C2E3558217B9B26E405C39517CA1997` |
| Pre-R1 host exe (attempt 1) | `8C08A5C40F8071E71184233BC4E3AE30BED13FF9D114148406AC88C55C3E30F7` |
| Pre-R1 managed DLL (attempt 1) | `B3950A6B0CE76441D2B545C34FBBEED61F14E487814BCE285362A9DB37ABB0CC` |
| R1 host exe (attempts 2, 3) | `1246A4DFC981C71846CE698051F73791951B2A637E55D21607AC8D6672D5D39B` |
| R1 managed DLL (attempts 2, 3) | `B82750CF5CFE2E451BB6EBC9C5F04FA06083C5CABA749C48C28A32C9D5BBC577` |
| deps.json (both hosts) | `F7A08C8816029169C8505EE72E2C148C1EE7F34026582D1904EF1BBF2092C9F7` |
| runtimeconfig.json (both hosts) | `86F305ACED9638BCF63E9ED062B33BD4B51EDE05E37BBDEC2EA3EB782A606483` |
| Watchdog script `run-capture-watchdog.ps1` | `1C6A8AFCE907B63B56856DE1971699CBE4426A73BDFA8DD85D24D0412765F6F2` |
| PERF-FIXTURE-2 (32768 B) | `A488E569B142B4C277539F73EF51EAF37EB7F675AF50607ACA0AFD3A2978B008` |
| CPU-call fixture (8192 B) | `7ABAF96FEFCF9AFDBC6092B9968DB8C1A0A320975CF14D9D3EA9AF80ACCFFFF6` |
| Attempt 1 capture.json | `F93799C21508939964F6E17FD44A2BDB7969EDCDD6842920466798C3618959A4` |
| Attempt 2A capture.json | `033223F32BAAB937FBF7D491725CB04E371AE1825A5AB3010EE97830ADAD3B95` |
| Attempt 2B capture (partial only) | no capture.json; `capture.json.partial.json` `DEAD5AC8BDA013BB272B521ECF8FDBED25286797AF074957FB3CCBE6A67DF98D` |
| Attempt 2C capture (partial only) | no capture.json; `capture.json.partial.json` `6986E2C467A7BFE41181F6719A4068D9DB4082796E22F390906916C5F32B1872` |
| Attempt 3 capture.json | `91C595A55EFEFF7AA82D9A8B32285B4084C1F5FB5C2A8A92418E1DB9E21E1E4F` |
| Attempt 1 pre-registration (`run/mdi-pce1/PREREGISTRATION.md`, `.sha256` file) | `1079090404E2359D9B25BEE4AFA070D41E8388833C36BC5D9E37A262DD6F39E5` |
| Attempt 2 pre-registration | `713179966B79D862E998A3238A550D1EA057441E4F6F7684DEF441EDEF22FAA0` |
| Attempt 3 pre-registration (565 B) | `AA207BCDB67A4C1DE1155A71340658800CEFB88A4F8C894EEDBA9BFC374D4FB5` |

Unavailable: no separately recorded hash of the PCE-HOST-1 source tree beyond commit identity (pre-R1 host built from uncommitted-patch-over-8b0dfb02 lineage per MDI-HOST-REPRO-1; source commit 956268cd); configuration is recorded as parameters (`params.json`), not as a hashed file. Capture stdout/stderr log hashes are not recorded in the approved metadata. These are marked UNAVAILABLE and were not recovered from artifact bytes.

## 4. Results
- **Attempt 1 (positive, pre-R1 host).** 13 rows (2 Irq PC 0xE136 at scanline 242.126 and 242.627, 11 Register), no previous-frame rows, accounting 13/13/13/13. Window 256.18 (frame 15, PC 0xE134, CPU 1785373, master 5356278) to 260.0 (PC 0xE135, CPU 1787187, master 5361720); CPU delta 1814, master delta 5442 = 4*1365-18.
- **Attempts 2A/2B/2C (negative controls, R1 host).** 2A: empty retrieval is classed EMPTY_EVENT_RETRIEVAL, distinct from BOUNDARY_FAILURE. 2B (target 10, before start) and 2C (target 262, rejected by the 261 conservative cap) refused before stepping with exit 3. 2C proves the host cap and metadata handling only; it does **not** resolve 262 vs 263.
- **Attempt 3 (positive, R1 host).** Rows and boundary values identical to attempt 1; accounting counters identical (13/13/13/13); the accounting object differs in shape (section 6).
- **Claim made:** cross-revision agreement of retrieved rows, window boundaries and counters between the pre-R1 and R1 hosts on this fixture, core and configuration. **Not claimed:** identical-binary reproducibility (the two positives ran on different binaries), because the host binary changed between attempt 1 and attempt 3.
- Qualification binding: PCE results bind to R1 DLL `B82750CF…` (attempts 2, 3) and, for attempt 1 only, `B3950A6B…`. NES results (MDI-NES-2/3) bind to host `43CE9FB7…`/`48079E97…` (PR #2 content); the NES path under #3/#4 has had **no native rerun**, so no NES qualification is claimed for the #4 binary beyond non-native self-tests.

## 5. Supersessions and corrections (dated 2026-12-01; originals preserved)
| Earlier statement | Where | Status |
|---|---|---|
| "No native run" / "No native emulator execution" | PR #4 original description; `MDI_PCE_HOST_1_RECEIPT.md` line 3 | Accurate for the host-only phase; superseded by section 2 |
| "Native PCE-1 acceptance: HOLD pending owner authorization" | `MDI_PCE_HOST_1_RECEIPT.md` Dispositions | Superseded: authorized, all three allocations consumed, scoped GO per section 4 |
| "MDI-HOST-REPRO-1: no disposition artifact found" | `MDI_PCE_HOST_1_RECEIPT.md` line 9 | Superseded: MDI-HOST-REPRO-1 recorded a partial GO (exe/deps/runtimeconfig byte-identical across 5 rebuilds; managed DLL not). Build-source reproducibility remains HOLD |
| "Attempts 2 and 3 not run"; "Attempt 3 not run"; "Repeatability and R1 positive repeat not run" | attempt 1 and attempt 2 receipts | Superseded: attempts 2 and 3 were executed (section 2) |
| Attempt 1 receipt's "status read 0x20; read 0x10; reg IDs…" wording | attempt 1 receipt | Ambiguous versus the 13-row table; the preserved capture JSON is authoritative |
| `coverageNote` "…since the last scanline -1 StartFrame clear" | every PCE capture | NES wording. For PCE, events clear at VDC1 scanline wrap to 0 (SOL-26 ADR, NES2PCE #471; see #497). Captures are not rewritten; consumers must treat the note as NES-worded boilerplate for PCE |
| `sourceCommit` `775651628f7c7339f22200746d80114ca6ba0deb` | every capture | This is the **core pin** (PR #1 base), not the host source identity. Host identity is bound only via watchdog hashes (section 3) and receipts |
| "field never published beyond this draft" (boolean `sentinelIntact`) | `MDI_EVENT_COMPLETE_1_RECEIPT.md` | Incorrect: attempt 1's preserved capture contains `sentinelIntact` |

## 6. Accounting shapes (both labelled `event-accounting-v1`)
- **Shape A (pre-R1, attempt 1 and MDI-EVENT-1-era hosts):** boolean `sentinelIntact`; no `sentinelStatus`/`sentinelBytesInspected`/`requestedCapacityRecords`. A boolean "intact" could be reported for an uninspected empty tail.
- **Shape B (R1, attempts 2A and 3):** tri-state `sentinelStatus` (`INTACT_INSPECTED`/`MODIFIED`/`UNAVAILABLE_CONSUMED`/`NOT_ALLOCATED`) plus `sentinelBytesInspected` (80 in attempt 3) and additional capacity fields; strict reported == recheck == copied == serialized.
- Both carry the same schema label. Historical captures are **not relabelled** and the shapes are **not interchangeable**.
- Downstream consumers MUST discriminate by field presence (A: `sentinelIntact` only; B: `sentinelStatus` present), MUST reject captures with neither or both, and MUST NOT map `sentinelIntact=true` to `INTACT_INSPECTED`.
- **Proposed (not implemented):** a separately versioned successor, e.g. `event-accounting-v2`, defining shape B only, with a mandatory `schemaVersion` discriminator emitted by the host, a converter note stating Shape A is unconvertible without re-inspection, and consumer tests for ambiguous/unsupported combinations. Requires an owner-approved implementation task; no host change is made here.

## 7. Retained limitations
Event completeness NOT_ESTABLISHED (sentinel proves count/copy consistency only). Native NES accounting unqualified (never run natively). PCE CPU `CycleCount` units unqualified (CPU delta 1814 vs master 5442, ratio 3, unexplained). 262/263 scanline discrepancy unresolved (`timingScanlineCount` 263 vs `snapshotScanlineCount` 262; raw values preserved). IRQ-vector identity unqualified. NES boundary PC pollution retained (u32 read of a u16 PC; e.g. 2164244556 = 0x80FFC04C, true PC 0xC04C); PCE PC is correctly u16. Build-source reproducibility HOLD (managed DLL not byte-reproducible). Universal determinism and cross-platform timing parity unqualified. Retrieved current-frame events may predate the bounded step window (events at scanline 242 versus window start 256.18): the profiler is window-bounded while events are frame-bounded. Debugger-generated events (e.g. Register events from debugger reads) must remain distinguishable from guest-generated events; no classification is made here.

## 8. Remaining integration blockers
1. Owner approval of this documentation and the accounting-versioning decision (section 6); no merge is authorized.
2. Merge sequence (owner decision): #1 -> retarget #2 -> #2 -> #3 -> #4; #497 independent.
3. No NES native rerun on the #3/#4 host; do not claim NES qualification for that binary.
4. Build-source reproducibility HOLD.
