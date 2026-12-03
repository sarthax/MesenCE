using System.Text.Json;
using System.Text.Json.Serialization;

namespace MesenNativeCapture;

internal enum StartupRole { Nes, Pce }

internal sealed record StartupMarkerSpec(
    StartupRole Role, string Fixture, string Marker, MemoryType Domain, uint Offset,
    uint GuestAddress, uint WidthBytes, byte Expected, uint PcStart, uint PcEnd, string PcMapping,
    MemoryType? PcBackingDomain = null, int? PcBackingOffset = null);

internal sealed record StartupReadbackDocument(
    string schema, string role, string fixtureIdentity, string markerIdentity, string domain,
    uint domainOffset, uint guestAddress, uint widthBytes, byte expectedValue, byte? retrievedValue,
    string readStatus, uint memorySize, bool rangeValid, bool stoppedBefore, bool stoppedAfter,
    string startBoundaryIdentity, string endBoundaryIdentity, uint? programCounter,
    string pcWitnessStatus, string pcMapping, string sourceDeclaredMpr1Mapping,
    string runtimeMpr1Observed, string logicalAddressMappingStatus,
    string markerBackingDomain, int? markerBackingOffset, string markerMappingStatus,
    string pcBackingDomain, int? pcBackingOffset, string pcBackingStatus,
    string coldStartEvidence, string identityStatus, string preStepEligibility,
    string preStepFailureReasons, string captureBindingStatus, string captureStepDisposition,
    string readinessDisposition,
    string hostSha256, string coreSha256, string fixtureSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? captureSha256,
    string limitations);

internal static class StartupReadback
{
    // NES loop: $C04C (JMP $C04C). PCE idle: $E134 (BRA $E134).
    // Exact loop PCs intentionally exclude reset/initialization and interrupt handlers.
    internal static readonly StartupMarkerSpec Nes = new(
        StartupRole.Nes, "nes_event_fixture1", "ram:$0010=0xB1",
        MemoryType.NesInternalRam, 0x0010, 0x0010, 1, 0xB1, 0xC04C, 0xC04C,
        "pinned NES fixture label main_loop; Mesen GetProgramCounter(cpu,false) is assumed to report current instruction PC");
    internal static readonly StartupMarkerSpec Pce = new(
        StartupRole.Pce, "perf_fixture2", "ram:$2000=0xF2",
        MemoryType.PceWorkRam, 0x0000, 0x2000, 1, 0xF2, 0xE134, 0xE134,
        "pinned PCE fixture label main_idle; Mesen GetProgramCounter(cpu,false) is assumed to report current instruction PC",
        MemoryType.PcePrgRom, 0x0134);

    internal static StartupMarkerSpec ForRole(CpuType cpu) => cpu switch
    {
        CpuType.Nes => Nes,
        CpuType.Pce => Pce,
        _ => throw new ArgumentOutOfRangeException(nameof(cpu), "Startup readback supports NES and PCE only")
    };

