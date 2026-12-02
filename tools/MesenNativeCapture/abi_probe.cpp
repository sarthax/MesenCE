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
static_assert(sizeof(DebugEventInfo) == 80);
static_assert(sizeof(ProfiledFunction) == 56);
static_assert(sizeof(EventViewerCategoryCfg) == 8);
static_assert(sizeof(NesEventViewerConfig) == 180);
static_assert(sizeof(PceEventViewerConfig) == 248);
static_assert(sizeof(TimingInfo) == 40);
static_assert(sizeof(NesCpuState) == 24);
static_assert(sizeof(PceCpuState) == 16);
static_assert(sizeof(NesPpuState) <= 4096);
static_assert(sizeof(PceVideoState) <= 4096);
static_assert(offsetof(DebugEventInfo, Type) == 16);
static_assert(offsetof(DebugEventInfo, DmaChannelInfo) == 32);
static_assert(offsetof(DebugEventInfo, Flags) == 52);
static_assert(offsetof(DebugEventInfo, TargetMemory) == 60);
static_assert(offsetof(DebugEventInfo, Color) == 76);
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
