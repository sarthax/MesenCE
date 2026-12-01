#include <cstddef>
#include "Core/Debugger/BaseEventManager.h"
#include "Core/Debugger/Profiler.h"
#include "Core/NES/Debugger/NesEventManager.h"
#include "Core/PCE/Debugger/PceEventManager.h"
#include "Core/Shared/TimingInfo.h"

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
static_assert(offsetof(DebugEventInfo, Type) == 16);
static_assert(offsetof(DebugEventInfo, DmaChannelInfo) == 32);
static_assert(offsetof(DebugEventInfo, Flags) == 52);
static_assert(offsetof(DebugEventInfo, TargetMemory) == 60);
static_assert(offsetof(DebugEventInfo, Color) == 76);
static_assert(offsetof(ProfiledFunction, Address) == 40);
static_assert(offsetof(NesEventViewerConfig, ShowPreviousFrameEvents) == 176);
static_assert(offsetof(PceEventViewerConfig, SuperGrafxFilter) == 240);
static_assert(offsetof(PceEventViewerConfig, ShowPreviousFrameEvents) == 244);

static_assert((int)MemoryType::None == 92);
static_assert((int)StepType::PpuFrame == 6);
