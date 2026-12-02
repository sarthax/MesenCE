# MDI-PCE-1 attempt 2 (negative controls) - sanitized receipt
One launch per control, no retry, R1 successor host (exe 1246A4DF...D39B; core E5C6F79F...1997). Attempt 3 not run.
- (a) CPU-call fixture (8192 B, SHA 7ABAF96F...FFF6), target 260: PASS. Start 256, end 260.0 same frame 15, outcome EMPTY_EVENT_RETRIEVAL, 0 rows (no IRQ, no register-ID 16-18 rows); not BOUNDARY_FAILURE. Empty is distinguished from boundary failure.
- (b) PERF-FIXTURE-2, target 10: PASS. Refused before stepping (target not after start scanline), BOUNDARY_FAILURE, exit 3, stepRequested false, partial evidence preserved.
- (c) PERF-FIXTURE-2, target 262: PASS. Refused before stepping (beyond PCE conservative last line 261), BOUNDARY_FAILURE, exit 3.
Not claimed: completeness, determinism, 262/263 resolution. Repeatability (attempt 3) and R1 positive repeat not run.

---
**Supersession note (2026-12-01, MDI-STACK-DOC-1).** Statements above that predate the owner-authorized native attempts ("no native run", native HOLD, "not run" for later attempts, missing MDI-HOST-REPRO-1 disposition, NES-worded `coverageNote`, `sourceCommit` meaning, boolean-vs-tri-state accounting shape) are historical and are superseded by `MDI_PCE_HOST_1_FINAL_QUALIFICATION_RECEIPT.md`. Original text is intentionally left unchanged.
