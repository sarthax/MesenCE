using System.Runtime.InteropServices;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MesenNativeCapture;

internal static class Program
{
    private const string SourceCommit = "775651628f7c7339f22200746d80114ca6ba0deb";
    private const int PpuFrameStep = 6; // Core/Debugger/DebugTypes.h: StepType::PpuFrame
    private const int MaximumFrames = 120;
    private const long MaximumOutputBytes = 16 * 1024 * 1024;
    private const uint ReadWriteValidFlag = (uint)EventFlags.ReadWriteOp;
    private const uint TargetValidFlag = (uint)EventFlags.WithTargetMemory;
    private static IntPtr _core;
    private static bool _emulatorInitialized;

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--self-test") return SelfTest();
            if (args.Length == 3 && args[0] == "--validate-core")
                return ValidateCore(args[1], args[2]);
            if (args.Length == 7 && args[0] == "--capture")
                return Capture(args[1], args[2], args[3], args[4], args[5], args[6]);
            Console.Error.WriteLine("Usage: MesenNativeCapture --self-test");
            Console.Error.WriteLine("   or: MesenNativeCapture --validate-core <core.dll> <core-sha256>");
            Console.Error.WriteLine("   or: MesenNativeCapture --capture <core.dll> <core-sha256> <NES|PCE> <fixture> <fixture-sha256> <output.json>");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            if (_emulatorInitialized)
            {
                try { Native.ReleaseDebugger(); } catch { }
                try { Native.Stop(); } catch { }
                try { Native.Release(); } catch { }
            }
            if (_core != IntPtr.Zero) NativeLibrary.Free(_core);
        }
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
        Rejects(() => ValidateBoundary(new Boundary(1, 2, 3, 4, 5, 6, 7), new Boundary(1, 2, 3, 4, 5, 6, 8)), "unstable held boundary");
        Rejects(() => EnsureExports(name => name != "GetProfilerData"), "missing native export");
        Rejects(() => AbiLayout.CheckSize<ProfiledFunction>(55), "managed/native layout mismatch");
        string temp = Path.Combine(Path.GetTempPath(), "mesence-selftest-" + Guid.NewGuid().ToString("N"), "out.json");
        WriteAtomic(temp, "{}"u8.ToArray());
        if (File.ReadAllText(temp) != "{}") throw new InvalidOperationException("Atomic output publication content mismatch");
        Rejects(() => WriteAtomic(temp, "overwrite"u8.ToArray()), "refuse output overwrite");
        Directory.Delete(Path.GetDirectoryName(temp)!, true);
        if (JsonBytes(new { data = new string('x', (int)MaximumOutputBytes) }).Length <= MaximumOutputBytes)
            throw new InvalidOperationException("Output quota negative fixture did not exceed the cap");
        Console.WriteLine("SELF_TEST_PASS: ABI layouts, identity rejection, CPU/bounds, export absence, incomplete copy, profiler capacity, output cap, atomic publication and overwrite refusal");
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
        EnsureExports(name => NativeLibrary.TryGetExport(_core, name, out _));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            result = "CORE_IDENTITY_EXPORT_ABI_CHECK_PASS",
            repository = "https://github.com/sarthax/MesenCE",
            sourceCommit = SourceCommit,
            architecture = "AMD64",
            coreSha256 = actual,
            abi = new
            {
                debugEventInfo = Marshal.SizeOf<DebugEventInfo>(),
                profiledFunction = Marshal.SizeOf<ProfiledFunction>(),
                nesEventViewerConfig = Marshal.SizeOf<NesEventViewerConfig>(),
                pceEventViewerConfig = Marshal.SizeOf<PceEventViewerConfig>(),
                profilerNativeCapacity = AbiLayout.ProfilerCapacity
            },
            emulatorExecution = "NOT_RUN"
        }, JsonOptions));
        return 0;
    }

    private static int Capture(string corePath, string expectedCoreHash, string cpuName, string fixturePath, string expectedFixtureHash, string outputPath)
    {
        AbiLayout.Verify();
        CpuType cpu = ParseCpu(cpuName);
        ValidateBounds(1);
        string core = Path.GetFullPath(corePath);
        string fixture = Path.GetFullPath(fixturePath);
        string output = Path.GetFullPath(outputPath);
        if (!File.Exists(core)) throw new FileNotFoundException("Native core missing", core);
        if (!File.Exists(fixture)) throw new FileNotFoundException("Authorized original fixture missing", fixture);
        VerifyPeX64(core);
        VerifyHash(Hash(File.ReadAllBytes(core)), expectedCoreHash);
        VerifyHash(Hash(File.ReadAllBytes(fixture)), expectedFixtureHash);
        EnsureFreshOutputPath(output);

        string home = output + ".home";
        if (Directory.Exists(home)) throw new IOException("Attempt home directory already exists; use a fresh attempt destination");
        Directory.CreateDirectory(home);
        _core = NativeLibrary.Load(core);
        EnsureExports(name => NativeLibrary.TryGetExport(_core, name, out _));
        NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (_, _, _) => _core);

        var partial = new CaptureDocument
        {
            status = "PARTIAL",
            sourceCommit = SourceCommit,
            coreSha256 = expectedCoreHash.ToUpperInvariant(),
            fixtureSha256 = expectedFixtureHash.ToUpperInvariant(),
            cpu = cpu.ToString(),
            frameLimit = 1,
            producerSha256 = Hash(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location)),
            rows = [],
            profiler = []
        };

        try
        {
            Native.InitializeEmu(home, IntPtr.Zero, IntPtr.Zero, false, true, true, true);
            _emulatorInitialized = true;
            Native.InitDll();
            if (!Native.LoadRom(fixture, IntPtr.Zero)) throw new InvalidDataException("MesenCE LoadRom rejected the pinned fixture");
            Native.InitializeDebugger();
            ConfigureEvents(cpu);
            Native.Pause();
            if (!Native.IsExecutionStopped()) throw new InvalidOperationException("Debugger did not report a held start boundary");

            TimingInfo start = Native.GetTimingInfo(cpu);
            partial.start = Boundary.From(start, Native.GetProgramCounter(cpu, false));
            Native.ResetProfiler(cpu);
            Native.Step(cpu, 1, PpuFrameStep);
            Native.Pause();
            if (!Native.IsExecutionStopped()) throw new InvalidOperationException("Debugger did not report a held end boundary");

            TimingInfo before = Native.GetTimingInfo(cpu);
            partial.end = Boundary.From(before, Native.GetProgramCounter(cpu, false));
            uint snapshotLines = Native.TakeEventSnapshot(cpu, false);
            uint reported = Native.GetDebugEventCount(cpu);
            uint eventCapacity = Math.Min(reported, (uint)AbiLayout.MaxEventCapacity);
            IntPtr eventMemory = Marshal.AllocHGlobal(checked((int)eventCapacity * Marshal.SizeOf<DebugEventInfo>()));
            uint copied = eventCapacity;
            try
            {
                if (eventCapacity > 0) Native.GetDebugEvents(cpu, eventMemory, ref copied);
                ValidateEventCopy(reported, copied, eventCapacity);
                for (uint i = 0; i < copied; i++)
                    partial.rows.Add(SerializeEvent(Marshal.PtrToStructure<DebugEventInfo>(eventMemory + checked((int)i * Marshal.SizeOf<DebugEventInfo>()))));
            }
            finally { Marshal.FreeHGlobal(eventMemory); }

            IntPtr profilerMemory = Marshal.AllocHGlobal(checked(AbiLayout.ProfilerCapacity * Marshal.SizeOf<ProfiledFunction>()));
            uint functionCount = 0;
            try
            {
                Native.GetProfilerData(cpu, profilerMemory, ref functionCount);
                ValidateProfilerCount(functionCount);
                for (uint i = 0; i < functionCount; i++)
                    partial.profiler.Add(SerializeProfile(Marshal.PtrToStructure<ProfiledFunction>(profilerMemory + checked((int)i * Marshal.SizeOf<ProfiledFunction>()))));
            }
            finally { Marshal.FreeHGlobal(profilerMemory); }

            TimingInfo after = Native.GetTimingInfo(cpu);
            partial.after = Boundary.From(after, Native.GetProgramCounter(cpu, false));
            partial.snapshotScanlineCount = snapshotLines;
            partial.filteredEventCount = reported;
            partial.copiedEventCount = copied;
            partial.profilerCount = functionCount;
            partial.status = reported > eventCapacity || copied != reported || functionCount == AbiLayout.ProfilerCapacity
                ? "PARTIAL_OR_CAP_REACHED"
                : "CAPTURED_UNQUALIFIED";
            partial.boundaryStable = partial.end is not null && partial.end.Equals(partial.after);
            partial.executionProgressed = partial.start is not null && partial.end is not null &&
                (partial.start.rawMasterClock != partial.end.rawMasterClock || partial.start.frameCount != partial.end.frameCount);
            partial.coverageNote = "One PPU-frame step request; no complete-frame, event-loss, DMA-completion, or profiler-accounting qualification is implied.";
            if (!partial.boundaryStable) partial.status = "PARTIAL_UNSTABLE_BOUNDARY";
            else if (!partial.executionProgressed) partial.status = "PARTIAL_NO_PROGRESS";

            byte[] json = JsonBytes(partial);
            if (json.LongLength > MaximumOutputBytes)
            {
                partial.status = "PARTIAL_OUTPUT_CAP";
                partial.rows.Clear();
                partial.profiler.Clear();
                partial.error = "Raw rows omitted because serialized evidence exceeded the 16 MiB cap.";
                WriteAtomic(output + ".partial.json", JsonBytes(partial));
                return 3;
            }
            WriteAtomic(output, json);
            Console.WriteLine($"status={partial.status} events={copied}/{reported} profiler={functionCount}/{AbiLayout.ProfilerCapacity} output={output}");
            return partial.status == "CAPTURED_UNQUALIFIED" ? 0 : 3;
        }
        catch (Exception ex)
        {
            partial.status = "PARTIAL_ERROR";
            partial.error = ex.GetType().Name + ": " + ex.Message;
            try
            {
                byte[] json = JsonBytes(partial);
                if (json.LongLength > MaximumOutputBytes)
                {
                    partial.rows.Clear();
                    partial.profiler.Clear();
                    partial.status = "PARTIAL_OUTPUT_CAP";
                    partial.error = "Raw rows omitted because serialized evidence exceeded the 16 MiB cap.";
                    json = JsonBytes(partial);
                }
                if (json.LongLength <= MaximumOutputBytes) WriteAtomic(output + ".partial.json", json);
            }
            catch { }
            throw;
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

    private static RawEvent SerializeEvent(DebugEventInfo e) => new()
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
        dmaChannelConfig = e.DmaChannelInfo,
        color = e.Color
    };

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

    private static void ValidateProfilerCount(uint count)
    {
        if (count > AbiLayout.ProfilerCapacity) throw new InvalidDataException($"Profiler count {count} exceeds native capacity");
    }

    private static bool ValidateBoundary(Boundary? expected, Boundary? observed)
    {
        if (expected is null || observed is null || !expected.Equals(observed))
            throw new InvalidDataException("Held capture boundary changed during reads");
        return true;
    }

    private static void EnsureExports(Func<string, bool> exists)
    {
        string[] required =
        [
            "InitDll", "InitializeEmu", "LoadRom", "InitializeDebugger", "ReleaseDebugger",
            "IsExecutionStopped", "ResumeExecution", "Step", "Pause", "Stop", "Release",
            "GetTimingInfo", "GetProgramCounter", "TakeEventSnapshot", "GetDebugEventCount",
            "GetDebugEvents", "SetEventViewerConfig", "GetProfilerData", "ResetProfiler"
        ];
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

    private static void EnsureFreshOutputPath(string output)
    {
        if (File.Exists(output) || File.Exists(output + ".partial.json"))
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
        public Boundary? start { get; set; }
        public Boundary? end { get; set; }
        public Boundary? after { get; set; }
        public uint snapshotScanlineCount { get; set; }
        public uint filteredEventCount { get; set; }
        public uint copiedEventCount { get; set; }
        public uint profilerCount { get; set; }
        public bool boundaryStable { get; set; }
        public bool executionProgressed { get; set; }
        public string coverageNote { get; set; } = "";
        public string? error { get; set; }
        public List<RawEvent> rows { get; set; } = [];
        public List<RawProfile> profiler { get; set; } = [];
    }

    private sealed record Boundary(uint programCounter, ulong rawMasterClock, uint masterClockRate, uint frameCount, uint scanlineCount, int firstScanline, uint cyclesPerScanline)
    {
        public static Boundary From(TimingInfo t, uint programCounter) =>
            new(programCounter, t.MasterClock, t.MasterClockRate, t.FrameCount, t.ScanlineCount, t.FirstScanline, t.CycleCount);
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
        public DmaChannelConfig dmaChannelConfig { get; set; }
        public uint color { get; set; }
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
