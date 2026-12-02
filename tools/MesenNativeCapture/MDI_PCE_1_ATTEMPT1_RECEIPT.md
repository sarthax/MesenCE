# MDI-PCE-1 attempt 1 (native, one attempt, no retry) - sanitized receipt
Result: **POSITIVE_EVENT_RETRIEVAL, all pre-registered acceptance checks PASS** for this exact fixture/host/core/config only. Pre-registration SHA-256 prefix 10790904.
- Host exe 8C08A5C4...30F7, dll B3950A6B...B0CC (MesenCE PR #4 head 956268cd); core E5C6F79F...1997; fixture A488E569...B008 (PERF-FIXTURE-2). Watchdog exit 0, not timed out, staged inputs stable.
- Window: start scanline 256.18 frame 15, PC 0xE134 (16-bit; old host read 0x05FFE134); end 260.0 same frame 15, PC 0xE135. Master clock delta 5442 (= 4*1365 - 18), CPU cycle delta 1814. timingScanlineCount raw 263 preserved.
- 13 rows, none previous-frame, identical in order/PC/scanline/horizontal/values to the MDI-EVENT-1 historical capture: Irq E136 @242.126; status read 0x20; read 0x10; reg IDs 16 (0x00,0x12), 17 (0x00,0x13), 18 (0x03,0x00); second Irq E136 @242.627; status read 0x10.
- eventAccounting consistent (reported = recheck = copied = serialized = 13, sentinel intact); completeness NOT_ESTABLISHED.
Note: execution reached the same window start as history (256.18), confirming the Pause-stop phase. Not claimed: completeness, determinism, IRQ-vector identity, CPU-cycle units, 262/263 resolution. Attempts 2 and 3 not run.

## R1 re-stack addendum (non-native)
PR #4 merged (no force-push) with PR #3 R1 head `a0d91400` after verifying it is the current #3 head. Clean merge; `--self-test` PASS. Attempt 1 above was executed on the PRE-R1 successor (exe 8C08A5C4...30F7, source 956268cd) under direct owner authorization given in this session; that binary is preserved. R1 successor (not natively run): exe 1246A4DF...D39B, dll B82750CF...C577, deps/runtimeconfig identical to the accepted host. Native results do not transfer to the R1 build; repeat attempt 1 on it needs separate authorization.

---
**Supersession note (2026-12-01, MDI-STACK-DOC-1).** Statements above that predate the owner-authorized native attempts ("no native run", native HOLD, "not run" for later attempts, missing MDI-HOST-REPRO-1 disposition, NES-worded `coverageNote`, `sourceCommit` meaning, boolean-vs-tri-state accounting shape) are historical and are superseded by `MDI_PCE_HOST_1_FINAL_QUALIFICATION_RECEIPT.md`. Original text is intentionally left unchanged.
