using System.Runtime.InteropServices;
using System.Reflection;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;

namespace MesenNativeCapture;

internal static class Program
{
    private const string SourceCommit = "775651628f7c7339f22200746d80114ca6ba0deb";
    private const int SpecificScanlineStep = 7; // StepType::SpecificScanline: stop at cycle 0 of the given scanline
    private const int MaximumStopScanline = 311;
    private const int PceConservativeLastScanline = 261;   // 262-line VCE frame, lines 0..261
    private const uint PceClockPerScanline = 1365;         // master-clock units (PceConstants::ClockPerScanline)
    private const uint PceMaxEndHClock = 12;               // one slowest CPU cycle in master clocks; observed stop is HClock 0
    private const int PpuFrameStep = 6; // Core/Debugger/DebugTypes.h: StepType::PpuFrame
    private const int MaximumFrames = 1;
    private static readonly TimeSpan BreakTimeout = TimeSpan.FromSeconds(30);
    private const long MaximumOutputBytes = 16 * 1024 * 1024;
    private const uint ReadWriteValidFlag = (uint)EventFlags.ReadWriteOp;
    private const uint TargetValidFlag = (uint)EventFlags.WithTargetMemory;
    private static IntPtr _core;
    private static bool _emulatorInitialized;
    private static IntPtr _listener;
    private static Native.NotificationCallback? _notificationCallback;
    private static NotificationInbox? _inbox;
    private static Dictionary<string, NativeDependencyIdentity> _nativeDependencyIdentities = [];
    private static string? _capturePath;
    private static string _captureStatus = "NOT_STARTED";
    private static string? _captureError;
    private static int _captureExitCode;
    private static readonly List<string> CleanupErrors = [];
    private static readonly string[] NativeWindowsDependencies =
    [
        "KERNEL32.dll", "WS2_32.dll", "DSOUND.dll", "dxgi.dll", "DINPUT8.dll",
        "XINPUT9_1_0.dll", "d3d11.dll", "D3DCOMPILER_47.dll", "WINMM.dll",
        "USER32.dll", "ole32.dll", "OLEAUT32.dll"
    ];

