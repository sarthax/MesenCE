using System.Runtime.InteropServices;

namespace MesenNativeCapture;

internal enum CpuType : byte { Snes = 0, Spc, NecDsp, Sa1, Gsu, Cx4, St018, Gameboy, Nes, Pce }
internal enum MemoryType : int
{
    PceMemory = 10, NesInternalRam = 48, PcePrgRom = 58, PceWorkRam = 59, None = 92
}
internal enum MemoryOperationType : int { Read, Write, ExecOpCode, ExecOperand, DmaRead, DmaWrite, DummyRead, DummyWrite, PpuRenderingRead, Idle }
internal enum DebugEventType : int { Register, Nmi, Irq, Breakpoint, BgColorChange, SpriteZeroHit, DmcDmaRead, DmaRead }
internal enum StackFrameFlags : int { None = 0 }
internal enum PceEventViewerSgxFilter : int { Both, Vdc1, Vdc2 }
internal enum BreakSource : int { Unspecified = -1, Breakpoint, Pause, CpuStep, PpuStep }
internal enum EventFrameIdentityStatus : byte { Unavailable = 0, Measured = 1 }
[Flags] internal enum EventFlags : int
{
    PreviousFrame = 1, RegFirstWrite = 2, RegSecondWrite = 4,
    WithTargetMemory = 8, SmsVdpPaletteWrite = 16, ReadWriteOp = 32
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct MemoryOperationInfo
{
    public uint Address;
    public int Value;
    public MemoryOperationType Type;
    public MemoryType MemType;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct DmaChannelConfig
{
    public ushort SrcAddress, TransferSize, HdmaTableAddress;
    public byte SrcBank, DestAddress;
    [MarshalAs(UnmanagedType.I1)] public bool DmaActive, InvertDirection, Decrement, FixedTransfer, HdmaIndirectAddressing;
    public byte TransferMode, HdmaBank, HdmaLineCounterAndRepeat;
    [MarshalAs(UnmanagedType.I1)] public bool DoTransfer, HdmaFinished, UnusedControlFlag;
    public byte UnusedRegister;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct DebugEventInfo
{
    public MemoryOperationInfo Operation;
    public DebugEventType Type;
    public uint ProgramCounter;
    public short Scanline;
    public ushort Cycle;
    public short BreakpointId;
    public sbyte DmaChannel;
    public DmaChannelConfig DmaChannelInfo;
    public EventFlags Flags;
    public int RegisterId;
    public MemoryOperationInfo TargetMemory;
    public uint Color;
    public uint EventFrameIdentity;
    public EventFrameIdentityStatus FrameIdentityStatus;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct AddressInfo { public int Address; public MemoryType Type; }

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct ProfiledFunction
{
    public ulong ExclusiveCycles, InclusiveCycles, CallCount, MinCycles, MaxCycles;
    public AddressInfo Address;
    public StackFrameFlags Flags;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct EventViewerCategoryCfg
{
    [MarshalAs(UnmanagedType.I1)] public bool Visible;
    public uint Color;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct NesEventViewerConfig
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 22)]
    public EventViewerCategoryCfg[] Categories;
    [MarshalAs(UnmanagedType.I1)] public bool ShowPreviousFrameEvents;
    [MarshalAs(UnmanagedType.I1)] public bool ShowNtscBorders;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct PceEventViewerConfig
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 30)]
    public EventViewerCategoryCfg[] Categories;
    public PceEventViewerSgxFilter SuperGrafxFilter;
    [MarshalAs(UnmanagedType.I1)] public bool ShowPreviousFrameEvents;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct TimingInfo
{
    public double Fps;
    public ulong MasterClock;
    public uint MasterClockRate, FrameCount, ScanlineCount;
    public int FirstScanline;
    public uint CycleCount;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct NesPpuStatePrefix
{
    public byte Status0, Status1, Status2;
    public byte Mask0, Mask1, Mask2, Mask3, Mask4, Mask5, Mask6, Mask7;
    public ushort BackgroundPatternAddress, SpritePatternAddress;
    public byte VerticalWrite, LargeSprites, SecondaryPpu, NmiOnVerticalBlank;
    public int Scanline;
    public uint Cycle, FrameCount;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct PceVdcStatePrefix
{
    public uint FrameCount;
    public ushort HorizontalClock, Scanline;
}

internal static class AbiLayout
{
    internal const int ProfilerCapacity = 100_000;
    internal const int MaxEventCapacity = 200_000;
    internal const uint EventRecordAbiVersion = 2;
    internal const uint EventRecordSize = 88;

    internal static void Verify()
    {
        CheckSize<AddressInfo>(8);
        CheckSize<MemoryOperationInfo>(16);
        CheckSize<DmaChannelConfig>(20);
        CheckSize<DebugEventInfo>(88);
        CheckSize<LegacyDebugEventInfo>(80);
        CheckSize<ProfiledFunction>(56);
        CheckSize<EventViewerCategoryCfg>(8);
        CheckSize<NesEventViewerConfig>(180);
        CheckSize<PceEventViewerConfig>(248);
        CheckSize<TimingInfo>(40);
        CheckSize<NesPpuStatePrefix>(32);
        CheckSize<PceVdcStatePrefix>(8);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.Type), 16);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.ProgramCounter), 20);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.Scanline), 24);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.DmaChannelInfo), 32);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.Flags), 52);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.TargetMemory), 60);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.Color), 76);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.EventFrameIdentity), 80);
        CheckOffset<DebugEventInfo>(nameof(DebugEventInfo.FrameIdentityStatus), 84);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.Color), 76);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.Type), 16);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.ProgramCounter), 20);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.Scanline), 24);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.Cycle), 26);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.BreakpointId), 28);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.DmaChannel), 30);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.DmaChannelInfo), 32);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.Flags), 52);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.RegisterId), 56);
        CheckOffset<LegacyDebugEventInfo>(nameof(LegacyDebugEventInfo.TargetMemory), 60);
        CheckOffset<ProfiledFunction>(nameof(ProfiledFunction.Address), 40);
        CheckOffset<NesEventViewerConfig>(nameof(NesEventViewerConfig.ShowPreviousFrameEvents), 176);
        CheckOffset<PceEventViewerConfig>(nameof(PceEventViewerConfig.SuperGrafxFilter), 240);
        CheckOffset<PceEventViewerConfig>(nameof(PceEventViewerConfig.ShowPreviousFrameEvents), 244);
        CheckOffset<NesPpuStatePrefix>(nameof(NesPpuStatePrefix.Scanline), 20);
        CheckOffset<NesPpuStatePrefix>(nameof(NesPpuStatePrefix.Cycle), 24);
        CheckOffset<NesPpuStatePrefix>(nameof(NesPpuStatePrefix.FrameCount), 28);
        CheckOffset<PceVdcStatePrefix>(nameof(PceVdcStatePrefix.HorizontalClock), 4);
        CheckOffset<PceVdcStatePrefix>(nameof(PceVdcStatePrefix.Scanline), 6);
        CheckOffset<AddressInfo>(nameof(AddressInfo.Address), 0);
        CheckOffset<AddressInfo>(nameof(AddressInfo.Type), 4);
    }

    internal static void CheckSize<T>(int expected) where T : struct
    {
        int actual = Marshal.SizeOf<T>();
        if (actual != expected) throw new InvalidOperationException($"{typeof(T).Name} size {actual}, expected {expected}");
    }

    internal static void CheckOffset<T>(string field, int expected) where T : struct
    {
        int actual = Marshal.OffsetOf<T>(field).ToInt32();
        if (actual != expected) throw new InvalidOperationException($"{typeof(T).Name}.{field} offset {actual}, expected {expected}");
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct LegacyDebugEventInfo
{
    public MemoryOperationInfo Operation;
    public DebugEventType Type;
    public uint ProgramCounter;
    public short Scanline;
    public ushort Cycle;
    public short BreakpointId;
    public sbyte DmaChannel;
    public DmaChannelConfig DmaChannelInfo;
    public EventFlags Flags;
    public int RegisterId;
    public MemoryOperationInfo TargetMemory;
    public uint Color;
}

internal static class Native
{
    private const string Dll = "MesenCore.dll";
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void NotificationCallback(int type, IntPtr parameter);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void InitializeEmu(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string homeFolder, IntPtr windowHandle, IntPtr viewerHandle,
        [MarshalAs(UnmanagedType.I1)] bool softwareRenderer, [MarshalAs(UnmanagedType.I1)] bool noAudio,
        [MarshalAs(UnmanagedType.I1)] bool noVideo, [MarshalAs(UnmanagedType.I1)] bool noInput);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void InitDll();
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool LoadRom(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filename, IntPtr patchFile);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void InitializeDebugger();
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void ReleaseDebugger();
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool IsExecutionStopped();
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void ResumeExecution();
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void Step(CpuType cpuType, uint count, int stepType);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void Pause();
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void Stop();
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void Release();
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern TimingInfo GetTimingInfo(CpuType cpuType);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern uint GetProgramCounter(CpuType cpuType, [MarshalAs(UnmanagedType.I1)] bool getInstPc);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern uint GetMemorySize(MemoryType type);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern byte GetMemoryValue(MemoryType type, uint address);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern AddressInfo GetAbsoluteAddress(AddressInfo relativeAddress);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void GetCpuState(IntPtr state, CpuType cpuType);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void GetPpuState(IntPtr state, CpuType cpuType);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern IntPtr RegisterNotificationCallback(NotificationCallback callback);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void UnregisterNotificationCallback(IntPtr listener);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void SetEventViewerConfig(CpuType cpuType, ref NesEventViewerConfig config);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, EntryPoint = "SetEventViewerConfig")] internal static extern void SetPceEventViewerConfig(CpuType cpuType, ref PceEventViewerConfig config);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern uint TakeEventSnapshot(CpuType cpuType, [MarshalAs(UnmanagedType.I1)] bool forAutoRefresh);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern uint GetDebugEventCount(CpuType cpuType);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void GetDebugEvents(CpuType cpuType, IntPtr records, ref uint count);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern int GetDebugEventRecordAbi(out uint version, out uint recordSize);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern int GetDebugEventsV2(
        CpuType cpuType, IntPtr records, ref uint count, uint expectedVersion, uint expectedRecordSize);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void ResetProfiler(CpuType cpuType);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] internal static extern void GetProfilerData(CpuType cpuType, IntPtr records, ref uint count);
}
