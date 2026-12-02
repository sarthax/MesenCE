# MDI-PCE-1 attempt 1 (native, one attempt, no retry) - sanitized receipt
Result: **POSITIVE_EVENT_RETRIEVAL, all pre-registered acceptance checks PASS** for this exact fixture/host/core/config only. Pre-registration SHA-256 prefix 10790904.
- Host exe 8C08A5C4...30F7, dll B3950A6B...B0CC (MesenCE PR #4 head 956268cd); core E5C6F79F...1997; fixture A488E569...B008 (PERF-FIXTURE-2). Watchdog exit 0, not timed out, staged inputs stable.
- Window: start scanline 256.18 frame 15, PC 0xE134 (16-bit; old host read 0x05FFE134); end 260.0 same frame 15, PC 0xE135. Master clock delta 5442 (= 4*1365 - 18), CPU cycle delta 1814. timingScanlineCount raw 263 preserved.
- 13 rows, none previous-frame, identical in order/PC/scanline/horizontal/values to the MDI-EVENT-1 historical capture: Irq E136 @242.126; status read 0x20; read 0x10; reg IDs 16 (0x00,0x12), 17 (0x00,0x13), 18 (0x03,0x00); second Irq E136 @242.627; status read 0x10.
- eventAccounting consistent (reported = recheck = copied = serialized = 13, sentinel intact); completeness NOT_ESTABLISHED.
Note: execution reached the same window start as history (256.18), confirming the Pause-stop phase. Not claimed: completeness, determinism, IRQ-vector identity, CPU-cycle units, 262/263 resolution. Attempts 2 and 3 not run.