    private static int Main(string[] args)
    {
        int exitCode = 0;
        bool captureRequested = TryParseCaptureArgs(args, out string? stopScanlineText, out string? startScanlineText, out bool eventAccounting, out bool startupReadback, out bool strictStartupGate);
        if (captureRequested) _capturePath = Path.GetFullPath(args[6]);
        try
        {
            if (args.Length == 1 && args[0] == "--self-test") exitCode = SelfTest();
            else if (args.Length == 3 && args[0] == "--validate-core") exitCode = ValidateCore(args[1], args[2]);
            else if (captureRequested) exitCode = Capture(args[1], args[2], args[3], args[4], args[5], args[6],
                stopScanlineText is not null ? ParseStopScanline(stopScanlineText) : null, eventAccounting, startupReadback, strictStartupGate,
                startScanlineText is not null ? ParseStartScanline(startScanlineText) : null);
            else
            {
                Console.Error.WriteLine("Usage: MesenNativeCapture --self-test");
                Console.Error.WriteLine("   or: MesenNativeCapture --validate-core <core.dll> <core-sha256>");
                Console.Error.WriteLine("   or: MesenNativeCapture --capture <core.dll> <core-sha256> <NES|PCE> <fixture> <fixture-sha256> <output.json> [--stop-scanline <n>] [--event-accounting]");
                Console.Error.WriteLine("       append --start-scanline <s> (requires --stop-scanline) to position at scanline s before the observation window");
                Console.Error.WriteLine("       append --startup-readback to write an opt-in .startup-readback.json sidecar");
                Console.Error.WriteLine("       append --startup-gate to refuse stepping unless startup evidence is eligible");
                exitCode = 2;
            }
        }
        catch (Exception ex)
        {
            _captureStatus = "ERROR";
            _captureError = ex.GetType().Name + ": " + ex.Message;
            _captureExitCode = 1;
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            exitCode = 1;
        }
        finally
        {
            Cleanup();
        }
        if (captureRequested && _capturePath is not null)
        {
            if (CleanupErrors.Count > 0 && exitCode == 0) exitCode = 4;
            try
            {
                var receipt = new HostRunReceipt
                {
                    capturePath = _capturePath,
                    captureSha256 = File.Exists(_capturePath) ? Hash(File.ReadAllBytes(_capturePath)) : "NOT_PUBLISHED",
                    partialCaptureSha256 = File.Exists(_capturePath + ".partial.json") ? Hash(File.ReadAllBytes(_capturePath + ".partial.json")) : "NOT_PUBLISHED",
                    captureStatus = _captureStatus,
                    captureError = _captureError,
                    hostReturnCode = exitCode,
                    cleanupOutcome = CleanupErrors.Count == 0 ? "PASS" : "FAILED",
                    cleanupErrors = [.. CleanupErrors],
                    operatingSystem = RuntimeInformation.OSDescription,
                    runtime = RuntimeInformation.FrameworkDescription,
                    hostAssemblySha256 = Hash(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location)),
                    depsJsonSha256 = HashOptional(Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".deps.json")),
                    runtimeConfigSha256 = HashOptional(Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".runtimeconfig.json")),
                    appHostSha256 = HashOptional(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!, "MesenNativeCapture.exe")),
                    nativeDependencies = _nativeDependencyIdentities
                };
                WriteAtomic(_capturePath + ".host-run.json", JsonBytes(receipt));
            }
            catch (Exception ex)
            {
                CleanupErrors.Add("run-receipt: " + ex.Message);
                exitCode = exitCode == 0 ? 4 : exitCode;
                Console.Error.WriteLine("Failed to publish host-run receipt: " + ex.Message);
            }
        }
        if (CleanupErrors.Count > 0 && exitCode == 0) exitCode = 4;
        return exitCode;
    }

    private static void Cleanup()
    {
        if (_listener != IntPtr.Zero)
        {
            try { Native.UnregisterNotificationCallback(_listener); }
            catch (Exception ex) { CleanupErrors.Add("unregister-listener: " + ex.Message); }
            _listener = IntPtr.Zero;
        }
        _inbox?.Dispose();
        _inbox = null;
        if (_emulatorInitialized)
        {
            try { Native.ReleaseDebugger(); }
            catch (Exception ex) { CleanupErrors.Add("release-debugger: " + ex.Message); }
            try { Native.Stop(); }
            catch (Exception ex) { CleanupErrors.Add("stop: " + ex.Message); }
            try { Native.Release(); }
            catch (Exception ex) { CleanupErrors.Add("release: " + ex.Message); }
            _emulatorInitialized = false;
        }
        if (_core != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_core); }
            catch (Exception ex) { CleanupErrors.Add("free-core: " + ex.Message); }
            _core = IntPtr.Zero;
        }
    }

    private static string HashOptional(string path) => File.Exists(path) ? Hash(File.ReadAllBytes(path)) : "UNAVAILABLE";

    private static Dictionary<string, NativeDependencyIdentity> GetLoadedNativeDependencyIdentities()
    {
        using Process process = Process.GetCurrentProcess();
        ProcessModule[] modules = process.Modules.Cast<ProcessModule>().ToArray();
        var identities = new Dictionary<string, NativeDependencyIdentity>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in NativeWindowsDependencies)
        {
            ProcessModule? module = modules.FirstOrDefault(m => string.Equals(m.ModuleName, name, StringComparison.OrdinalIgnoreCase));
            if (module is null || !File.Exists(module.FileName))
                throw new FileNotFoundException($"Expected loaded native dependency was not observable: {name}");
            identities.Add(name, new NativeDependencyIdentity(Path.GetFullPath(module.FileName), Hash(File.ReadAllBytes(module.FileName))));
        }
        return identities;
    }

    private static int SelfTest()
    {
        AbiLayout.Verify();
        Rejects(() => VerifyHash("00", new string('0', 64)), "incorrect core identity");
        Rejects(() => VerifyHash(Hash("fixture"u8), new string('0', 64)), "wrong fixture identity");
        Rejects(() => ParseCpu("PCE+NES"), "invalid CPU selection");
        Rejects(() => ValidateBounds(0), "empty execution bound");
        Rejects(() => ValidateBounds(121), "excessive execution bound");
        Rejects(() => ValidateEventCopy(5, 4, 8), "incomplete event copy");
        Rejects(() => ValidateProfilerCount(100_001), "profiler count over native capacity");
        var countReceipt = new CaptureDocument();
        Rejects(() => ValidateAndRecordEventCopy(countReceipt, 9, 4, 8), "incomplete event copy receipt");
        if (countReceipt.filteredEventCount != 9 || countReceipt.copiedEventCount != 4 || countReceipt.eventCapacity != 8)
            throw new InvalidOperationException("Incomplete event counts were not preserved before rejection");
        Rejects(() => ValidateAndRecordProfilerCount(countReceipt, 100_001), "profiler cap receipt");
        if (countReceipt.profilerCount != 100_001)
            throw new InvalidOperationException("Profiler count was not preserved before rejection");
        WindowSelfTest();
        PceCpuAbiSelfTest();
        PceWindowSelfTest();
        PositioningSelfTest();
        EventAccountingSelfTest();
        EventFrameIdentitySelfTest();
        StartupReadbackSelfTest();
        Rejects(() => ValidateBoundary(
            new Boundary(1, 2, 3, 3, 4, 5, true, 6, 7, 8, 9, 10, true),
            new Boundary(1, 2, 3, 3, 4, 5, true, 6, 7, 8, 9, 11, true)), "unstable held boundary");
        Rejects(() => RequireStopNotice(null, BreakSource.PpuStep, true), "stale stopped boolean without completion notification");
        Rejects(() => RequireStopNotice(new BreakNotice(BreakSource.CpuStep), BreakSource.PpuStep, true), "wrong stop reason");
        RequireStopNotice(new BreakNotice(BreakSource.PpuStep), BreakSource.PpuStep, true);
        Rejects(() => EnsureExports(name => name != "GetProfilerData"), "missing native export");
        EnsureExports(name => name != "GetAbsoluteAddress");
        Rejects(() => EnsureExports(name => name != "GetAbsoluteAddress", includeStartupReadback: true),
            "missing optional address-translation export");
        Rejects(() => AbiLayout.CheckSize<ProfiledFunction>(55), "managed/native layout mismatch");
        VerifyDmaJsonRoundTrip();
        VerifyPartialOutputMetadata();
        Rejects(() => EnsureExports(
            name => name != "GetDebugEventRecordAbi"),
            "legacy core missing event-record ABI capability");
        Rejects(() => EnsureExports(
            name => name != "GetDebugEventsV2"),
            "legacy core missing versioned event retrieval");
        string temp = Path.Combine(Path.GetTempPath(), "mesence-selftest-" + Guid.NewGuid().ToString("N"), "out.json");
        WriteAtomic(temp, "{}"u8.ToArray());
        if (File.ReadAllText(temp) != "{}") throw new InvalidOperationException("Atomic output publication content mismatch");
        Rejects(() => WriteAtomic(temp, "overwrite"u8.ToArray()), "refuse output overwrite");
        string sidecarProbe = Path.Combine(Path.GetDirectoryName(temp)!, "sidecar-probe.json");
        WriteAtomic(sidecarProbe + ".startup-readback.json", "{}"u8.ToArray());
        EnsureFreshOutputPath(sidecarProbe, startupSidecarRequested: false);
        Rejects(() => EnsureFreshOutputPath(sidecarProbe, startupSidecarRequested: true),
            "refuse existing sidecar only when readback is requested");
        Directory.Delete(Path.GetDirectoryName(temp)!, true);
        if (JsonBytes(new { data = new string('x', (int)MaximumOutputBytes) }).Length <= MaximumOutputBytes)
            throw new InvalidOperationException("Output quota negative fixture did not exceed the cap");
        Console.WriteLine("SELF_TEST_PASS: ABI layouts, capture-start positioning gates, pre-step startup gate/refusal, startup marker qualification and digest binding, identity rejection, lifecycle stop reasons, DMA JSON round-trip, partial metadata/output cap, CPU/bounds, export absence, incomplete copy, profiler capacity, atomic publication and overwrite refusal");
        return 0;
    }

    private static int ValidateCore(string corePath, string expectedHash)
    {
        AbiLayout.Verify();
        string path = Path.GetFullPath(corePath);
        if (!File.Exists(path)) throw new FileNotFoundException("Native core missing", path);
        VerifyPeX64(path);
        string actual = Hash(File.ReadAllBytes(path));
        VerifyHash(actual, expectedHash);
        _core = NativeLibrary.Load(path);
        _nativeDependencyIdentities = GetLoadedNativeDependencyIdentities();
        EnsureExports(name => NativeLibrary.TryGetExport(_core, name, out _));
        int abiStatus = Native.GetDebugEventRecordAbi(
            out uint abiVersion, out uint nativeRecordSize);
        ValidateEventRecordAbi(
            abiStatus, abiVersion, nativeRecordSize,
            Marshal.SizeOf<DebugEventInfo>());

        // These rejected requests must return before touching the emulator or
        // decoding an event buffer. No ROM or debugger is initialized here.
        uint rejectedCount = 1;
        int versionRefusal = Native.GetDebugEventsV2(
            CpuType.Nes, IntPtr.Zero, ref rejectedCount, 1, 80);
        int sizeRefusal = Native.GetDebugEventsV2(
            CpuType.Nes, IntPtr.Zero, ref rejectedCount,
            AbiLayout.EventRecordAbiVersion, 80);
        if (versionRefusal != 1 || sizeRefusal != 2 || rejectedCount != 1)
            throw new InvalidDataException(
                "Native versioned event retrieval did not fail closed before buffer access");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            result = "CORE_IDENTITY_EXPORT_ABI_CHECK_PASS",
            repository = "https://github.com/sarthax/MesenCE",
            sourceCommit = SourceCommit,
            architecture = "AMD64",
            coreSha256 = actual,
            nativeDependencies = _nativeDependencyIdentities,
            abi = new
            {
                debugEventInfo = Marshal.SizeOf<DebugEventInfo>(),
                legacyDebugEventInfo = Marshal.SizeOf<LegacyDebugEventInfo>(),
                nativeEventRecordVersion = abiVersion,
                nativeEventRecordSize = nativeRecordSize,
                incompatibleVersionRefusal = versionRefusal,
                incompatibleRecordSizeRefusal = sizeRefusal,
                profiledFunction = Marshal.SizeOf<ProfiledFunction>(),
                nesEventViewerConfig = Marshal.SizeOf<NesEventViewerConfig>(),
                pceEventViewerConfig = Marshal.SizeOf<PceEventViewerConfig>(),
                profilerNativeCapacity = AbiLayout.ProfilerCapacity
            },
            emulatorExecution = "NOT_RUN"
        }, JsonOptions));
        return 0;
    }

    private static int Capture(string corePath, string expectedCoreHash, string cpuName, string fixturePath, string expectedFixtureHash, string outputPath, int? stopScanline = null, bool eventAccounting = false, bool startupReadback = false, bool strictStartupGate = false, int? startScanline = null)
    {
        AbiLayout.Verify();
        CpuType cpu = ParseCpu(cpuName);
        ValidateBounds(1);
        if (startScanline is not null)
        {
            // Positioning is only meaningful as the prefix of a bounded observation window; refuse before any staging.
            if (stopScanline is null) throw new ArgumentException("--start-scanline requires --stop-scanline");
            ValidateStopScanlineRequest(startScanline.Value);
        }
        if (stopScanline is not null)
        {
            ValidateStopScanlineRequest(stopScanline.Value);
            if (cpu != CpuType.Nes && cpu != CpuType.Pce) throw new ArgumentException("--stop-scanline capture window is qualified for NES and PCE only");
        }
        string core = Path.GetFullPath(corePath);
        string fixture = Path.GetFullPath(fixturePath);
        string output = Path.GetFullPath(outputPath);
        if (!File.Exists(core)) throw new FileNotFoundException("Native core missing", core);
        if (!File.Exists(fixture)) throw new FileNotFoundException("Authorized original fixture missing", fixture);
        VerifyPeX64(core);
        VerifyHash(Hash(File.ReadAllBytes(core)), expectedCoreHash);
        VerifyHash(Hash(File.ReadAllBytes(fixture)), expectedFixtureHash);
        EnsureFreshOutputPath(output, startupReadback || strictStartupGate);

        string staged = output + ".inputs";
        if (Directory.Exists(staged)) throw new IOException("Staged input directory already exists; use a fresh attempt destination");
        string home = output + ".home";
        if (Directory.Exists(home)) throw new IOException("Attempt home directory already exists; use a fresh attempt destination");
        Directory.CreateDirectory(staged);
        Directory.CreateDirectory(home);
        string stagedCore = Path.Combine(staged, "MesenCore.dll");
        string stagedFixture = Path.Combine(staged, Path.GetFileName(fixture));
        File.Copy(core, stagedCore, false);
        File.Copy(fixture, stagedFixture, false);
        File.SetAttributes(stagedCore, File.GetAttributes(stagedCore) | FileAttributes.ReadOnly);
        File.SetAttributes(stagedFixture, File.GetAttributes(stagedFixture) | FileAttributes.ReadOnly);
        string stagedCoreHash = Hash(File.ReadAllBytes(stagedCore));
        string stagedFixtureHash = Hash(File.ReadAllBytes(stagedFixture));
        VerifyHash(stagedCoreHash, expectedCoreHash);
        VerifyHash(stagedFixtureHash, expectedFixtureHash);
        _core = NativeLibrary.Load(stagedCore);
        _nativeDependencyIdentities = GetLoadedNativeDependencyIdentities();
        EnsureExports(name => NativeLibrary.TryGetExport(_core, name, out _), startupReadback || strictStartupGate);
        NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (_, _, _) => _core);

        var partial = new CaptureDocument
        {
            status = "PARTIAL",
            sourceCommit = SourceCommit,
            coreSha256 = expectedCoreHash.ToUpperInvariant(),
            fixtureSha256 = expectedFixtureHash.ToUpperInvariant(),
            cpu = cpu.ToString(),
            frameLimit = 1,
            eventFrameIdentityCounter = cpu switch
            {
                CpuType.Nes => "nes_ppu_frame_count",
                CpuType.Pce => "pce_vdc_frame_count",
                _ => throw new InvalidDataException("Unsupported event frame identity counter domain")
            },
            producerSha256 = Hash(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location)),
            depsJsonSha256 = HashOptional(Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".deps.json")),
            runtimeConfigSha256 = HashOptional(Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".runtimeconfig.json")),
            appHostSha256 = HashOptional(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!, "MesenNativeCapture.exe")),
            nativeDependencies = _nativeDependencyIdentities,
            requestedCoreSha256 = expectedCoreHash.ToUpperInvariant(),
            stagedCoreSha256 = stagedCoreHash,
            requestedFixtureSha256 = expectedFixtureHash.ToUpperInvariant(),
            stagedFixtureSha256 = stagedFixtureHash,
            stagedCorePath = stagedCore,
            stagedFixturePath = stagedFixture,
            startupCoverage = "NOT_OBSERVED_BEFORE_DEBUGGER_INITIALIZATION",
            eventFilter = cpu == CpuType.Nes
                ? "NES: all 22 categories visible; ShowPreviousFrameEvents=false; ShowNtscBorders=false"
                : "PCE: all 30 categories visible; SuperGrafxFilter=Both; ShowPreviousFrameEvents=false",
            stagingLimitations = "Core and fixture are copied to a unique attempt directory, marked read-only, and hashed before/after. A privileged or concurrent external writer can still alter staged inputs; hashes detect only changes observed at the checks.",
            observationAtomicity = "CPU state, PPU state, and timing observations are sequential; no atomic multi-device snapshot is claimed.",
            rows = [],
            profiler = []
        };

        StartupReadbackDocument? startupEvidence = null;
        try
        {
            Native.InitializeEmu(home, IntPtr.Zero, IntPtr.Zero, false, true, true, true);
            _emulatorInitialized = true;
            Native.InitDll();
            VerifyEventRecordAbi(partial);
            NotificationInbox inbox = new();
            _inbox = inbox;
            _notificationCallback = inbox.Callback;
            _listener = Native.RegisterNotificationCallback(_notificationCallback);
            if (_listener == IntPtr.Zero) throw new InvalidOperationException("Native notification listener registration failed");
            if (!Native.LoadRom(stagedFixture, IntPtr.Zero)) throw new InvalidDataException("MesenCE LoadRom rejected the staged fixture");
            Native.InitializeDebugger();
            ConfigureEvents(cpu);
            BreakNotice? startupNotice = inbox.Wait(TimeSpan.FromMilliseconds(250));
            if (startupNotice is null)
            {
                inbox.Clear();
                Native.Pause();
                startupNotice = inbox.Wait(BreakTimeout);
            }
            RequireStopNotice(startupNotice, BreakSource.Pause, Native.IsExecutionStopped());

            partial.startStopReason = startupNotice!.Source.ToString();
            partial.start = ObserveBoundary(cpu);
            if (startupReadback)
            {
                StartupMarkerSpec spec = StartupReadback.ForRole(cpu);
                bool stoppedBefore = Native.IsExecutionStopped();
                Boundary beforeRead = ObserveBoundary(cpu);
                uint memorySize = Native.GetMemorySize(spec.Domain);
                byte? marker = memorySize > 0 && spec.Offset < memorySize
                    ? Native.GetMemoryValue(spec.Domain, spec.Offset) : null;
                uint pc = Native.GetProgramCounter(cpu, false);
                AddressInfo? markerTranslation = null;
                AddressInfo? pcTranslation = null;
                if (cpu == CpuType.Pce)
                {
                    markerTranslation = Native.GetAbsoluteAddress(new AddressInfo
                    {
                        Address = checked((int)spec.GuestAddress), Type = MemoryType.PceMemory
                    });
                    pcTranslation = Native.GetAbsoluteAddress(new AddressInfo
                    {
                        Address = checked((int)pc), Type = MemoryType.PceMemory
                    });
                }
                bool stoppedAfter = Native.IsExecutionStopped();
                Boundary afterRead = ObserveBoundary(cpu);
                startupEvidence = StartupReadback.Evaluate(spec, memorySize, marker, stoppedBefore, stoppedAfter,
                    BoundaryIdentity(beforeRead), BoundaryIdentity(afterRead), pc, coldStart: true,
                    Hash(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location)), expectedCoreHash.ToUpperInvariant(),
                    expectedFixtureHash.ToUpperInvariant(), markerTranslation, pcTranslation);
            }
            if (strictStartupGate)
            {
                partial.startupGateRequested = true;
                partial.startupGateDisposition = startupEvidence?.preStepEligibility ?? "MISSING_READBACK";
                partial.startupGateFailureReasons = startupEvidence?.preStepFailureReasons ?? "startup-readback-missing";
            }
            if (!StartupReadback.ShouldRequestStep(strictStartupGate, startupEvidence))
            {
                MarkStartupRefusal(partial, startupEvidence);
                _captureStatus = partial.status;
                _captureExitCode = 5;
                if (startupEvidence is not null)
                {
                    startupEvidence = StartupReadback.RefuseBeforeStep(startupEvidence);
                    try
                    {
                        WriteAtomic(output + ".startup-readback.json", StartupReadback.Serialize(startupEvidence));
                        partial.startupReadbackSidecarStatus = "PUBLISHED";
                    }
                    catch (Exception sidecarError)
                    {
                        partial.error = "Startup refusal sidecar publication failed: " + sidecarError.Message;
                        partial.startupReadbackSidecarStatus = "FAILED";
                    }
                }
                else partial.startupReadbackSidecarStatus = "NOT_AVAILABLE_READBACK_FAILED";
                try
                {
                    WriteAtomic(output + ".partial.json", BuildPartialEvidence(partial));
                }
                catch (Exception refusalError)
                {
                    _captureError = "Startup refusal evidence publication failed: " + refusalError.Message;
                    Console.Error.WriteLine(_captureError);
                }
                Console.Error.WriteLine($"startup-refused eligibility={partial.startupGateDisposition} output={output}.partial.json");
                return _captureExitCode;
            }
            if (startScanline is not null)
            {
                // Positioning precedes the observation interval. It is a separate step with its own plan and end gates;
                // partial.start becomes the positioned boundary only after the positioning end gate passes. The debugger
                // event list is NOT cleared: rows created during positioning since the last StartFrame clear stay retained
                // and are pre-interval by raster position, which the receipt boundaries let a consumer classify.
                var positioning = new PositioningEvidence
                {
                    requestedStartScanline = startScanline.Value,
                    requestedStopScanline = stopScanline!.Value,
                    counterTransitionScanline = CounterTransitionScanline(cpu),
                    startupBoundary = partial.start
                };
                partial.positioning = positioning;
                partial.startupBoundary = partial.start;
                string? positioningPlanFailure = CheckPositioningPlan(partial.start, startScanline.Value, stopScanline.Value, cpu);
                if (positioningPlanFailure is not null)
                {
                    positioning.outcome = "POSITIONING_REFUSED";
                    positioning.failureReason = positioningPlanFailure;
                    throw new InvalidOperationException("Positioning refused before stepping: " + positioningPlanFailure);
                }
                inbox.Clear();
                positioning.steps.Add(new WindowStep { stepType = "SpecificScanline", stepTypeCode = SpecificScanlineStep, count = startScanline.Value });
                positioning.stepRequested = true;
                Native.Step(cpu, checked((uint)startScanline.Value), SpecificScanlineStep);
                BreakNotice? positioned = inbox.Wait(BreakTimeout);
                positioning.steps[^1].completionReason = positioned?.Source.ToString() ?? "TIMEOUT";
                RequireStopNotice(positioned, BreakSource.PpuStep, Native.IsExecutionStopped());
                positioning.observedBoundary = ObserveBoundary(cpu);
                string? positioningEndFailure = CheckPositioningEnd(partial.start, positioning.observedBoundary, startScanline.Value, cpu);
                if (positioningEndFailure is not null)
                {
                    positioning.outcome = "POSITIONING_FAILURE";
                    positioning.failureReason = positioningEndFailure;
                    throw new InvalidOperationException("Positioning end gate failed: " + positioningEndFailure);
                }
                positioning.frameIdentityDelta = unchecked(positioning.observedBoundary.frameIdentity - partial.start!.frameIdentity);
                positioning.crossedRasterWrap = CrossedRasterWrap(partial.start, positioning.observedBoundary);
                positioning.outcome = "POSITIONED";
                partial.start = positioning.observedBoundary;
            }
            Native.ResetProfiler(cpu);
            inbox.Clear();
            CaptureWindowEvidence? window = null;
            if (stopScanline is not null)
            {
                window = new CaptureWindowEvidence { targetScanline = stopScanline.Value };
                partial.captureWindow = window;
                string? planFailure = CheckWindowPlan(partial.start, stopScanline.Value, cpu);
                if (planFailure is not null)
                {
                    window.outcome = "BOUNDARY_FAILURE";
                    window.failureReason = planFailure;
                    throw new InvalidOperationException("Capture window refused before stepping: " + planFailure);
                }
            }
            partial.stepRequested = true;
            if (window is null)
            {
                Native.Step(cpu, 1, PpuFrameStep);
            }
            else
            {
                window.steps.Add(new WindowStep { stepType = "SpecificScanline", stepTypeCode = SpecificScanlineStep, count = stopScanline!.Value });
                Native.Step(cpu, checked((uint)stopScanline.Value), SpecificScanlineStep);
            }
            BreakNotice? completion = inbox.Wait(BreakTimeout);
            partial.completionReason = completion?.Source.ToString() ?? "TIMEOUT";
            if (window is not null) window.steps[^1].completionReason = partial.completionReason;
            RequireStopNotice(completion, BreakSource.PpuStep, Native.IsExecutionStopped());
            partial.stepCompleted = true;

            partial.end = ObserveBoundary(cpu);
            uint snapshotLines = Native.TakeEventSnapshot(cpu, false);
            partial.snapshotScanlineCount = snapshotLines;
            uint reported = Native.GetDebugEventCount(cpu);
            partial.filteredEventCount = reported;
            uint eventCapacity = Math.Min(reported, (uint)AbiLayout.MaxEventCapacity);
            partial.eventCapacity = eventCapacity;
            int recordSize = Marshal.SizeOf<DebugEventInfo>();
            // Event accounting (opt-in): one extra sentinel record is allocated and pre-filled so the copy
            // can be shown to stay inside what it reported; it is not evidence of guest-activity coverage.
            uint sentinelRecords = eventAccounting ? 1u : 0u;
            uint allocationRecords = eventCapacity + sentinelRecords;
            IntPtr eventMemory = Marshal.AllocHGlobal(Math.Max(1, checked((int)allocationRecords * recordSize)));
            uint copied = eventAccounting ? allocationRecords : eventCapacity;
            uint maxRequested = copied;
            uint recheck = reported;
            try
            {
                if (eventAccounting)
                {
                    byte[] fill = new byte[checked((int)allocationRecords * recordSize)];
                    Array.Fill(fill, SentinelPattern);
                    Marshal.Copy(fill, 0, eventMemory, fill.Length);
                    recheck = Native.GetDebugEventCount(cpu);
                    RequireEventCopyStatus(Native.GetDebugEventsV2(
                        cpu, eventMemory, ref copied, AbiLayout.EventRecordAbiVersion,
                        checked((uint)recordSize)));
                    partial.copiedEventCount = copied;
                }
                else
                {
                    if (eventCapacity > 0)
                        RequireEventCopyStatus(Native.GetDebugEventsV2(
                            cpu, eventMemory, ref copied, AbiLayout.EventRecordAbiVersion,
                            checked((uint)recordSize)));
                    ValidateAndRecordEventCopy(partial, reported, copied, eventCapacity);
                }
                uint rowsToRead = Math.Min(copied, eventCapacity);
                for (uint i = 0; i < rowsToRead; i++)
                    partial.rows.Add(SerializeEvent(
                        Marshal.PtrToStructure<DebugEventInfo>(eventMemory + checked((int)i * recordSize)),
                        cpu));
                if (eventAccounting)
                {
                    int tailStart = checked((int)Math.Min(copied, allocationRecords) * recordSize);
                    byte[] tail = new byte[checked((int)allocationRecords * recordSize) - tailStart];
                    if (tail.Length > 0) Marshal.Copy(eventMemory + tailStart, tail, 0, tail.Length);
                    partial.eventAccounting = BuildEventAccounting(cpu, reported, recheck, (uint)AbiLayout.MaxEventCapacity,
                        allocationRecords, sentinelRecords, maxRequested, copied, tail, partial.rows);
                    if (!partial.eventAccounting.consistent)
                        throw new InvalidDataException("Event accounting inconsistent: " + string.Join("; ", partial.eventAccounting.inconsistencies));
                }
            }
            finally { Marshal.FreeHGlobal(eventMemory); }

            IntPtr profilerMemory = Marshal.AllocHGlobal(checked(AbiLayout.ProfilerCapacity * Marshal.SizeOf<ProfiledFunction>()));
            uint functionCount = 0;
            try
            {
                Native.GetProfilerData(cpu, profilerMemory, ref functionCount);
                ValidateAndRecordProfilerCount(partial, functionCount);
                for (uint i = 0; i < functionCount; i++)
                    partial.profiler.Add(SerializeProfile(Marshal.PtrToStructure<ProfiledFunction>(profilerMemory + checked((int)i * Marshal.SizeOf<ProfiledFunction>()))));
            }
            finally { Marshal.FreeHGlobal(profilerMemory); }

            partial.after = ObserveBoundary(cpu);
            partial.status = reported > eventCapacity || copied != reported || functionCount == AbiLayout.ProfilerCapacity
                ? "PARTIAL_OR_CAP_REACHED"
                : "CAPTURED_UNQUALIFIED";
            partial.boundaryStable = partial.end is not null && partial.end.Equals(partial.after);
            partial.executionProgressed = partial.start is not null && partial.end is not null &&
                (partial.start.actualCpuCycleCount != partial.end.actualCpuCycleCount ||
                 partial.start.masterClock != partial.end.masterClock ||
                 partial.start.frameIdentity != partial.end.frameIdentity);
            partial.coverageNote = "Capture begins after debugger initialization and an observed Pause CodeBreak; pre-debugger startup coverage is unknown. One PpuFrame request is not proof of full-raster or semantic completeness.";
            if (!partial.boundaryStable) partial.status = "PARTIAL_UNSTABLE_BOUNDARY";
            else if (!partial.executionProgressed) partial.status = "PARTIAL_NO_PROGRESS";
            if (window is not null)
            {
                window.start = partial.start;
                window.end = partial.end;
                window.failureReason = CheckWindowEnd(partial.start, partial.end, window.targetScanline, cpu);
                window.outcome = ClassifyWindow(window.failureReason, copied);
                partial.coverageNote = WindowCoverageNote(cpu, partial.positioning is not null);
                if (window.failureReason is not null && partial.status == "CAPTURED_UNQUALIFIED") partial.status = "BOUNDARY_FAILURE";
            }

            VerifyHash(Hash(File.ReadAllBytes(stagedCore)), expectedCoreHash);
            VerifyHash(Hash(File.ReadAllBytes(stagedFixture)), expectedFixtureHash);
            partial.stagedInputsStable = true;
            byte[] json = BuildPartialEvidence(partial);
            bool partialOnly = partial.status == "PARTIAL_OUTPUT_CAP";
            WriteAtomic(partialOnly ? output + ".partial.json" : output, json);
            if (startupEvidence is not null)
                WriteAtomic(output + ".startup-readback.json",
                    StartupReadback.Serialize(StartupReadback.BindCapture(startupEvidence, Hash(json),
                        partialOnly ? "PARTIAL_CAPTURE_OUTPUT_BOUND_AFTER_STEP" : "CAPTURE_OUTPUT_BOUND_AFTER_STEP")));
            _captureStatus = partial.status;
            _captureExitCode = partial.status == "CAPTURED_UNQUALIFIED" ? 0 : 3;
            Console.Error.WriteLine($"status={partial.status} events={copied}/{reported} profiler={functionCount}/{AbiLayout.ProfilerCapacity} output={output}");
            return _captureExitCode;
        }
        catch (Exception ex)
        {
            if (strictStartupGate && !partial.stepRequested &&
                startupEvidence?.preStepEligibility != "ELIGIBLE")
            {
                MarkStartupRefusal(partial, startupEvidence,
                    "startup-readback-failed-before-step: " + ex.GetType().Name + ": " + ex.Message);
                if (startupEvidence is null) partial.startupGateDisposition = "INELIGIBLE";
                _captureStatus = partial.status;
                _captureError = partial.error;
                _captureExitCode = 5;
                if (startupEvidence is not null)
                {
                    try
                    {
                        startupEvidence = StartupReadback.RefuseBeforeStep(startupEvidence);
                        WriteAtomic(output + ".startup-readback.json", StartupReadback.Serialize(startupEvidence));
                        partial.startupReadbackSidecarStatus = "PUBLISHED";
                    }
                    catch (Exception sidecarWriteError)
                    {
                        partial.startupReadbackSidecarStatus = "FAILED";
                        _captureError += "; startup sidecar write failed: " + sidecarWriteError.Message;
                    }
                }
                try
                {
                    byte[] refusal = BuildPartialEvidence(partial);
                    if (refusal.LongLength <= MaximumOutputBytes)
                        WriteAtomic(output + ".partial.json", refusal);
                }
                catch (Exception refusalWriteError)
                {
                    _captureError += "; refusal evidence write failed: " + refusalWriteError.Message;
                }
                Console.Error.WriteLine($"startup-refused eligibility={partial.startupGateDisposition}: {partial.startupGateFailureReasons}");
                return _captureExitCode;
            }
            partial.status = "PARTIAL_ERROR";
            ApplyPositioningFailure(partial, ex);
            partial.error = ex.GetType().Name + ": " + ex.Message;
            _captureStatus = partial.status;
            _captureError = partial.error;
            _captureExitCode = 3;
            try
            {
                byte[] json = BuildPartialEvidence(partial);
                if (json.LongLength <= MaximumOutputBytes)
                {
                    WriteAtomic(output + ".partial.json", json);
                    if (startupEvidence is not null)
                        WriteAtomic(output + ".startup-readback.json",
                            StartupReadback.Serialize(StartupReadback.BindCapture(startupEvidence, Hash(json),
                                partial.stepRequested ? "PARTIAL_CAPTURE_OUTPUT_BOUND_AFTER_STEP"
                                : partial.positioning?.stepRequested == true ? "PARTIAL_OUTPUT_BOUND_AFTER_POSITIONING_STEP"
                                : "PARTIAL_OUTPUT_BOUND_NO_STEP")));
                }
                _captureStatus = partial.status;
            }
            catch (Exception writeError) { _captureError += "; partial receipt write failed: " + writeError.Message; }
            Console.Error.WriteLine($"partial status={partial.status}: {partial.error}");
            return 3;
        }
    }

    private static void ConfigureEvents(CpuType cpu)
    {
        var category = new EventViewerCategoryCfg { Visible = true, Color = 0x00FFFFFF };
        if (cpu == CpuType.Nes)
        {
            var config = new NesEventViewerConfig
            {
                Categories = Enumerable.Repeat(category, 22).ToArray(),
                ShowPreviousFrameEvents = false,
                ShowNtscBorders = false
            };
            Native.SetEventViewerConfig(cpu, ref config);
        }
        else
        {
            var config = new PceEventViewerConfig
            {
                Categories = Enumerable.Repeat(category, 30).ToArray(),
                SuperGrafxFilter = PceEventViewerSgxFilter.Both,
                ShowPreviousFrameEvents = false
            };
            Native.SetPceEventViewerConfig(cpu, ref config);
        }
    }

    private static RawEvent SerializeEvent(DebugEventInfo e, CpuType cpu)
    {
        uint? frameIdentity;
        string? frameCounter;
        string? frameSampling;
        switch (e.FrameIdentityStatus)
        {
            case EventFrameIdentityStatus.Unavailable:
                if (e.EventFrameIdentity != 0)
                    throw new InvalidDataException("Unavailable event frame identity carried a nonzero value");
                frameIdentity = null;
                frameCounter = null;
                frameSampling = null;
                break;
            case EventFrameIdentityStatus.Measured:
                frameIdentity = e.EventFrameIdentity;
                frameCounter = cpu switch
                {
                    CpuType.Nes => "nes_ppu_frame_count",
                    CpuType.Pce => "pce_vdc_frame_count",
                    _ => throw new InvalidDataException("Measured event frame identity has unsupported CPU domain")
                };
                frameSampling = "event_creation";
                break;
            default:
                throw new InvalidDataException("Unsupported event frame identity status");
        }

        return new RawEvent
        {
            type = (int)e.Type,
            pc = e.ProgramCounter,
            scanline = e.Scanline,
            horizontal = e.Cycle,
            flags = (uint)e.Flags,
            previousFrame = e.Flags.HasFlag(EventFlags.PreviousFrame),
            operationValid = ((uint)e.Flags & ReadWriteValidFlag) != 0,
            operationAddress = e.Operation.Address,
            operationValue = e.Operation.Value,
            operationType = (int)e.Operation.Type,
            operationMemoryType = (int)e.Operation.MemType,
            targetValid = ((uint)e.Flags & TargetValidFlag) != 0,
            targetAddress = e.TargetMemory.Address,
            targetValue = e.TargetMemory.Value,
            targetType = (int)e.TargetMemory.Type,
            targetMemoryType = (int)e.TargetMemory.MemType,
            registerId = e.RegisterId,
            breakpointId = e.BreakpointId,
            dmaChannel = e.DmaChannel,
            dmaChannelConfig = DmaChannelJson.From(e.DmaChannelInfo),
            color = e.Color,
            frameIdentity = frameIdentity,
            frameIdentityStatus = (byte)e.FrameIdentityStatus,
            frameIdentityCounter = frameCounter,
            frameIdentitySampling = frameSampling
        };
    }

    private static void VerifyEventRecordAbi(CaptureDocument document)
    {
        int status;
        uint version;
        uint recordSize;
        try
        {
            status = Native.GetDebugEventRecordAbi(out version, out recordSize);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new InvalidDataException(
                "MesenCore does not expose the required event-record ABI capability; refusing before ROM load",
                ex);
        }

        ValidateEventRecordAbi(status, version, recordSize,
            Marshal.SizeOf<DebugEventInfo>());

        document.eventRecordAbiStatus = "VERIFIED";
        document.eventRecordAbiVersion = version;
        document.eventRecordSize = recordSize;
    }

    private static void ValidateEventRecordAbi(
        int status, uint version, uint recordSize, int managedSize)
    {
        if (status != 0 || version != AbiLayout.EventRecordAbiVersion ||
            recordSize != AbiLayout.EventRecordSize ||
            recordSize != checked((uint)managedSize))
        {
            throw new InvalidDataException(
                $"Event-record ABI mismatch: status={status}, version={version}, " +
                $"nativeSize={recordSize}, managedSize={managedSize}");
        }
    }

    private static void RequireEventCopyStatus(int status)
    {
        if (status != 0)
            throw new InvalidDataException($"Versioned event retrieval refused with status {status}");
    }

    private static void EventFrameIdentitySelfTest()
    {
        ValidateEventRecordAbi(0, 2, 88, 88);
        Rejects(() => ValidateEventRecordAbi(1, 2, 88, 88),
            "failed event ABI capability status");
        Rejects(() => ValidateEventRecordAbi(0, 1, 88, 88),
            "stale event ABI version");
        Rejects(() => ValidateEventRecordAbi(0, 2, 80, 88),
            "stale event ABI record size");
        Rejects(() => ValidateEventRecordAbi(0, 2, 88, 80),
            "managed event ABI layout mismatch");

        RawEvent zero = SerializeEvent(new DebugEventInfo
        {
            FrameIdentityStatus = EventFrameIdentityStatus.Measured,
            EventFrameIdentity = 0
        }, CpuType.Nes);
        if (zero.frameIdentity != 0 ||
            zero.frameIdentityCounter != "nes_ppu_frame_count" ||
            zero.frameIdentitySampling != "event_creation")
            throw new InvalidOperationException("Measured zero event frame identity was not preserved");
        using (JsonDocument measuredJson = JsonDocument.Parse(JsonBytes(zero)))
        {
            JsonElement measured = measuredJson.RootElement;
            if (measured.GetProperty("frameIdentity").GetUInt32() != 0 ||
                measured.GetProperty("frameIdentityStatus").GetByte() != 1 ||
                measured.GetProperty("frameIdentityCounter").GetString() != "nes_ppu_frame_count" ||
                measured.GetProperty("frameIdentitySampling").GetString() != "event_creation")
                throw new InvalidOperationException(
                    "Measured event frame identity JSON lost its value or domain");
        }

        RawEvent unavailable = SerializeEvent(new DebugEventInfo(), CpuType.Pce);
        if (unavailable.frameIdentity is not null ||
            unavailable.frameIdentityCounter is not null ||
            unavailable.frameIdentitySampling is not null)
            throw new InvalidOperationException("Unavailable event frame identity was promoted");
        using (JsonDocument unavailableJson = JsonDocument.Parse(JsonBytes(unavailable)))
        {
            JsonElement unavailableRow = unavailableJson.RootElement;
            if (unavailableRow.GetProperty("frameIdentity").ValueKind != JsonValueKind.Null ||
                unavailableRow.GetProperty("frameIdentityStatus").GetByte() != 0 ||
                unavailableRow.GetProperty("frameIdentityCounter").ValueKind != JsonValueKind.Null ||
                unavailableRow.GetProperty("frameIdentitySampling").ValueKind != JsonValueKind.Null)
                throw new InvalidOperationException(
                    "Unavailable event frame identity JSON was not explicit");
        }

        Rejects(() => SerializeEvent(new DebugEventInfo
        {
            FrameIdentityStatus = (EventFrameIdentityStatus)7
        }, CpuType.Pce), "unsupported event frame identity status");
        Rejects(() => SerializeEvent(new DebugEventInfo
        {
            FrameIdentityStatus = EventFrameIdentityStatus.Unavailable,
            EventFrameIdentity = 1
        }, CpuType.Pce), "contradictory unavailable event frame identity");
    }

    private static RawProfile SerializeProfile(ProfiledFunction p) => new()
    {
        exclusiveCpuCycles = p.ExclusiveCycles,
        inclusiveCpuCycles = p.InclusiveCycles,
        callCount = p.CallCount,
        minCpuCycles = p.MinCycles,
        maxCpuCycles = p.MaxCycles,
        logicalAddress = p.Address.Address,
        memoryType = (int)p.Address.Type,
        flags = (int)p.Flags
    };

    private static Boundary ObserveBoundary(CpuType cpu)
    {
        IntPtr cpuState = Marshal.AllocHGlobal(4096);
        IntPtr ppuState = Marshal.AllocHGlobal(4096);
        try
        {
            for (int i = 0; i < 4096; i += sizeof(long)) Marshal.WriteInt64(cpuState, i, 0);
            for (int i = 0; i < 4096; i += sizeof(long)) Marshal.WriteInt64(ppuState, i, 0);
            TimingInfo timingBefore = Native.GetTimingInfo(cpu);
            Native.GetCpuState(cpuState, cpu);
            Native.GetPpuState(ppuState, cpu);
            TimingInfo timingAfter = Native.GetTimingInfo(cpu);

            ulong cpuCycles = unchecked((ulong)Marshal.ReadInt64(cpuState, 0));
            byte[] rawCpu = new byte[CpuStateLayout.RawBytes];
            Marshal.Copy(cpuState, rawCpu, 0, rawCpu.Length);
            uint programCounter = CpuStateLayout.DecodeProgramCounter(cpu, rawCpu);
            uint frame;
            int scanline;
            uint horizontal;
            if (cpu == CpuType.Nes)
            {
                frame = unchecked((uint)Marshal.ReadInt32(ppuState, 28));
                scanline = Marshal.ReadInt32(ppuState, 20);
                horizontal = unchecked((uint)Marshal.ReadInt32(ppuState, 24));
            }
            else
            {
                frame = unchecked((uint)Marshal.ReadInt32(ppuState, 0));
                horizontal = unchecked((ushort)Marshal.ReadInt16(ppuState, 4));
                scanline = unchecked((ushort)Marshal.ReadInt16(ppuState, 6));
            }

            return new Boundary(
                programCounter,
                cpuCycles,
                timingBefore.MasterClock,
                timingAfter.MasterClock,
                timingAfter.MasterClockRate,
                frame,
                true,
                scanline,
                horizontal,
                timingAfter.ScanlineCount,
                timingAfter.FirstScanline,
                timingAfter.CycleCount,
                timingBefore.MasterClock == timingAfter.MasterClock);
        }
        finally
        {
            Marshal.FreeHGlobal(cpuState);
            Marshal.FreeHGlobal(ppuState);
        }
    }

    private static CpuType ParseCpu(string value) => value.ToUpperInvariant() switch
    {
        "NES" => CpuType.Nes,
        "PCE" => CpuType.Pce,
        _ => throw new ArgumentException("CPU must be exactly NES or PCE")
    };

    private static void ValidateBounds(uint frames)
    {
        if (frames == 0 || frames > MaximumFrames) throw new ArgumentOutOfRangeException(nameof(frames));
    }

    private static void ValidateEventCopy(uint expected, uint copied, uint capacity)
    {
        if (copied > capacity || copied != expected) throw new InvalidDataException($"Event copy incomplete: expected={expected}, copied={copied}, capacity={capacity}");
    }

    private static void ValidateAndRecordEventCopy(CaptureDocument document, uint reported, uint copied, uint capacity)
    {
        document.filteredEventCount = reported;
        document.copiedEventCount = copied;
        document.eventCapacity = capacity;
        ValidateEventCopy(reported, copied, capacity);
    }

    private static void ValidateProfilerCount(uint count)
    {
        if (count > AbiLayout.ProfilerCapacity) throw new InvalidDataException($"Profiler count {count} exceeds native capacity");
    }

    private static void ValidateAndRecordProfilerCount(CaptureDocument document, uint count)
    {
        document.profilerCount = count;
        ValidateProfilerCount(count);
    }

    private const byte SentinelPattern = 0xA5;

    // Accepts each optional flag at most once. --startup-gate implies readback.
    private static bool TryParseCaptureArgs(string[] args, out string? stopScanlineText, out bool eventAccounting, out bool startupReadback, out bool strictStartupGate) =>
        TryParseCaptureArgs(args, out stopScanlineText, out _, out eventAccounting, out startupReadback, out strictStartupGate);

    private static bool TryParseCaptureArgs(string[] args, out string? stopScanlineText, out string? startScanlineText, out bool eventAccounting, out bool startupReadback, out bool strictStartupGate)
    {
        stopScanlineText = null; startScanlineText = null; eventAccounting = false; startupReadback = false; strictStartupGate = false;
        if (args.Length < 7 || args[0] != "--capture") return false;
        int i = 7;
        while (i < args.Length)
        {
            if (args[i] == "--stop-scanline" && stopScanlineText is null && i + 1 < args.Length) { stopScanlineText = args[i + 1]; i += 2; }
            else if (args[i] == "--start-scanline" && startScanlineText is null && i + 1 < args.Length) { startScanlineText = args[i + 1]; i += 2; }
            else if (args[i] == "--event-accounting" && !eventAccounting) { eventAccounting = true; i++; }
            else if (args[i] == "--startup-readback" && !startupReadback) { startupReadback = true; i++; }
            else if (args[i] == "--startup-gate" && !strictStartupGate) { strictStartupGate = true; startupReadback = true; i++; }
            else return false;
        }
        return true;
    }

    private static string BoundaryIdentity(Boundary boundary) => Hash(JsonBytes(boundary));

    private static void MarkStartupRefusal(CaptureDocument partial, StartupReadbackDocument? evidence, string? failure = null)
    {
        if (partial.stepRequested) throw new InvalidOperationException("Cannot mark startup refusal after a capture step was requested");
        partial.status = "STARTUP_REFUSED";
        partial.startupGateRequested = true;
        partial.startupGateDisposition = evidence?.preStepEligibility ?? "INELIGIBLE";
        partial.startupGateFailureReasons = failure ?? evidence?.preStepFailureReasons ?? "startup-readback-missing";
        partial.captureStepDisposition = "NOT_REQUESTED_STARTUP_GATE_REFUSED";
        partial.coverageNote = "Strict startup gate refused before Native.Step. No capture step was requested; no completed-capture qualification is produced.";
        if (failure is not null) partial.error = failure;
    }

    internal const string SentinelNotAllocated = "NOT_ALLOCATED";
    internal const string SentinelIntactInspected = "INTACT_INSPECTED";
    internal const string SentinelModified = "MODIFIED";
    internal const string SentinelUnavailableConsumed = "UNAVAILABLE_CONSUMED";

    // Tri-state: an empty inspected region is never reported as intact (the copy consumed the sentinel record).
    internal static string ClassifySentinel(ReadOnlySpan<byte> tail, uint sentinelRecords)
    {
        if (sentinelRecords == 0) return SentinelNotAllocated;
        if (tail.Length == 0) return SentinelUnavailableConsumed;
        foreach (byte b in tail) if (b != SentinelPattern) return SentinelModified;
        return SentinelIntactInspected;
    }

    // Pure, unit-testable. Returns observed inconsistencies; an empty list means only "no inconsistency observed".
    // Contract: serialized rows must equal copiedCount (the host serializes every copied record or the capture is rejected).
    internal static List<string> EvaluateEventAccounting(uint reported, uint recheck, uint hostLimit, uint maxRequested,
        uint copied, string sentinelStatus, int serialized)
    {
        var problems = new List<string>();
        if (reported > hostLimit) problems.Add($"reported {reported} exceeds host limit {hostLimit} (host-side truncation)");
        if (recheck > reported) problems.Add($"count changed between reads: {reported} then {recheck} (growth)");
        else if (recheck < reported) problems.Add($"count changed between reads: {reported} then {recheck} (reduction)");
        if (copied > maxRequested) problems.Add($"copied {copied} exceeds requested maximum {maxRequested} (returned-value contract violation)");
        if (copied > reported) problems.Add($"copied {copied} != reported {reported} (more returned than reported)");
        else if (copied < reported) problems.Add($"copied {copied} != reported {reported} (fewer returned than reported)");
        if (sentinelStatus == SentinelModified) problems.Add("sentinel region was modified (write beyond the returned copied count, inside the allocation)");
        else if (sentinelStatus == SentinelUnavailableConsumed) problems.Add("sentinel region unavailable: copied count consumed the sentinel record, so it could not be inspected");
        if (serialized != (long)copied) problems.Add($"serialized rows {serialized} != copied {copied}");
        return problems;
    }

    private static EventAccountingEvidence BuildEventAccounting(CpuType cpu, uint reported, uint recheck, uint hostLimit,
        uint allocationRecords, uint sentinelRecords, uint maxRequested, uint copied, byte[] tail, List<RawEvent> rows)
    {
        string sentinelStatus = ClassifySentinel(tail, sentinelRecords);
        var evidence = new EventAccountingEvidence
        {
            requestedConfiguration = cpu == CpuType.Nes
                ? "NES: all 22 categories visible; ShowPreviousFrameEvents=false; ShowNtscBorders=false"
                : "PCE: all 30 categories visible; SuperGrafxFilter=Both; ShowPreviousFrameEvents=false",
            reportedCount = reported,
            reportedCountRecheck = recheck,
            hostCapacityLimit = hostLimit,
            allocationRecords = allocationRecords,
            sentinelRecords = sentinelRecords,
            requestedCapacityRecords = allocationRecords - sentinelRecords,
            maxCopyRequested = maxRequested,
            copiedCount = copied,
            sentinelStatus = sentinelStatus,
            sentinelBytesInspected = tail.Length,
            serializedRowCount = rows.Count,
            previousFrameRows = rows.Count(r => r.previousFrame),
            registerAccessRows = rows.Count(r => r.type == (int)DebugEventType.Register),
            debuggerGeneratedRows = rows.Count(r => r.type != (int)DebugEventType.Register),
        };
        foreach (var group in rows.GroupBy(r => ((DebugEventType)r.type).ToString())) evidence.rowsByType[group.Key] = group.Count();
        evidence.inconsistencies = EvaluateEventAccounting(reported, recheck, hostLimit, maxRequested, copied, sentinelStatus, rows.Count);
        evidence.consistent = evidence.inconsistencies.Count == 0;
        return evidence;
    }

    private static int ParseStopScanline(string value)
    {
        if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n))
            throw new ArgumentException("--stop-scanline must be a non-negative decimal integer");
        return n;
    }

    private static void ValidateStopScanlineRequest(int scanline)
    {
        if (scanline < 0 || scanline > MaximumStopScanline) throw new ArgumentOutOfRangeException(nameof(scanline));
    }

    private static int ParseStartScanline(string value)
    {
        if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n))
            throw new ArgumentException("--start-scanline must be a non-negative decimal integer");
        return n;
    }

    // Scanline at which the role's hardware frame counter (the receipt frameIdentity source) changes.
    // NES: NesPpu increments _frameCount at scanline 240 cycle 0 (after SendFrame). PCE: PceVdc increments FrameCount on entering 256.
    // The debugger event list is cleared elsewhere (NES: StartFrame at pre-render -1; PCE: StartFrame on the wrap to scanline 0).
    private static int CounterTransitionScanline(CpuType cpu) => cpu == CpuType.Pce ? 256 : 240;

    private static int ConservativeLastScanline(Boundary b, CpuType cpu)
    {
        int last = b.timingFirstScanline + (int)b.timingScanlineCount - 1;
        return cpu == CpuType.Pce ? Math.Min(last, PceConservativeLastScanline) : last;
    }

    // Positioning plan gate (positioned windows only; legacy windows keep CheckWindowPlan unchanged). Pure; unit-testable.
    private static string? CheckPositioningPlan(Boundary? startup, int start, int stop, CpuType cpu)
    {
        if (cpu != CpuType.Nes && cpu != CpuType.Pce) return "unsupported CPU for positioning";
        if (startup is null || !startup.rasterPhaseKnown || startup.currentScanline is null || startup.currentHorizontalClock is null) return "startup raster phase unknown";
        if (!startup.masterClockStableDuringObservation) return "startup observation unstable";
        int last = ConservativeLastScanline(startup, cpu);
        int transition = CounterTransitionScanline(cpu);
        if (start < 0) return "start scanline negative";
        if (start > last) return $"start scanline {start} beyond last scanline {last}";
        if (start == transition) return $"start scanline {start} is the frame-counter transition line (ambiguous frame identity)";
        if (stop <= start) return "stop scanline not after start scanline (window would cross the raster wrap)";
        if (stop > last) return $"stop scanline {stop} beyond last scanline {last}";
        if (start < transition && stop >= transition) return $"window {start}->{stop} spans the frame-counter transition at {transition}";
        return null;
    }

    // Positioning end gate: the SpecificScanline positioning step must stop at cycle/HClock ~0 of the requested line within one frame.
    private static string? CheckPositioningEnd(Boundary? startup, Boundary? positioned, int start, CpuType cpu)
    {
        if (startup is null || positioned is null || !positioned.rasterPhaseKnown || positioned.currentScanline is null || positioned.currentHorizontalClock is null) return "positioned raster phase unknown";
        if (!positioned.masterClockStableDuringObservation) return "positioned observation unstable";
        if (positioned.currentScanline.Value != start) return $"positioned scanline {positioned.currentScanline.Value} != requested {start}";
        uint maxClock = cpu == CpuType.Pce ? PceMaxEndHClock : 2;
        if (positioned.currentHorizontalClock.Value > maxClock) return $"positioned clock {positioned.currentHorizontalClock.Value} not at scanline start";
        if (positioned.actualCpuCycleCount <= startup.actualCpuCycleCount) return "no CPU progress during positioning";
        uint delta = unchecked(positioned.frameIdentity - startup.frameIdentity);
        if (delta > 1) return $"frame identity advanced by {delta} during positioning (more than one frame)";
        if (cpu == CpuType.Pce)
        {
            if (positioned.masterClock <= startup.masterClock) return "no master clock progress during positioning";
            ulong dMaster = positioned.masterClock - startup.masterClock;
            if (dMaster > ((ulong)startup.timingScanlineCount + 1) * PceClockPerScanline) return "master clock delta exceeds one-frame positioning bound";
            if (positioned.actualCpuCycleCount - startup.actualCpuCycleCount > dMaster) return "CPU cycle delta exceeds master clock delta";
        }
        else
        {
            ulong maxCpu = ((ulong)startup.timingScanlineCount + 1) * startup.timingCyclesPerScanline / 3 + 4;
            if (positioned.actualCpuCycleCount - startup.actualCpuCycleCount > maxCpu) return "CPU cycle delta exceeds one-frame positioning bound";
        }
        return null;
    }

    // True when positioning passed through the raster wrap (debugger StartFrame clear point) to reach the requested line.
    private static bool CrossedRasterWrap(Boundary startup, Boundary positioned) =>
        positioned.currentScanline < startup.currentScanline ||
        (positioned.currentScanline == startup.currentScanline && positioned.currentHorizontalClock <= startup.currentHorizontalClock);

    // Timeout, wrong stop reason, refused plan or failed end gate during positioning: fail closed. No observation step was
    // requested; the top-level start stays the startup boundary and is never presented as a positioned observation start.
    private static void ApplyPositioningFailure(CaptureDocument partial, Exception ex)
    {
        if (partial.positioning is null || partial.positioning.outcome == "POSITIONED") return;
        if (partial.positioning.outcome == "NOT_EVALUATED") partial.positioning.outcome = "POSITIONING_FAILURE";
        partial.positioning.failureReason ??= ex.GetType().Name + ": " + ex.Message;
        partial.status = "POSITIONING_FAILURE";
    }

    private static void PositioningSelfTest()
    {
        void Expect(string? actual, bool shouldFail, string label)
        {
            if ((actual is not null) != shouldFail) throw new InvalidOperationException("Positioning check wrong: " + label + " -> " + (actual ?? "null"));
        }
        const CpuType P = CpuType.Pce, N = CpuType.Nes;
        // Startup Pause boundaries as observed: PCE 256:18, NES 240:12.
        ulong m0 = 10_000_000, c0 = 1000;
        Boundary ps = PB(256, 18, c0, m0, frame: 15);
        Boundary ns = WB(240, 12);
        // Plan
        Expect(CheckPositioningPlan(ps, 240, 250, P), false, "PCE 240->250 from 256:18");
        Expect(CheckPositioningPlan(ps, 257, 261, P), false, "PCE window after transition");
        Expect(CheckPositioningPlan(ps, 256, 260, P), true, "PCE start on counter transition");
        Expect(CheckPositioningPlan(ps, 250, 258, P), true, "PCE window spans transition 256");
        Expect(CheckPositioningPlan(ps, 250, 256, P), true, "PCE stop on transition (counter changes at stop boundary)");
        Expect(CheckPositioningPlan(ps, 262, 263, P), true, "PCE start beyond conservative last");
        Expect(CheckPositioningPlan(ps, 240, 262, P), true, "PCE stop beyond conservative last");
        Expect(CheckPositioningPlan(ps, 250, 250, P), true, "stop equals start");
        Expect(CheckPositioningPlan(ps, 250, 240, P), true, "stop before start (raster wrap inside window)");
        Expect(CheckPositioningPlan(PB(null, null, c0, m0), 240, 250, P), true, "unknown startup");
        Expect(CheckPositioningPlan(PB(256, 18, c0, m0, stable: false), 240, 250, P), true, "unstable startup");
        Expect(CheckPositioningPlan(ps, 240, 250, CpuType.Snes), true, "unsupported CPU");
        Expect(CheckPositioningPlan(ns, 245, 250, N), false, "NES 245->250 from 240:12");
        Expect(CheckPositioningPlan(ns, 20, 100, N), false, "NES next-frame visible window");
        Expect(CheckPositioningPlan(ns, 240, 250, N), true, "NES start on counter transition");
        Expect(CheckPositioningPlan(ns, 230, 245, N), true, "NES window spans transition 240");
        Expect(CheckPositioningPlan(ns, 250, 261, N), true, "NES stop beyond last 260");
        Expect(CheckPositioningPlan(ns, 261, 262, N), true, "NES start beyond last 260");
        // End
        ulong toNext240 = (263 - 256 + 240) * 1365UL - 18;  // 256:18 -> next-frame 240:0 crosses the raster wrap, not 256
        Boundary p240 = PB(240, 0, c0 + 50_000, m0 + toNext240, frame: 15);
        Expect(CheckPositioningEnd(ps, p240, 240, P), false, "PCE positioned at 240 same epoch");
        Expect(CheckPositioningEnd(ps, PB(240, 0, c0 + 50_000, m0 + toNext240, frame: 16), 240, P), false, "PCE frame delta 1 tolerated");
        Expect(CheckPositioningEnd(ps, PB(240, 0, c0 + 50_000, m0 + toNext240, frame: 17), 240, P), true, "PCE frame delta 2");
        Expect(CheckPositioningEnd(ps, PB(240, 0, c0 + 50_000, m0 + toNext240, frame: 14), 240, P), true, "PCE frame identity went backwards");
        Expect(CheckPositioningEnd(ps, PB(241, 0, c0 + 50_000, m0 + toNext240 + 1365), 240, P), true, "wrong positioned scanline");
        Expect(CheckPositioningEnd(ps, PB(240, 13, c0 + 50_000, m0 + toNext240 + 13, frame: 15), 240, P), true, "PCE HClock beyond slack");
        Expect(CheckPositioningEnd(ps, PB(240, 0, c0, m0 + toNext240, frame: 15), 240, P), true, "no CPU progress");
        Expect(CheckPositioningEnd(ps, PB(240, 0, c0 + 5, m0, frame: 15), 240, P), true, "no master progress");
        Expect(CheckPositioningEnd(ps, PB(240, 0, c0 + 50, m0 + 265 * 1365UL, frame: 15), 240, P), true, "master over one-frame bound");
        Expect(CheckPositioningEnd(ps, PB(240, 0, c0 + 1_000_000_000, m0 + toNext240, frame: 15), 240, P), true, "CPU over master delta");
        Expect(CheckPositioningEnd(ps, PB(240, 0, c0 + 50_000, m0 + toNext240, frame: 15, stable: false), 240, P), true, "unstable positioned");
        Expect(CheckPositioningEnd(ps, PB(null, null, c0 + 1, m0 + 1), 240, P), true, "positioned unknown");
        Expect(CheckPositioningEnd(ns, WB(245, 0, 1000 + 570), 245, N), false, "NES positioned at 245");
        Expect(CheckPositioningEnd(ns, WB(245, 3, 1000 + 570), 245, N), true, "NES cycle beyond slack");
        Expect(CheckPositioningEnd(ns, WB(245, 0, 1000 + 40_000), 245, N), true, "NES CPU over one-frame bound");
        // Frame identity counter wrap: unchecked delta 0xFFFFFFFF -> 0 is +1.
        Expect(CheckPositioningEnd(PB(256, 18, c0, m0, frame: uint.MaxValue), PB(240, 0, c0 + 50_000, m0 + toNext240, frame: 0), 240, P), false, "frame identity counter wrap is +1");
        // Raster-wrap classification.
        if (!CrossedRasterWrap(ps, p240)) throw new InvalidOperationException("PCE 256->240 must record crossedRasterWrap");
        if (CrossedRasterWrap(ns, WB(245, 0))) throw new InvalidOperationException("NES 240->245 must not record crossedRasterWrap");
        if (!CrossedRasterWrap(ns, WB(240, 0))) throw new InvalidOperationException("same line at earlier clock is a full wrap");
        // A positioned window then passes the unchanged observation gates from the positioned start.
        Expect(CheckWindowPlan(p240, 250, P), false, "observation plan from positioned 240");
        Expect(CheckWindowEnd(p240, PB(250, 0, c0 + 50_000 + 9000, m0 + toNext240 + 10 * 1365, frame: 15), 250, P), false, "observation end 250 same epoch");
        // Fail-closed status mapping.
        var doc = new CaptureDocument { status = "PARTIAL_ERROR", positioning = new PositioningEvidence() };
        ApplyPositioningFailure(doc, new TimeoutException("no stop"));
        if (doc.status != "POSITIONING_FAILURE" || doc.positioning.outcome != "POSITIONING_FAILURE" || doc.positioning.failureReason is null)
            throw new InvalidOperationException("Positioning timeout must fail closed as POSITIONING_FAILURE");
        var refused = new CaptureDocument { status = "PARTIAL_ERROR", positioning = new PositioningEvidence { outcome = "POSITIONING_REFUSED", failureReason = "r" } };
        ApplyPositioningFailure(refused, new InvalidOperationException("x"));
        if (refused.status != "POSITIONING_FAILURE" || refused.positioning.outcome != "POSITIONING_REFUSED" || refused.positioning.failureReason != "r")
            throw new InvalidOperationException("Refused positioning must keep its specific outcome and reason");
        var observed = new CaptureDocument { status = "PARTIAL_ERROR", positioning = new PositioningEvidence { outcome = "POSITIONED" } };
        ApplyPositioningFailure(observed, new InvalidOperationException("observation failed"));
        if (observed.status != "PARTIAL_ERROR") throw new InvalidOperationException("Observation-phase failure after positioning must not be relabelled");
        var legacy = new CaptureDocument { status = "PARTIAL_ERROR" };
        ApplyPositioningFailure(legacy, new InvalidOperationException("x"));
        if (legacy.status != "PARTIAL_ERROR") throw new InvalidOperationException("Legacy failure status changed");
        // Coverage note is role-specific and no longer claims a scanline -1 clear for PCE.
        string pn = WindowCoverageNote(P, false), nn = WindowCoverageNote(N, false), pp = WindowCoverageNote(P, true);
        if (pn.Contains("scanline -1", StringComparison.Ordinal) || !pn.Contains("scanline 0", StringComparison.Ordinal) || !pn.Contains("256", StringComparison.Ordinal))
            throw new InvalidOperationException("PCE coverage note wrong");
        if (!nn.Contains("scanline -1", StringComparison.Ordinal) || !nn.Contains("240", StringComparison.Ordinal))
            throw new InvalidOperationException("NES coverage note wrong");
        if (!pp.Contains("positioning", StringComparison.Ordinal) || pn.Contains("positioning", StringComparison.Ordinal))
            throw new InvalidOperationException("Positioning coverage addition wrong");
        // Positioned windows go through the same capture-level validation as the stop scanline.
        Rejects(() => ValidateStopScanlineRequest(312), "oversized start scanline");
    }

    private static string WindowCoverageNote(CpuType cpu, bool positioned)
    {
        string role = cpu == CpuType.Pce
            ? "PCE: the debugger event list is cleared at StartFrame when the VDC wraps to scanline 0; the VDC FrameCount (frameIdentity) increments on entering scanline 256."
            : "NES: the debugger event list is cleared at StartFrame on pre-render scanline -1; the PPU _frameCount (frameIdentity) increments at scanline 240 cycle 0.";
        string note = "Capture window: one SpecificScanline observation step inside a single frame. " + role +
            " Retained rows are those since the last StartFrame clear and may precede the observation start boundary; interval membership must be classified against the start/end boundaries.";
        if (positioned)
            note += " A separate positioning step preceded observation (see positioning); positioning-era rows since the last clear are retained, not removed, and are not interval members. The profiler was reset after positioning.";
        return note + " Not proof of full-frame or semantic completeness.";
    }

    // Returns null when the plan is acceptable, otherwise a fail-closed reason. Pure; unit-testable.
    private static string? CheckWindowPlan(Boundary? start, int target, CpuType cpu = CpuType.Nes)
    {
        if (cpu != CpuType.Nes && cpu != CpuType.Pce) return "unsupported CPU for capture window";
        if (start is null || !start.rasterPhaseKnown || start.currentScanline is null || start.currentHorizontalClock is null) return "start raster phase unknown";
        if (!start.masterClockStableDuringObservation) return "start observation unstable";
        if (start.currentScanline.Value < 0) return "start scanline is in the pre-render line";
        int last = start.timingFirstScanline + (int)start.timingScanlineCount - 1;
        // PCE: reported timing metadata (263) disagrees with VCE/PpuFrame (262 unless VCE CR bit 2). The raw value stays in the
        // receipt; the plan uses the smaller (safe) frame length so a target never sits on a possibly-wrapped line.
        if (cpu == CpuType.Pce) last = Math.Min(last, PceConservativeLastScanline);
        if (target > last) return "target scanline beyond last scanline of frame (would wrap and clear events)";
        if (target <= start.currentScanline.Value) return "target scanline not after start scanline (step would cross the frame wrap)";
        return null;
    }

    // Returns null when the end position proves the window boundary, otherwise a reason.
    private static string? CheckWindowEnd(Boundary? start, Boundary? end, int target, CpuType cpu = CpuType.Nes)
    {
        if (cpu == CpuType.Pce) return CheckPceWindowEnd(start, end, target);
        if (start is null || end is null || end.currentScanline is null || end.currentHorizontalClock is null || start.currentScanline is null) return "end raster phase unknown";
        if (!end.masterClockStableDuringObservation) return "end observation unstable";
        if (end.currentScanline.Value != target) return $"end scanline {end.currentScanline.Value} != target {target}";
        if (end.currentHorizontalClock.Value > 2) return $"end cycle {end.currentHorizontalClock.Value} not at scanline start";
        if (end.actualCpuCycleCount <= start.actualCpuCycleCount) return "no CPU progress";
        ulong lines = (ulong)(target - start.currentScanline.Value);
        ulong maxCpu = (lines + 1) * start.timingCyclesPerScanline / 3 + 4;
        if (end.actualCpuCycleCount - start.actualCpuCycleCount > maxCpu) return "CPU cycle delta exceeds single-frame bound";
        return null;
    }

    // PCE end gate. CPU CycleCount units/speed are NOT qualified (observed ratio to master clock is 3, source-unverified), so no
    // NES-style cycle conversion is used. Bounds come from master-clock units, which are verified (1365 per scanline).
    private static string? CheckPceWindowEnd(Boundary? start, Boundary? end, int target)
    {
        if (start is null || end is null || end.currentScanline is null || end.currentHorizontalClock is null || start.currentScanline is null) return "end raster phase unknown";
        if (!end.masterClockStableDuringObservation) return "end observation unstable";
        if (end.frameIdentity != start.frameIdentity) return "end frame identity differs from start (frame wrap)";
        if (end.currentScanline.Value != target) return $"end scanline {end.currentScanline.Value} != target {target}";
        if (end.currentHorizontalClock.Value > PceMaxEndHClock) return $"end HClock {end.currentHorizontalClock.Value} not at scanline start";
        if (end.actualCpuCycleCount <= start.actualCpuCycleCount) return "no CPU progress";
        if (end.masterClock <= start.masterClock) return "no master clock progress";
        ulong lines = (ulong)(target - start.currentScanline.Value);
        ulong maxMaster = (lines + 1) * PceClockPerScanline;
        ulong dMaster = end.masterClock - start.masterClock;
        if (dMaster > maxMaster) return "master clock delta exceeds single-frame bound";
        // Any CPU cycle takes >= 1 master clock, so CPU delta cannot legitimately exceed the master delta (unit-agnostic sanity bound).
        if (end.actualCpuCycleCount - start.actualCpuCycleCount > dMaster) return "CPU cycle delta exceeds master clock delta";
        return null;
    }

    private static string ClassifyWindow(string? failure, uint copiedEvents) =>
        failure is not null ? "BOUNDARY_FAILURE" : copiedEvents == 0 ? "EMPTY_EVENT_RETRIEVAL" : "POSITIVE_EVENT_RETRIEVAL";

    private static void EventAccountingSelfTest()
    {
        const uint limit = 200_000;
        void Expect0(List<string> l, string label) { if (l.Count != 0) throw new InvalidOperationException("Unexpected accounting problems: " + label + ": " + string.Join("; ", l)); }
        void ExpectHas(List<string> l, string fragment, string label)
        {
            if (!l.Any(x => x.Contains(fragment, StringComparison.Ordinal))) throw new InvalidOperationException("Accounting problem not detected: " + label);
        }
        const string I = SentinelIntactInspected;
        Expect0(EvaluateEventAccounting(0, 0, limit, 1, 0, I, 0), "zero reported events");
        Expect0(EvaluateEventAccounting(7, 7, limit, 8, 7, I, 7), "exact-sized events plus one sentinel");
        ExpectHas(EvaluateEventAccounting(5, 5, limit, 6, 4, I, 4), "fewer returned than reported", "count mismatch (short copy)");
        ExpectHas(EvaluateEventAccounting(5, 6, limit, 6, 5, I, 5), "(growth)", "count growth between reads");
        ExpectHas(EvaluateEventAccounting(5, 4, limit, 6, 5, I, 5), "(reduction)", "count reduction between reads");
        ExpectHas(EvaluateEventAccounting(5, 5, limit, 6, 6, SentinelUnavailableConsumed, 5), "more returned than reported", "more events than reported");
        ExpectHas(EvaluateEventAccounting(5, 5, limit, 6, 6, SentinelUnavailableConsumed, 5), "sentinel region unavailable", "copy consumed sentinel record");
        ExpectHas(EvaluateEventAccounting(5, 5, limit, 5, 7, I, 5), "exceeds requested maximum", "copy over request");
        ExpectHas(EvaluateEventAccounting(limit + 1, limit + 1, limit, limit + 1, limit, I, (int)limit), "host limit", "excessive count");
        ExpectHas(EvaluateEventAccounting(3, 3, limit, 4, 3, SentinelModified, 3), "sentinel region was modified", "sentinel overwrite");
        ExpectHas(EvaluateEventAccounting(3, 3, limit, 4, 3, I, 2), "serialized rows 2 != copied 3", "serialization shorter than copied");
        ExpectHas(EvaluateEventAccounting(3, 3, limit, 4, 3, I, 4), "serialized rows 4 != copied 3", "serialization longer than copied");
        // copied > reported with serialized == reported must still be rejected (strict copied == serialized contract).
        ExpectHas(EvaluateEventAccounting(3, 3, limit, 5, 4, I, 3), "serialized rows 3 != copied 4", "serialized equals reported but not copied");
        if (ClassifySentinel(new byte[] { 0xA5, 0xA5, 0xA5 }, 1) != SentinelIntactInspected
            || ClassifySentinel(new byte[] { 0xA5, 0x00, 0xA5 }, 1) != SentinelModified
            || ClassifySentinel(ReadOnlySpan<byte>.Empty, 1) != SentinelUnavailableConsumed
            || ClassifySentinel(new byte[] { 0xA5 }, 0) != SentinelNotAllocated)
            throw new InvalidOperationException("Sentinel classification wrong");
        var rows = new List<RawEvent> { new() { type = (int)DebugEventType.Nmi }, new() { type = (int)DebugEventType.Register }, new() { type = (int)DebugEventType.Register, previousFrame = true } };
        var ev = BuildEventAccounting(CpuType.Nes, 3, 3, limit, 4, 1, 4, 3, new byte[] { 0xA5, 0xA5 }, rows);
        if (!ev.consistent || ev.debuggerGeneratedRows != 1 || ev.registerAccessRows != 2 || ev.previousFrameRows != 1 || ev.rowsByType["Register"] != 2 || ev.serializedRowCount != 3)
            throw new InvalidOperationException("Event accounting row classification wrong");
        if (ev.effectiveConfigurationReadback != "UNSUPPORTED_NO_GETTER_IN_INTEROP" || ev.completeness != "NOT_ESTABLISHED")
            throw new InvalidOperationException("Event accounting must not claim readback or completeness");
        if (ev.sentinelStatus != SentinelIntactInspected || ev.sentinelBytesInspected != 2 || ev.requestedCapacityRecords != 3)
            throw new InvalidOperationException("Event accounting sentinel/capacity fields wrong");
        var bad = BuildEventAccounting(CpuType.Nes, 3, 3, limit, 4, 1, 4, 3, new byte[] { 0xA5, 0x01 }, rows);
        if (bad.consistent || bad.sentinelStatus != SentinelModified) throw new InvalidOperationException("Sentinel damage not detected");
        var consumed = BuildEventAccounting(CpuType.Nes, 3, 3, limit, 4, 1, 4, 4, Array.Empty<byte>(), rows);
        if (consumed.consistent || consumed.sentinelStatus != SentinelUnavailableConsumed || consumed.sentinelBytesInspected != 0)
            throw new InvalidOperationException("Consumed sentinel must be unavailable and inconsistent");
        var zero = BuildEventAccounting(CpuType.Nes, 0, 0, limit, 1, 1, 1, 0, new byte[] { 0xA5 }, new List<RawEvent>());
        if (!zero.consistent || zero.serializedRowCount != 0) throw new InvalidOperationException("Zero-event accounting wrong");
        void P(string[] a, bool ok, string? stop, bool acct, bool readback, bool gate, string label)
        {
            bool r = TryParseCaptureArgs(a, out string? s, out bool e, out bool rb, out bool strict);
            if (r != ok || (ok && (s != stop || e != acct || rb != readback || strict != gate)))
                throw new InvalidOperationException("Capture arg parsing wrong: " + label);
        }
        string[] b = ["--capture", "c", "h", "NES", "f", "fh", "o"];
        P(b, true, null, false, false, false, "original 7 args");
        P([.. b, "--stop-scanline", "250"], true, "250", false, false, false, "stop only");
        P([.. b, "--event-accounting"], true, null, true, false, false, "accounting only");
        P([.. b, "--stop-scanline", "250", "--event-accounting"], true, "250", true, false, false, "both");
        P([.. b, "--event-accounting", "--stop-scanline", "250"], true, "250", true, false, false, "both reversed");
        P([.. b, "--startup-readback"], true, null, false, true, false, "observational readback");
        P([.. b, "--startup-gate"], true, null, false, true, true, "strict gate implies readback");
        P([.. b, "--stop-scanline"], false, null, false, false, false, "missing value");
        P([.. b, "--event-accounting", "--event-accounting"], false, null, false, false, false, "duplicate");
        P([.. b, "--startup-gate", "--startup-gate"], false, null, false, false, false, "duplicate strict gate");
        P([.. b, "--bogus"], false, null, false, false, false, "unknown flag");
        P([.. b, "--start-scanline", "240", "--stop-scanline", "250"], true, "250", false, false, false, "legacy 5-out parse tolerates start");
        void PS(string[] a, bool ok, string? stop, string? start, string label)
        {
            bool r = TryParseCaptureArgs(a, out string? s, out string? st, out _, out _, out _);
            if (r != ok || (ok && (s != stop || st != start))) throw new InvalidOperationException("Start-scanline arg parsing wrong: " + label);
        }
        PS(b, true, null, null, "legacy: no start");
        PS([.. b, "--stop-scanline", "250"], true, "250", null, "legacy stop: no start");
        PS([.. b, "--start-scanline", "240", "--stop-scanline", "250"], true, "250", "240", "start then stop");
        PS([.. b, "--stop-scanline", "250", "--start-scanline", "240", "--event-accounting"], true, "250", "240", "stop then start");
        PS([.. b, "--start-scanline"], false, null, null, "start missing value");
        PS([.. b, "--start-scanline", "1", "--start-scanline", "2", "--stop-scanline", "250"], false, null, null, "duplicate start");
        Rejects(() => ParseStartScanline("-1"), "signed start scanline text");
        Rejects(() => ParseStartScanline("x"), "non-numeric start scanline");
        if (JsonSerializer.Serialize(new CaptureDocument()).Contains("positioning", StringComparison.Ordinal) ||
            JsonSerializer.Serialize(new CaptureDocument()).Contains("startupBoundary", StringComparison.Ordinal))
            throw new InvalidOperationException("positioning/startupBoundary must be omitted when positioning is not requested");
        if (JsonSerializer.Serialize(new CaptureDocument()).Contains("eventAccounting", StringComparison.Ordinal))
            throw new InvalidOperationException("eventAccounting must be omitted when disabled");
    }

    private static void StartupReadbackSelfTest()
    {
        if ((int)MemoryType.NesInternalRam != 48 || (int)MemoryType.PceWorkRam != 59 ||
            (int)MemoryType.PceMemory != 10 || (int)MemoryType.PcePrgRom != 58 ||
            StartupReadback.ForRole(CpuType.Nes) != StartupReadback.Nes ||
            StartupReadback.ForRole(CpuType.Pce) != StartupReadback.Pce)
            throw new InvalidOperationException("Startup memory-domain enum or role mapping changed");
        Rejects(() => StartupReadback.ForRole(CpuType.Snes), "unsupported startup role");
        if (Marshal.SizeOf<AddressInfo>() != 8 || Marshal.OffsetOf<AddressInfo>(nameof(AddressInfo.Type)).ToInt32() != 4)
            throw new InvalidOperationException("AddressInfo ABI layout changed");
        AddressInfo mirrorA = new() { Address = 0, Type = MemoryType.PceWorkRam };
        AddressInfo mirrorB = new() { Address = 0, Type = MemoryType.PceWorkRam };
        if (StartupReadback.ClassifyTranslation(mirrorA, MemoryType.PceWorkRam, 0) != "effective-backing-confirmed" ||
            StartupReadback.ClassifyTranslation(mirrorB, MemoryType.PceWorkRam, 0) != "effective-backing-confirmed")
            throw new InvalidOperationException("Mirrored PCE banks resolving to one backing location must be equivalent");
        if (StartupReadback.ClassifyTranslation(new AddressInfo { Address = 0, Type = MemoryType.PcePrgRom }, MemoryType.PceWorkRam, 0) != "wrong-backing-domain" ||
            StartupReadback.ClassifyTranslation(new AddressInfo { Address = 1, Type = MemoryType.PceWorkRam }, MemoryType.PceWorkRam, 0) != "wrong-backing-offset" ||
            StartupReadback.ClassifyTranslation(new AddressInfo { Address = -1, Type = MemoryType.None }, MemoryType.PceWorkRam, 0) != "unmapped" ||
            StartupReadback.ClassifyTranslation(null, MemoryType.PceWorkRam, 0) != "unsupported-translation")
            throw new InvalidOperationException("Negative effective-address mapping controls failed");
        string h = new('A', 64), c = new('B', 64), f = new('C', 64), x = new('D', 64);
        var good = StartupReadback.Evaluate(StartupReadback.Nes, 0x800, 0xB1, true, true,
            "pause-a", "pause-a", 0xC04C, true, h, c, f);
        if (good.readStatus != "matched" || good.preStepEligibility != "ELIGIBLE" ||
            good.captureSha256 is not null || good.captureBindingStatus != "NOT_BOUND_PRESTEP")
            throw new InvalidOperationException("Correct pre-step evidence must be eligible without a fabricated capture digest");
        var boundGood = StartupReadback.BindCapture(good, x);
        if (boundGood.readinessDisposition != "established-limited" ||
            boundGood.captureSha256 != x || boundGood.captureBindingStatus != "CAPTURE_SHA256_BOUND")
            throw new InvalidOperationException("Completed capture digest was not bound after the pre-step decision");
        var wrong = StartupReadback.Evaluate(StartupReadback.Nes, 0x800, 0x00, true, true,
            "pause-a", "pause-a", 0xC04C, true, h, c, f);
        if (wrong.readStatus != "mismatched" || wrong.preStepEligibility != "INELIGIBLE")
            throw new InvalidOperationException("Wrong marker accepted");
        var cases = new[]
        {
            StartupReadback.Evaluate(StartupReadback.Nes, 0, null, true, true, "a", "a", 0xC04C, true, h, c, f),
            StartupReadback.Evaluate(StartupReadback.Nes, 0x10, null, true, true, "a", "a", 0xC04C, true, h, c, f),
            StartupReadback.Evaluate(StartupReadback.Nes, 0x10, 0xB1, true, true, "a", "a", null, true, h, c, f),
            StartupReadback.Evaluate(StartupReadback.Nes, 0x10, 0xB1, true, true, "a", "a", 0xC03D, true, h, c, f),
            StartupReadback.Evaluate(StartupReadback.Nes, 0x10, 0xB1, true, true, "a", "a", 0xC04C, false, h, c, f),
            StartupReadback.Evaluate(StartupReadback.Nes, 0x10, 0xB1, true, true, "a", "b", 0xC04C, true, h, c, f),
            StartupReadback.Evaluate(StartupReadback.Nes, 0x10, 0xB1, true, false, "a", "a", 0xC04C, true, h, c, f),
            StartupReadback.Evaluate(StartupReadback.Nes, 0x10, 0xB1, true, true, "", "", 0xC04C, true, h, c, f),
            StartupReadback.Evaluate(StartupReadback.Nes, 0x10, 0xB1, true, true, "a", "a", 0xC04C, false, h, c, f)
        };
        foreach (StartupReadbackDocument refusal in cases)
            AssertZeroStrictStepRequests(refusal, "marker/PC/cold-start/pause case");
        if (!StartupReadback.ShouldRequestStep(strictStartupGate: false, wrong) ||
            !StartupReadback.ShouldRequestStep(strictStartupGate: true, good))
            throw new InvalidOperationException("Strict gate/observational mode decision changed");
        AddressInfo markerBacking = new() { Address = 0, Type = MemoryType.PceWorkRam };
        AddressInfo pcBacking = new() { Address = 0x134, Type = MemoryType.PcePrgRom };
        var pcePreStep = StartupReadback.Evaluate(StartupReadback.Pce, 0x8000, 0xF2, true, true,
            "p", "p", 0xE134, true, h, c, f, markerBacking, pcBacking);
        if (pcePreStep.preStepEligibility != "ELIGIBLE" || pcePreStep.captureSha256 is not null)
            throw new InvalidOperationException("PCE mapping eligibility incorrectly requires a future capture digest");
        var pce = StartupReadback.BindCapture(pcePreStep, x);
        using JsonDocument json = JsonDocument.Parse(StartupReadback.Serialize(pce));
        if (json.RootElement.GetProperty("fixtureSha256").GetString() != f ||
            json.RootElement.GetProperty("captureSha256").GetString() != x ||
            json.RootElement.GetProperty("guestAddress").GetUInt32() != 0x2000)
            throw new InvalidOperationException("Startup sidecar lost identity fields");
        if (pce.readStatus != "matched" || pce.readinessDisposition != "established-limited" ||
            pce.runtimeMpr1Observed != "NOT_OBSERVED")
            throw new InvalidOperationException("Effective backing translations should establish the limited PCE mapping witness without claiming numeric MPR");
        var unresolvedPce = StartupReadback.BindCapture(StartupReadback.Evaluate(StartupReadback.Pce, 0x8000, 0xF2, true, true,
            "p", "p", 0xE134, true, h, c, f), x);
        var wrongDomainPce = StartupReadback.Evaluate(StartupReadback.Pce, 0x8000, 0xF2, true, true,
            "p", "p", 0xE134, true, h, c, f,
            new AddressInfo { Address = 0, Type = MemoryType.PcePrgRom }, pcBacking);
        var wrongOffsetPce = StartupReadback.Evaluate(StartupReadback.Pce, 0x8000, 0xF2, true, true,
            "p", "p", 0xE134, true, h, c, f,
            new AddressInfo { Address = 1, Type = MemoryType.PceWorkRam }, pcBacking);
        var wrongPcPce = StartupReadback.Evaluate(StartupReadback.Pce, 0x8000, 0xF2, true, true,
            "p", "p", 0xE134, true, h, c, f,
            markerBacking, new AddressInfo { Address = 0x135, Type = MemoryType.PcePrgRom });
        foreach (StartupReadbackDocument refusal in new[] { unresolvedPce, wrongDomainPce, wrongOffsetPce, wrongPcPce })
            AssertZeroStrictStepRequests(refusal, "PCE translation case");
        if (new[] { unresolvedPce, wrongDomainPce, wrongOffsetPce, wrongPcPce }
            .Any(x => x.preStepEligibility == "ELIGIBLE"))
            throw new InvalidOperationException("Unresolved or contradictory PCE translation was accepted");
        var refusalReceipt = new CaptureDocument();
        MarkStartupRefusal(refusalReceipt, wrong);
        if (refusalReceipt.status != "STARTUP_REFUSED" || refusalReceipt.stepRequested ||
            refusalReceipt.stepCompleted || refusalReceipt.captureStepDisposition != "NOT_REQUESTED_STARTUP_GATE_REFUSED" ||
            refusalReceipt.coverageNote.Contains("completed-capture qualification", StringComparison.Ordinal) is false)
            throw new InvalidOperationException("Strict startup refusal did not preserve no-step evidence");
        using JsonDocument refusalJson = JsonDocument.Parse(BuildPartialEvidence(refusalReceipt));
        if (refusalJson.RootElement.GetProperty("stepRequested").GetBoolean() ||
            refusalJson.RootElement.GetProperty("status").GetString() != "STARTUP_REFUSED")
            throw new InvalidOperationException("Serialized refusal evidence claimed a capture step");
        using JsonDocument refusalSidecar = JsonDocument.Parse(StartupReadback.Serialize(StartupReadback.RefuseBeforeStep(wrong)));
        if (refusalSidecar.RootElement.TryGetProperty("captureSha256", out _) ||
            refusalSidecar.RootElement.GetProperty("captureBindingStatus").GetString() != "NOT_CAPTURED_STARTUP_GATE_REFUSED" ||
            refusalSidecar.RootElement.GetProperty("captureStepDisposition").GetString() != "NOT_REQUESTED_STARTUP_GATE_REFUSED")
            throw new InvalidOperationException("Pre-step refusal fabricated a capture digest or lost refusal disposition");
        var substituted = StartupReadback.BindCapture(good, "not-a-capture-digest");
        if (substituted.identityStatus != "missing-or-invalid-sha256-identity" ||
            substituted.readinessDisposition == "established-limited")
            throw new InvalidOperationException("Capture identity substitution was accepted");
        string[] args = ["--capture", "c", "h", "NES", "f", "fh", "o"];
        if (!TryParseCaptureArgs(args, out _, out _, out bool requested, out bool strict) || requested || strict ||
            !TryParseCaptureArgs([.. args, "--startup-readback"], out _, out _, out requested, out strict) ||
            !requested || strict ||
            !TryParseCaptureArgs([.. args, "--startup-gate"], out _, out _, out requested, out strict) ||
            !requested || !strict)
            throw new InvalidOperationException("Default/opt-in startup argument behavior changed");
        if (JsonSerializer.Serialize(new CaptureDocument()).Contains("startupGateRequested", StringComparison.Ordinal) ||
            !StartupReadback.ShouldRequestStep(false, wrong))
            throw new InvalidOperationException("Default capture output/step behavior changed");
    }

    private static void AssertZeroStrictStepRequests(StartupReadbackDocument evidence, string label)
    {
        int nativeStepCalls = 0;
        if (StartupReadback.ShouldRequestStep(true, evidence)) nativeStepCalls++;
        if (nativeStepCalls != 0 || evidence.preStepEligibility == "ELIGIBLE")
            throw new InvalidOperationException($"Strict startup gate did not refuse before Native.Step: {label}");
    }

    private static bool ValidateBoundary(Boundary? expected, Boundary? observed)
    {
        if (expected is null || observed is null || !expected.Equals(observed))
            throw new InvalidDataException("Held capture boundary changed during reads");
        return true;
    }

    private static void RequireStopNotice(BreakNotice? notice, BreakSource expected, bool executionStopped)
    {
        if (notice is null) throw new TimeoutException($"No new CodeBreak notification for requested {expected} stop");
        if (notice.Source != expected) throw new InvalidDataException($"Stop reason {notice.Source} did not match requested {expected}");
        if (!executionStopped) throw new InvalidOperationException($"{expected} notification arrived without debugger stopped state");
    }

    private static byte[] BuildPartialEvidence(CaptureDocument document)
    {
        byte[] json = JsonBytes(document);
        if (json.LongLength <= MaximumOutputBytes) return json;
        document.status = "PARTIAL_OUTPUT_CAP";
        document.rows.Clear();
        document.profiler.Clear();
        document.error = "Raw rows omitted because serialized evidence exceeded the 16 MiB cap.";
        json = JsonBytes(document);
        if (json.LongLength > MaximumOutputBytes) throw new InvalidDataException("Metadata-only partial receipt exceeds output quota");
        return json;
    }

    private static void VerifyDmaJsonRoundTrip()
    {
        var source = new DmaChannelConfig
        {
            SrcAddress = 0x1234, TransferSize = 0x5678, HdmaTableAddress = 0x9ABC,
            SrcBank = 0xDE, DestAddress = 0xF1, DmaActive = true, InvertDirection = true,
            Decrement = true, FixedTransfer = true, HdmaIndirectAddressing = true,
            TransferMode = 0x23, HdmaBank = 0x45, HdmaLineCounterAndRepeat = 0x67,
            DoTransfer = true, HdmaFinished = true, UnusedControlFlag = true, UnusedRegister = 0x89
        };
        string json = JsonSerializer.Serialize(DmaChannelJson.From(source), JsonOptions);
        DmaChannelJson? roundTrip = JsonSerializer.Deserialize<DmaChannelJson>(json, JsonOptions);
        if (roundTrip is null || roundTrip.sourceAddress != 0x1234 || roundTrip.transferSize != 0x5678 ||
            roundTrip.hdmaTableAddress != 0x9ABC || roundTrip.sourceBank != 0xDE ||
            roundTrip.destinationAddress != 0xF1 || !roundTrip.dmaActive || !roundTrip.invertDirection ||
            !roundTrip.decrement || !roundTrip.fixedTransfer || !roundTrip.hdmaIndirectAddressing ||
            roundTrip.transferMode != 0x23 || roundTrip.hdmaBank != 0x45 ||
            roundTrip.hdmaLineCounterAndRepeat != 0x67 || !roundTrip.doTransfer ||
            !roundTrip.hdmaFinished || !roundTrip.unusedControlFlag || roundTrip.unusedRegister != 0x89)
            throw new InvalidOperationException("DMA configuration JSON did not preserve synthetic nonzero fields");
    }

    private static void VerifyPartialOutputMetadata()
    {
        var document = new CaptureDocument
        {
            status = "PARTIAL",
            filteredEventCount = 200_001,
            copiedEventCount = 200_000,
            eventCapacity = 200_000,
            eventFilter = "synthetic-filter",
            start = new Boundary(0x1234, 5, 6, 6, 7, 8, true, 9, 10, 11, 12, 13, true),
            rows = []
        };
        for (int i = 0; i < 60_000; i++)
            document.rows.Add(new RawEvent { operationValue = i, dmaChannelConfig = new DmaChannelJson { sourceAddress = (ushort)i } });
        byte[] json = BuildPartialEvidence(document);
        using JsonDocument parsed = JsonDocument.Parse(json);
        JsonElement root = parsed.RootElement;
        if (root.GetProperty("status").GetString() != "PARTIAL_OUTPUT_CAP" ||
            root.GetProperty("filteredEventCount").GetUInt32() != 200_001 ||
            root.GetProperty("copiedEventCount").GetUInt32() != 200_000 ||
            root.GetProperty("eventFilter").GetString() != "synthetic-filter" ||
            root.GetProperty("start").GetProperty("actualCpuCycleCount").GetUInt64() != 5 ||
            root.GetProperty("rows").GetArrayLength() != 0)
            throw new InvalidOperationException("Capped partial output lost observation metadata");
    }

    private static void EnsureExports(Func<string, bool> exists, bool includeStartupReadback = false)
    {
        string[] required =
        [
            "InitDll", "InitializeEmu", "LoadRom", "InitializeDebugger", "ReleaseDebugger",
            "IsExecutionStopped", "ResumeExecution", "Step", "Pause", "Stop", "Release",
            "GetTimingInfo", "GetCpuState", "GetPpuState", "RegisterNotificationCallback",
            "UnregisterNotificationCallback", "TakeEventSnapshot", "GetDebugEventCount",
            "GetDebugEvents", "GetDebugEventsV2", "GetDebugEventRecordAbi",
            "SetEventViewerConfig", "GetProfilerData", "ResetProfiler"
        ];
        if (includeStartupReadback) required = [.. required, "GetProgramCounter", "GetMemorySize", "GetMemoryValue", "GetAbsoluteAddress"];
        string? missing = required.FirstOrDefault(name => !exists(name));
        if (missing is not null) throw new EntryPointNotFoundException(missing);
    }

    private static void VerifyPeX64(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt16() != 0x5A4D) throw new InvalidDataException("MZ signature missing");
        stream.Position = 0x3C;
        int offset = reader.ReadInt32();
        if (offset < 0 || offset > stream.Length - 6) throw new InvalidDataException("Invalid PE header offset");
        stream.Position = offset;
        if (reader.ReadUInt32() != 0x00004550 || reader.ReadUInt16() != 0x8664) throw new BadImageFormatException("Expected AMD64 PE image");
    }

    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));

    private static void VerifyHash(string actual, string expected)
    {
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit) ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(expected)))
            throw new InvalidDataException("SHA-256 identity mismatch");
    }

    private static void EnsureFreshOutputPath(string output, bool startupSidecarRequested = false)
    {
        if (File.Exists(output) || File.Exists(output + ".partial.json") ||
            File.Exists(output + ".host-run.json") ||
            (startupSidecarRequested && File.Exists(output + ".startup-readback.json")))
            throw new IOException("Output path already exists; use a fresh attempt destination");
    }

    private static byte[] JsonBytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private static void WriteAtomic(string path, byte[] data)
    {
        if (data.LongLength > MaximumOutputBytes) throw new InvalidDataException("Output quota reached");
        string full = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(full) ?? throw new InvalidOperationException("Output directory missing");
        Directory.CreateDirectory(directory);
        string temp = full + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(data);
                file.Flush(true);
            }
            File.Move(temp, full, false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static Boundary WB(int? scan, uint? cyc, ulong cpu = 1000, bool known = true, bool stable = true) =>
        new(0xC000, cpu, cpu, cpu, 1789773, 1, known, scan, cyc, 262, -1, 341, stable);

    private static Boundary PB(int? scan, uint? cyc, ulong cpu, ulong master, uint frame = 7, uint count = 263, bool stable = true) =>
        new(0xE136, cpu, master, master, 21477270, frame, true, scan, cyc, count, 0, 1365, stable);

    private static void PceCpuAbiSelfTest()
    {
        // PceCpuState: u64 cycles@0, u16 PC@8, u8 SP@10, u8 A@11, X@12, Y@13, PS@14 (size 16). Nonzero SP/A must not leak into PC.
        byte[] pce = new byte[CpuStateLayout.RawBytes];
        pce[8] = 0x36; pce[9] = 0xE1; pce[10] = 0xFF; pce[11] = 0xAB;
        if (CpuStateLayout.DecodeProgramCounter(CpuType.Pce, pce) != 0xE136) throw new InvalidOperationException("PCE PC polluted by SP/A bytes");
        pce[10] = 0; pce[11] = 0;
        if (CpuStateLayout.DecodeProgramCounter(CpuType.Pce, pce) != 0xE136) throw new InvalidOperationException("PCE PC wrong with zero SP/A");
        byte[] nes = new byte[CpuStateLayout.RawBytes];
        nes[8] = 0x4F; nes[9] = 0xC0; nes[10] = 0x01; nes[11] = 0x02;  // legacy NES read keeps SP/A in the high 16 bits (NesCpuState PC is really u16)
        if (CpuStateLayout.DecodeProgramCounter(CpuType.Nes, nes) != 0x0201C04F) throw new InvalidOperationException("NES 32-bit PC decoding changed");
        Rejects(() => CpuStateLayout.DecodeProgramCounter(CpuType.Snes, pce), "unsupported CPU layout");
        Rejects(() => CpuStateLayout.DecodeProgramCounter(CpuType.Pce, new byte[8]), "short CPU state buffer");
    }

    private static void PceWindowSelfTest()
    {
        void Expect(string? actual, bool shouldFail, string label)
        {
            if ((actual is not null) != shouldFail) throw new InvalidOperationException("PCE window check wrong: " + label + " -> " + (actual ?? "null"));
        }
        const CpuType P = CpuType.Pce;
        Boundary start = PB(256, 100, 1000, 10_000_000);
        Expect(CheckWindowPlan(start, 261, P), false, "valid PCE plan to 261");
        Expect(CheckWindowPlan(start, 258, P), false, "valid PCE plan inside frame");
        Expect(CheckWindowPlan(start, 262, P), true, "262 may be a wrapped/extra line (263 metadata unresolved)");
        Expect(CheckWindowPlan(start, 256, P), true, "target equals start");
        Expect(CheckWindowPlan(start, 10, P), true, "target before start (clearing boundary)");
        Expect(CheckWindowPlan(PB(256, 0, 1, 1, count: 262), 262, P), true, "262-count metadata also rejects 262");
        Expect(CheckWindowPlan(PB(null, null, 1, 1), 261, P), true, "start unknown");
        Expect(CheckWindowPlan(start, 261, CpuType.Snes), true, "unsupported CPU");
        ulong m0 = 10_000_000, c0 = 1000;
        Expect(CheckWindowEnd(start, PB(261, 0, c0 + 1700, m0 + 5 * 1365), 261, P), false, "valid end");
        Expect(CheckWindowEnd(start, PB(261, 12, c0 + 1700, m0 + 5 * 1365 + 12), 261, P), false, "end HClock at slack limit");
        Expect(CheckWindowEnd(start, PB(261, 13, c0 + 1700, m0 + 5 * 1365 + 13), 261, P), true, "end HClock beyond slack");
        Expect(CheckWindowEnd(start, PB(260, 0, c0 + 1700, m0 + 4 * 1365), 261, P), true, "wrong scanline");
        Expect(CheckWindowEnd(start, PB(261, 0, c0 + 1700, m0 + 5 * 1365, frame: 8), 261, P), true, "frame identity changed (wrap)");
        Expect(CheckWindowEnd(start, PB(261, 0, c0, m0 + 5 * 1365), 261, P), true, "no CPU progress");
        Expect(CheckWindowEnd(start, PB(261, 0, c0 + 5, m0), 261, P), true, "no master progress");
        Expect(CheckWindowEnd(start, PB(261, 0, c0 + 9, m0 + 10 * 1365), 261, P), true, "master delta over single-frame bound");
        Expect(CheckWindowEnd(start, PB(261, 0, c0 + 50000, m0 + 5 * 1365), 261, P), true, "CPU delta over master delta (unit sanity)");
        Expect(CheckWindowEnd(start, PB(261, 0, c0 + 1700, m0 + 5 * 1365, stable: false), 261, P), true, "unstable end");
        Expect(CheckWindowEnd(start, PB(null, null, c0 + 1, m0 + 1), 261, P), true, "end unknown");
        // NES behaviour is unchanged by the optional cpu argument (defaults to NES).
        Boundary nstart = WB(240, 12);
        Expect(CheckWindowPlan(nstart, 250), false, "NES default plan unchanged");
        Expect(CheckWindowEnd(nstart, WB(250, 0, 1000 + 1137), 250), false, "NES default end unchanged");
        // 262/263: raw reported count is preserved on the boundary record, never normalized.
        if (PB(256, 0, 1, 1).timingScanlineCount != 263) throw new InvalidOperationException("raw 263 not preserved");
        if (ClassifyWindow("x", 5) != "BOUNDARY_FAILURE" || ClassifyWindow(null, 0) != "EMPTY_EVENT_RETRIEVAL") throw new InvalidOperationException("PCE empty vs failed disposition");
    }

    private static void WindowSelfTest()
    {
        Rejects(() => ValidateStopScanlineRequest(-1), "negative stop scanline");
        Rejects(() => ValidateStopScanlineRequest(312), "oversized stop scanline");
        Rejects(() => ParseStopScanline("-3"), "signed stop scanline text");
        Rejects(() => ParseStopScanline("abc"), "non-numeric stop scanline");
        void Expect(string? actual, bool shouldFail, string label)
        {
            if ((actual is not null) != shouldFail) throw new InvalidOperationException("Window check wrong: " + label + " -> " + (actual ?? "null"));
        }
        Boundary start = WB(240, 12);
        Expect(CheckWindowPlan(start, 250), false, "valid plan");
        Expect(CheckWindowPlan(start, 240), true, "target equals start");
        Expect(CheckWindowPlan(start, 100), true, "target before start (frame wrap)");
        Expect(CheckWindowPlan(start, 261), true, "target past last scanline");
        Expect(CheckWindowPlan(WB(-1, 0), 10), true, "start in pre-render");
        Expect(CheckWindowPlan(WB(null, null), 10), true, "start unknown");
        Expect(CheckWindowPlan(WB(240, 12, known: false), 250), true, "raster phase unknown");
        Expect(CheckWindowPlan(WB(240, 12, stable: false), 250), true, "unstable start");
        Expect(CheckWindowEnd(start, WB(250, 0, 1000 + 1137), 250), false, "valid end");
        Expect(CheckWindowEnd(start, WB(249, 0, 1000 + 1100), 250), true, "wrong end scanline");
        Expect(CheckWindowEnd(start, WB(250, 200, 1000 + 1100), 250), true, "wrong end cycle");
        Expect(CheckWindowEnd(start, WB(250, 0, 1000), 250), true, "no progress");
        Expect(CheckWindowEnd(start, WB(250, 0, 1000 + 30000), 250), true, "wrapped whole frame");
        Expect(CheckWindowEnd(start, WB(null, null), 250), true, "end unknown");
        if (ClassifyWindow("x", 5) != "BOUNDARY_FAILURE" || ClassifyWindow(null, 0) != "EMPTY_EVENT_RETRIEVAL" || ClassifyWindow(null, 3) != "POSITIVE_EVENT_RETRIEVAL")
            throw new InvalidOperationException("Window outcome classification wrong");
    }

    private static void Rejects(Action action, string label)
    {
        try { action(); }
        catch { return; }
        throw new InvalidOperationException($"Negative check did not reject: {label}");
    }

    private sealed class CaptureDocument
    {
        public string status { get; set; } = "";
        public string sourceCommit { get; set; } = "";
        public string coreSha256 { get; set; } = "";
        public string fixtureSha256 { get; set; } = "";
        public string cpu { get; set; } = "";
        public uint frameLimit { get; set; }
        public string producerSha256 { get; set; } = "";
        public string depsJsonSha256 { get; set; } = "";
        public string runtimeConfigSha256 { get; set; } = "";
        public string appHostSha256 { get; set; } = "";
        public Dictionary<string, NativeDependencyIdentity> nativeDependencies { get; set; } = [];
        public string stagingLimitations { get; set; } = "";
        public string observationAtomicity { get; set; } = "";
        public string requestedCoreSha256 { get; set; } = "";
        public string stagedCoreSha256 { get; set; } = "";
        public string requestedFixtureSha256 { get; set; } = "";
        public string stagedFixtureSha256 { get; set; } = "";
        public string stagedCorePath { get; set; } = "";
        public string stagedFixturePath { get; set; } = "";
        public string startupCoverage { get; set; } = "";
        public string eventFilter { get; set; } = "";
        public string eventFrameIdentityContract { get; set; } = "event-frame-identity/1";
        public string eventFrameIdentityCounter { get; set; } = "";
        public string eventRecordAbiStatus { get; set; } = "NOT_CHECKED";
        public uint expectedEventRecordAbiVersion { get; set; } = AbiLayout.EventRecordAbiVersion;
        public uint expectedEventRecordSize { get; set; } = AbiLayout.EventRecordSize;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public uint? eventRecordAbiVersion { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public uint? eventRecordSize { get; set; }
        public bool stagedInputsStable { get; set; }
        public bool stepRequested { get; set; }
        public bool stepCompleted { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? startupGateRequested { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? startupGateDisposition { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? startupGateFailureReasons { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? startupReadbackSidecarStatus { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? captureStepDisposition { get; set; }
        public string startStopReason { get; set; } = "UNKNOWN";
        public string completionReason { get; set; } = "NOT_OBSERVED";
        public Boundary? start { get; set; }
        public Boundary? end { get; set; }
        public Boundary? after { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Boundary? startupBoundary { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PositioningEvidence? positioning { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public CaptureWindowEvidence? captureWindow { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public EventAccountingEvidence? eventAccounting { get; set; }
        public uint snapshotScanlineCount { get; set; }
        public uint filteredEventCount { get; set; }
        public uint copiedEventCount { get; set; }
        public uint eventCapacity { get; set; }
        public uint profilerCount { get; set; }
        public bool boundaryStable { get; set; }
        public bool executionProgressed { get; set; }
        public string coverageNote { get; set; } = "";
        public string? error { get; set; }
        public List<RawEvent> rows { get; set; } = [];
        public List<RawProfile> profiler { get; set; } = [];
    }

    private sealed class EventAccountingEvidence
    {
        public string schema { get; set; } = "event-accounting-v1";
        public string requestedConfiguration { get; set; } = "";
        public string effectiveConfigurationReadback { get; set; } = "UNSUPPORTED_NO_GETTER_IN_INTEROP";
        public uint reportedCount { get; set; }
        public uint reportedCountRecheck { get; set; }
        public uint hostCapacityLimit { get; set; }
        public bool destinationCapacityDerivedFromReported { get; set; } = true;
        public uint allocationRecords { get; set; }
        public uint sentinelRecords { get; set; }
        public uint maxCopyRequested { get; set; }
        public uint copiedCount { get; set; }
        public string sentinelStatus { get; set; } = "NOT_ALLOCATED";
        public int sentinelBytesInspected { get; set; }
        public string sentinelDetects { get; set; } =
            "count growth between the two count reads; a copy returning more than reported; writes beyond the returned copied count but inside the allocation (only if the sentinel was inspected)";
        public string sentinelDoesNotDetect { get; set; } =
            "writes beyond the allocated memory; omitted or hidden events; a consumed sentinel is reported UNAVAILABLE_CONSUMED, never intact";
        public uint requestedCapacityRecords { get; set; }
        public int serializedRowCount { get; set; }
        public int previousFrameRows { get; set; }
        public int registerAccessRows { get; set; }
        public int debuggerGeneratedRows { get; set; }
        public Dictionary<string, int> rowsByType { get; set; } = new();
        public bool consistent { get; set; }
        public List<string> inconsistencies { get; set; } = [];
        public string completeness { get; set; } = "NOT_ESTABLISHED";
        public string limitations { get; set; } =
            "maxCopyRequested includes the sentinel record. consistent=true means only that no inconsistency was observed; it is not evidence of complete guest activity. The interface has no truncation flag; the pre-filter event count and effective event configuration are not observable; pre-window events are not covered; the sentinel only shows the copy stayed within what it reported.";
    }

    private sealed class WindowStep
    {
        public string stepType { get; set; } = "";
        public int stepTypeCode { get; set; }
        public int count { get; set; }
        public string completionReason { get; set; } = "NOT_OBSERVED";
    }

    private sealed class CaptureWindowEvidence
    {
        public int targetScanline { get; set; }
        public List<WindowStep> steps { get; set; } = [];
        public Boundary? start { get; set; }
        public Boundary? end { get; set; }
        public string outcome { get; set; } = "NOT_EVALUATED";
        public string? failureReason { get; set; }
    }

    // Positioning precedes, and is not part of, the observation interval. start (top level) is the positioned boundary only when
    // outcome == POSITIONED; startupBoundary is the startup Pause boundary.
    private sealed class PositioningEvidence
    {
        public string schema { get; set; } = "capture-positioning/1";
        public int requestedStartScanline { get; set; }
        public int requestedStopScanline { get; set; }
        public int counterTransitionScanline { get; set; }
        public Boundary? startupBoundary { get; set; }
        public bool stepRequested { get; set; }
        public List<WindowStep> steps { get; set; } = [];
        public Boundary? observedBoundary { get; set; }
        public uint? frameIdentityDelta { get; set; }
        public bool? crossedRasterWrap { get; set; }
        public string outcome { get; set; } = "NOT_EVALUATED";
        public string? failureReason { get; set; }
        public string eventRetention { get; set; } =
            "The debugger event list is never cleared by the producer. Positioning-era rows created since the last StartFrame clear remain in the retained list and are not members of the observation interval.";
    }

    private sealed record Boundary(
        uint programCounter,
        ulong actualCpuCycleCount,
        ulong masterClockBefore,
        ulong masterClock,
        uint masterClockRate,
        uint frameIdentity,
        bool rasterPhaseKnown,
        int? currentScanline,
        uint? currentHorizontalClock,
        uint timingScanlineCount,
        int timingFirstScanline,
        uint timingCyclesPerScanline,
        bool masterClockStableDuringObservation);

    private sealed class HostRunReceipt
    {
        public string capturePath { get; set; } = "";
        public string captureSha256 { get; set; } = "";
        public string partialCaptureSha256 { get; set; } = "";
        public string captureStatus { get; set; } = "";
        public string? captureError { get; set; }
        public int hostReturnCode { get; set; }
        public string cleanupOutcome { get; set; } = "";
        public List<string> cleanupErrors { get; set; } = [];
        public string operatingSystem { get; set; } = "";
        public string runtime { get; set; } = "";
        public string hostAssemblySha256 { get; set; } = "";
        public string depsJsonSha256 { get; set; } = "";
        public string runtimeConfigSha256 { get; set; } = "";
        public string appHostSha256 { get; set; } = "";
        public Dictionary<string, NativeDependencyIdentity> nativeDependencies { get; set; } = [];
    }

    private sealed record NativeDependencyIdentity(string loadedPath, string sha256);

    private sealed record BreakNotice(BreakSource Source);

    private sealed class NotificationInbox : IDisposable
    {
        private const int CodeBreakNotification = 5;
        private readonly ConcurrentQueue<BreakNotice> _notices = new();
        private readonly AutoResetEvent _ready = new(false);

        public Native.NotificationCallback Callback { get; }

        public NotificationInbox()
        {
            Callback = OnNotification;
        }

        private void OnNotification(int type, IntPtr parameter)
        {
            try
            {
                if (type == CodeBreakNotification && parameter != IntPtr.Zero)
                {
                    _notices.Enqueue(new BreakNotice((BreakSource)Marshal.ReadInt32(parameter)));
                    _ready.Set();
                }
            }
            catch { }
        }

        public BreakNotice? Wait(TimeSpan timeout)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < timeout)
            {
                if (_notices.TryDequeue(out BreakNotice? notice)) return notice;
                _ready.WaitOne(timeout - timer.Elapsed);
            }
            return _notices.TryDequeue(out BreakNotice? last) ? last : null;
        }

        public void Clear()
        {
            while (_notices.TryDequeue(out _)) { }
            _ready.Reset();
        }

        public void Dispose() => _ready.Dispose();
    }

    private sealed class RawEvent
    {
        public int type { get; set; }
        public uint pc { get; set; }
        public short scanline { get; set; }
        public ushort horizontal { get; set; }
        public uint flags { get; set; }
        public bool previousFrame { get; set; }
        public bool operationValid { get; set; }
        public uint operationAddress { get; set; }
        public int operationValue { get; set; }
        public int operationType { get; set; }
        public int operationMemoryType { get; set; }
        public bool targetValid { get; set; }
        public uint targetAddress { get; set; }
        public int targetValue { get; set; }
        public int targetType { get; set; }
        public int targetMemoryType { get; set; }
        public int registerId { get; set; }
        public short breakpointId { get; set; }
        public sbyte dmaChannel { get; set; }
        public DmaChannelJson dmaChannelConfig { get; set; } = new();
        public uint color { get; set; }
        public uint? frameIdentity { get; set; }
        public byte frameIdentityStatus { get; set; }
        public string? frameIdentityCounter { get; set; }
        public string? frameIdentitySampling { get; set; }
    }

    private sealed class DmaChannelJson
    {
        public ushort sourceAddress { get; set; }
        public ushort transferSize { get; set; }
        public ushort hdmaTableAddress { get; set; }
        public byte sourceBank { get; set; }
        public byte destinationAddress { get; set; }
        public bool dmaActive { get; set; }
        public bool invertDirection { get; set; }
        public bool decrement { get; set; }
        public bool fixedTransfer { get; set; }
        public bool hdmaIndirectAddressing { get; set; }
        public byte transferMode { get; set; }
        public byte hdmaBank { get; set; }
        public byte hdmaLineCounterAndRepeat { get; set; }
        public bool doTransfer { get; set; }
        public bool hdmaFinished { get; set; }
        public bool unusedControlFlag { get; set; }
        public byte unusedRegister { get; set; }

        public static DmaChannelJson From(DmaChannelConfig c) => new()
        {
            sourceAddress = c.SrcAddress,
            transferSize = c.TransferSize,
            hdmaTableAddress = c.HdmaTableAddress,
            sourceBank = c.SrcBank,
            destinationAddress = c.DestAddress,
            dmaActive = c.DmaActive,
            invertDirection = c.InvertDirection,
            decrement = c.Decrement,
            fixedTransfer = c.FixedTransfer,
            hdmaIndirectAddressing = c.HdmaIndirectAddressing,
            transferMode = c.TransferMode,
            hdmaBank = c.HdmaBank,
            hdmaLineCounterAndRepeat = c.HdmaLineCounterAndRepeat,
            doTransfer = c.DoTransfer,
            hdmaFinished = c.HdmaFinished,
            unusedControlFlag = c.UnusedControlFlag,
            unusedRegister = c.UnusedRegister
        };
    }

    private sealed class RawProfile
    {
        public ulong exclusiveCpuCycles { get; set; }
        public ulong inclusiveCpuCycles { get; set; }
        public ulong callCount { get; set; }
        public ulong minCpuCycles { get; set; }
        public ulong maxCpuCycles { get; set; }
        public int logicalAddress { get; set; }
        public int memoryType { get; set; }
        public int flags { get; set; }
    }
}

// CPU-specific raw state layouts (bytes copied from GetCpuState). Fail closed for any other CPU.
internal static class CpuStateLayout
{
    internal const int RawBytes = 24;              // large enough for NesCpuState (24); PceCpuState is 16
    internal const int PcOffset = 8;               // both layouts; width differs
    internal static uint DecodeProgramCounter(CpuType cpu, ReadOnlySpan<byte> raw)
    {
        if (raw.Length < RawBytes) throw new ArgumentException("CPU state buffer too short");
        return cpu switch
        {
            // LEGACY (preserved by request, flagged): NesCpuState is u64 CycleCount@0; u16 PC@8; u8 SP@10; u8 A@11 (size 24), so this
            // 32-bit read includes SP/A in bits 16-31. Kept byte-for-byte so accepted NES receipts remain comparable.
            CpuType.Nes => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(PcOffset, 4)),
            // PceCpuState: u64 CycleCount@0; u16 PC@8; u8 SP@10; u8 A@11; X@12; Y@13; PS@14 (size 16). Only 16 bits are PC.
            CpuType.Pce => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(PcOffset, 2)),
            _ => throw new NotSupportedException("Unsupported CPU state layout: " + cpu)
        };
    }
}