    internal static StartupReadbackDocument Evaluate(
        StartupMarkerSpec spec, uint memorySize, byte? value, bool stoppedBefore, bool stoppedAfter,
        string startBoundaryIdentity, string endBoundaryIdentity, uint? pc, bool coldStart,
        string hostSha256, string coreSha256, string fixtureSha256,
        AddressInfo? markerTranslation = null, AddressInfo? pcTranslation = null)
    {
        bool range = memorySize > 0 && spec.Offset < memorySize &&
            spec.Offset <= uint.MaxValue - (spec.WidthBytes - 1) &&
            spec.Offset + spec.WidthBytes <= memorySize;
        string readStatus = memorySize <= 0 ? "unsupported" : !range ? "invalid-range" :
            value is null ? "missing" : value == spec.Expected ? "matched" : "mismatched";
        string pcStatus = pc is null ? "missing" :
            pc >= spec.PcStart && pc <= spec.PcEnd ? "post-marker-witness" : "pre-marker-or-invalid";
        bool stablePause = stoppedBefore && stoppedAfter &&
            !string.IsNullOrWhiteSpace(startBoundaryIdentity) &&
            string.Equals(startBoundaryIdentity, endBoundaryIdentity, StringComparison.Ordinal);
        bool inputIdentitiesValid = new[] { hostSha256, coreSha256, fixtureSha256 }
            .All(x => x.Length == 64 && x.All(Uri.IsHexDigit));
        string markerMapStatus = spec.Role == StartupRole.Pce
            ? ClassifyTranslation(markerTranslation, spec.Domain, checked((int)spec.Offset))
            : "typed-domain-direct";
        string pcMapStatus = spec.Role == StartupRole.Pce
            ? ClassifyTranslation(pcTranslation, spec.PcBackingDomain, spec.PcBackingOffset)
            : "not-required";
        var failures = new List<string>();
        if (readStatus != "matched") failures.Add("marker-" + readStatus);
        if (pcStatus != "post-marker-witness") failures.Add("pc-" + pcStatus);
        if (!stablePause) failures.Add("paused-state-unstable-or-unobserved");
        if (!coldStart) failures.Add("cold-start-not-established");
        if (!inputIdentitiesValid) failures.Add("input-identity-missing-or-invalid");
        if (spec.Role == StartupRole.Pce && markerMapStatus != "effective-backing-confirmed")
            failures.Add("marker-mapping-" + markerMapStatus);
        if (spec.Role == StartupRole.Pce && pcMapStatus != "effective-backing-confirmed")
            failures.Add("pc-mapping-" + pcMapStatus);
        string eligibility = failures.Count == 0 ? "ELIGIBLE" : "INELIGIBLE";
        return new StartupReadbackDocument(
            "mdi-startup-readback-v1", spec.Role.ToString().ToUpperInvariant(), spec.Fixture, spec.Marker,
            spec.Domain.ToString(), spec.Offset, spec.GuestAddress, spec.WidthBytes, spec.Expected, value, readStatus,
            memorySize, range, stoppedBefore, stoppedAfter, startBoundaryIdentity, endBoundaryIdentity, pc,
            pcStatus, spec.PcMapping, spec.Role == StartupRole.Pce ? "MPR1=$F8 (fixture source declaration)" : "not-applicable",
            "NOT_OBSERVED", spec.Role == StartupRole.Pce ? markerMapStatus : "NES internal RAM domain offset correspondence",
            markerTranslation?.Type.ToString() ?? "NOT_OBSERVED", markerTranslation?.Address,
            markerMapStatus, pcTranslation?.Type.ToString() ?? "NOT_OBSERVED", pcTranslation?.Address, pcMapStatus,
            coldStart ? "host-created emulator instance; initialized and loaded fixture before first resume" : "not-established",
            inputIdentitiesValid ? "valid-input-sha256-identities" : "missing-or-invalid-input-sha256-identity",
            eligibility, string.Join("; ", failures), "NOT_BOUND_PRESTEP", "NOT_REQUESTED_YET",
            "NOT_FINALIZED_NO_CAPTURE", hostSha256, coreSha256, fixtureSha256, null,
            "Marker equality alone is not readiness. Limited readiness does not establish complete initialization, event completeness, timing parity, gameplay correctness, retained-frame identity, or runtime PCE MPR mapping.");
    }

    internal static bool ShouldRequestStep(bool strictStartupGate, StartupReadbackDocument? evidence) =>
        !strictStartupGate || evidence?.preStepEligibility == "ELIGIBLE";

    internal static byte[] Serialize(StartupReadbackDocument value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { WriteIndented = true });

    internal static StartupReadbackDocument BindCapture(
        StartupReadbackDocument value, string captureSha256, string captureStepDisposition = "CAPTURE_OUTPUT_BOUND")
    {
        bool identitiesValid = new[] { value.hostSha256, value.coreSha256, value.fixtureSha256, captureSha256 }
            .All(x => x.Length == 64 && x.All(Uri.IsHexDigit));
        string disposition = value.preStepEligibility == "ELIGIBLE" && identitiesValid
            ? "established-limited" :
            value.readStatus is "unsupported" or "invalid-range" or "missing" ? "unavailable" : "ambiguous";
        return value with
        {
            captureSha256 = captureSha256,
            identityStatus = identitiesValid ? "valid-sha256-identities" : "missing-or-invalid-sha256-identity",
            captureBindingStatus = identitiesValid ? "CAPTURE_SHA256_BOUND" : "CAPTURE_SHA256_INVALID",
            captureStepDisposition = captureStepDisposition,
            readinessDisposition = disposition
        };
    }

    internal static StartupReadbackDocument RefuseBeforeStep(StartupReadbackDocument value) =>
        value with
        {
            captureBindingStatus = "NOT_CAPTURED_STARTUP_GATE_REFUSED",
            captureStepDisposition = "NOT_REQUESTED_STARTUP_GATE_REFUSED",
            readinessDisposition = value.readStatus is "unsupported" or "invalid-range" or "missing"
                ? "unavailable" : "ambiguous"
        };

    internal static string ClassifyTranslation(AddressInfo? translation, MemoryType? expectedDomain, int? expectedOffset)
    {
        if (translation is null) return "unsupported-translation";
        if (expectedDomain is null || expectedOffset is null) return "unsupported-expectation";
        if (translation.Value.Type == MemoryType.None || translation.Value.Address < 0) return "unmapped";
        if (translation.Value.Type != expectedDomain.Value) return "wrong-backing-domain";
        if (translation.Value.Address != expectedOffset.Value) return "wrong-backing-offset";
        return "effective-backing-confirmed";
    }
}
