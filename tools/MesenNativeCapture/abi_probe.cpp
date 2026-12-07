#include <cstddef>
#include "Core/Debugger/BaseEventManager.h"
#include "Core/Debugger/Profiler.h"
#include "Core/NES/Debugger/NesEventManager.h"
#include "Core/PCE/Debugger/PceEventManager.h"
#include "Core/Shared/TimingInfo.h"
#include "Core/NES/NesTypes.h"
#include "Core/PCE/PceTypes.h"

static_assert(sizeof(bool) == 1);
static_assert(sizeof(CpuType) == 1);
static_assert(sizeof(MemoryType) == 4);
static_assert(sizeof(DebugEventType) == 4);
static_assert(sizeof(EventFlags) == 4);
static_assert(sizeof(MemoryOperationInfo) == 16);
static_assert(sizeof(DmaChannelConfig) == 20);
static_assert(sizeof(LegacyDebugEventInfo) == 80);
static_assert(sizeof(DebugEventInfo) == 88);
static_assert(sizeof(ProfiledFunction) == 56);
static_assert(sizeof(EventViewerCategoryCfg) == 8);
static_assert(sizeof(NesEventViewerConfig) == 180);
static_assert(sizeof(PceEventViewerConfig) == 248);
static_assert(sizeof(TimingInfo) == 40);
static_assert(sizeof(NesCpuState) == 24);
static_assert(sizeof(PceCpuState) == 16);
static_assert(sizeof(NesPpuState) <= 4096);
static_assert(sizeof(PceVideoState) <= 4096);
static_assert(offsetof(LegacyDebugEventInfo, Type) == 16);
static_assert(offsetof(LegacyDebugEventInfo, ProgramCounter) == 20);
static_assert(offsetof(LegacyDebugEventInfo, Scanline) == 24);
static_assert(offsetof(LegacyDebugEventInfo, Cycle) == 26);
static_assert(offsetof(LegacyDebugEventInfo, BreakpointId) == 28);
static_assert(offsetof(LegacyDebugEventInfo, DmaChannel) == 30);
static_assert(offsetof(LegacyDebugEventInfo, DmaChannelInfo) == 32);
static_assert(offsetof(LegacyDebugEventInfo, Flags) == 52);
static_assert(offsetof(LegacyDebugEventInfo, RegisterId) == 56);
static_assert(offsetof(LegacyDebugEventInfo, TargetMemory) == 60);
static_assert(offsetof(LegacyDebugEventInfo, Color) == 76);
static_assert(offsetof(DebugEventInfo, Type) == 16);
static_assert(offsetof(DebugEventInfo, DmaChannelInfo) == 32);
static_assert(offsetof(DebugEventInfo, Flags) == 52);
static_assert(offsetof(DebugEventInfo, TargetMemory) == 60);
static_assert(offsetof(DebugEventInfo, Color) == 76);
static_assert(offsetof(DebugEventInfo, EventFrameIdentity) == 80);
static_assert(offsetof(DebugEventInfo, FrameIdentityStatus) == 84);
static_assert(offsetof(ProfiledFunction, Address) == 40);
static_assert(offsetof(NesEventViewerConfig, ShowPreviousFrameEvents) == 176);
static_assert(offsetof(PceEventViewerConfig, SuperGrafxFilter) == 240);
static_assert(offsetof(PceEventViewerConfig, ShowPreviousFrameEvents) == 244);
static_assert(offsetof(NesCpuState, CycleCount) == 0);
static_assert(offsetof(PceCpuState, CycleCount) == 0);
static_assert(offsetof(NesCpuState, PC) == 8);
static_assert(sizeof(NesCpuState::PC) == 2);
static_assert(offsetof(NesCpuState, SP) == 10);
static_assert(offsetof(NesCpuState, A) == 11);
static_assert(offsetof(PceCpuState, PC) == 8);
static_assert(sizeof(PceCpuState::PC) == 2);
static_assert(offsetof(PceCpuState, SP) == 10);
static_assert(offsetof(PceCpuState, A) == 11);
static_assert(offsetof(NesPpuState, Scanline) == 20);
static_assert(offsetof(NesPpuState, Cycle) == 24);
static_assert(offsetof(NesPpuState, FrameCount) == 28);
static_assert(offsetof(PceVideoState, Vdc.FrameCount) == 0);
static_assert(offsetof(PceVideoState, Vdc.HClock) == 4);
static_assert(offsetof(PceVideoState, Vdc.Scanline) == 6);

static_assert((int)MemoryType::None == 92);
static_assert((int)StepType::PpuFrame == 6);
