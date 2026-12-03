# MDI-NATIVE-READBACK-2-R1 — PCE effective mapping witness

**Status:** host-side source qualification complete; native operational qualification remains HOLD.
**Host implementation:** `591e76d8c74dec1afd93fca54b1b794cb2e82ca4` (successor of accepted `936fd106741f57b432f4be3a676d7fcc7014b071`).
**Host source identity:** this MesenCE repository commit, separately identified from the native core source below.
**Native core source:** MesenCE `775651628f7c7339f22200746d80114ca6ba0deb` (unchanged).
**Fixture source:** NES2PCE `main` `e3d05e9bc618f3006a4c4e539d17537e9d2c3c03`.
**MesenCE development identity:** `nes2pce/dev` `df7e8f5d74bd7c315d1cfc3f67f6a05b58ae79ec`.

## Decision

The existing `GetAbsoluteAddress` interface is sufficient to establish the
effective PCE marker and executable backing locations without decoding CPU
state or asserting a numeric MPR value. The opt-in sidecar can therefore
establish limited PCE startup readiness when both translations, the marker,
post-marker PC, cold-start evidence, stopped-state/boundary checks, and exact
identities agree.

The translation establishes *where* a logical address resolves in backing
memory. It does not identify the numeric MPR bank: mirrored banks may resolve
to the same `MemoryType` and offset. `runtimeMpr1Observed` remains
`NOT_OBSERVED`; source-declared MPR1 `$F8` is recorded separately.

## ABI and source basis

Pinned `InteropDLL/DebugApiWrapper.cpp` exports:

```cpp
AddressInfo __stdcall GetAbsoluteAddress(AddressInfo relAddress);
uint32_t __stdcall GetMemorySize(MemoryType type);
uint8_t __stdcall GetMemoryValue(MemoryType type, uint32_t address);
uint32_t __stdcall GetProgramCounter(CpuType cpuType, bool getInstPc);
```

Managed declarations use `StdCall`, a by-value `AddressInfo` parameter and
return, 32-bit signed address and enum fields, `uint32` sizes/addresses, and a
byte return for memory reads. `AddressInfo` is sequential and 8 bytes:
`int32 Address` at offset 0, `int32 MemoryType` at offset 4. Pinned enum values:
`PceMemory=10`, `PcePrgRom=58`, `PceWorkRam=59`, `None=92`.

`PceConsole::GetAbsoluteAddress` accepts only `PceMemory` and delegates to
`PceMemoryManager::GetAbsoluteAddress`. That routine reads the active MPR slot,
bank memory type, and mapped buffer pointer to return the actual backing domain
and offset. It performs no memory write or state update. The existing memory
read API accesses typed-domain backing buffers. No native-core changes or new
exports were required.

For the pinned synthetic PCE fixture:

- Guest marker `$2000` must resolve to `PceWorkRam`, offset `0`; the marker byte
  is read from that typed domain at offset `0`.
- Current PC `$E134` (`main_idle`) must resolve to `PcePrgRom`, offset `$0134`.
  The expected offset follows the fixture ROM layout and the pinned PCE mapping
  logic; the translation is checked at runtime rather than inferred from PC.
- The fixture source declares `MPR1=$F8`. No runtime numeric MPR value is
  reported. The translator may return the same backing result for multiple
  mirrored banks; readiness concerns effective mapping, not numeric bank
  identity.

## Host correction and tests

The `--startup-readback` path now requires both PCE translations before it can
establish readiness. Missing/unmapped translations, wrong backing domains, or
wrong offsets leave readiness unavailable or ambiguous. Marker, PC, cold-start,
identity, and stable-stopped-state conditions from the accepted base contract
remain required. The default capture path does not require or call the optional
translation export.

Synthetic controls cover accepted marker/PC and mapping, equivalent mirrored
backing results, unsupported translation, unmapped result, incorrect marker
backing domain, incorrect marker offset, incorrect PC backing offset, invalid
ABI/export availability, identity binding, and unchanged default opt-in
behavior.

Validation:

- `dotnet build tools\MesenNativeCapture\MesenNativeCapture.csproj -c Release` — PASS, zero warnings/errors.
- `dotnet tools\MesenNativeCapture\bin\Release\net9.0\win-x64\MesenNativeCapture.dll --self-test` — PASS.
- `git diff --check` — PASS.
- Independent host review of implementation commit `591e76d8c74dec1afd93fca54b1b794cb2e82ca4` — GO, subject to the pinned-source checks listed above.

## Remaining limitations

No native binary or fixture was executed. Actual export behavior, runtime
translation values, stop-state stability, and the exact PC witness remain
unqualified operationally. The PCE source and ABI conclusions do not establish
full initialization, event completeness, timing parity, gameplay correctness,
or retained-frame endpoint identity. Packet C remains HOLD until separately
authorized operational qualification.

The host build output and host source revision must not be represented as the
native core source identity or as `b49064b…`; the native core source remains
`775651628f7c7339f22200746d80114ca6ba0deb`.

## R2 — Pre-step strict startup gate

`--startup-readback` remains observational: an unavailable or ambiguous
disposition does not change its existing capture-step behavior. The separate
`--startup-gate` option implies readback and requires pre-step eligibility
before requesting `Native.Step`.

Pre-step eligibility is computed from the marker result, source-derived PC
witness, effective PCE marker/PC translations, cold-start evidence, exact host,
core and fixture input digests, and stable stopped-state boundary identities.
It does not require a future capture digest. Until capture output exists,
`captureSha256` is omitted and the sidecar identifies itself as
`NOT_BOUND_PRESTEP`; no synthetic digest is supplied.

An ineligible strict gate writes a bounded `STARTUP_REFUSED` partial receipt
and, when readback evidence was obtained, an unbound startup sidecar. If the
read itself fails before evidence can be formed, the partial receipt records
that failure and that the sidecar was unavailable. Refusal records
`stepRequested=false` and `NOT_REQUESTED_STARTUP_GATE_REFUSED`, and returns
without calling `Native.Step`; it does not produce a completed-capture
qualification. If a capture or partial capture is written after an eligible
gate, the sidecar is then bound to the SHA-256 of the actual serialized output.

Synthetic controls exercise eligible and refused gates, including missing
marker, wrong PC, incorrect/missing mapping, unstable pause, missing cold-start
evidence, no-step refusal serialization, no fabricated digest, final digest
binding, and unchanged observational/default behavior.

**R2 host implementation:** `d694e383d4ba7a5ae811f8cfe2569b63b1f9c766`.
Independent review of that exact implementation head — GO. Native operational
qualification remains HOLD; no native execution or fixture generation was
performed.
