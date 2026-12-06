#pragma once
#include <cstddef>
#include "pch.h"
#include "Debugger/DebugTypes.h"
#include "Shared/SettingTypes.h"
#include "Utilities/SimpleLock.h"
#include "SNES/DmaControllerTypes.h"

enum class EventFlags
{
	PreviousFrame = 1 << 0,
	RegFirstWrite = 1 << 1,
	RegSecondWrite = 1 << 2,
	WithTargetMemory = 1 << 3,
	SmsVdpPaletteWrite = 1 << 4,
	ReadWriteOp = 1 << 5,
};

struct DebugEventInfo
{
	MemoryOperationInfo Operation;
	DebugEventType Type;
	uint32_t ProgramCounter;
	int16_t Scanline;
	uint16_t Cycle;
	int16_t BreakpointId = -1;
	int8_t DmaChannel = -1;
	DmaChannelConfig DmaChannelInfo;
	uint32_t Flags;
	int32_t RegisterId = -1;
	MemoryOperationInfo TargetMemory;
	uint32_t Color = 0;
	uint32_t EventFrameIdentity = 0;
	enum class EventFrameIdentityStatus : uint8_t { Unavailable = 0, Measured = 1 };
	EventFrameIdentityStatus FrameIdentityStatus = EventFrameIdentityStatus::Unavailable;
};

// Stable v1 interop projection. Keep its layout unchanged while DebugEventInfo
// grows for versioned event retrieval.
struct LegacyDebugEventInfo
{
	MemoryOperationInfo Operation;
	DebugEventType Type;
	uint32_t ProgramCounter;
	int16_t Scanline;
	uint16_t Cycle;
	int16_t BreakpointId = -1;
	int8_t DmaChannel = -1;
	DmaChannelConfig DmaChannelInfo;
	uint32_t Flags;
	int32_t RegisterId = -1;
	MemoryOperationInfo TargetMemory;
	uint32_t Color = 0;
};

static_assert(sizeof(LegacyDebugEventInfo) == 80);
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
static_assert(offsetof(DebugEventInfo, EventFrameIdentity) == 80);
static_assert(offsetof(DebugEventInfo, FrameIdentityStatus) == 84);
static_assert(sizeof(DebugEventInfo) == 88);

inline LegacyDebugEventInfo ToLegacyDebugEventInfo(const DebugEventInfo& evt)
{
	LegacyDebugEventInfo legacy = {};
	legacy.Operation = evt.Operation;
	legacy.Type = evt.Type;
	legacy.ProgramCounter = evt.ProgramCounter;
	legacy.Scanline = evt.Scanline;
	legacy.Cycle = evt.Cycle;
	legacy.BreakpointId = evt.BreakpointId;
	legacy.DmaChannel = evt.DmaChannel;
	legacy.DmaChannelInfo = evt.DmaChannelInfo;
	legacy.Flags = evt.Flags;
	legacy.RegisterId = evt.RegisterId;
	legacy.TargetMemory = evt.TargetMemory;
	legacy.Color = evt.Color;
	return legacy;
}

struct EventViewerCategoryCfg
{
	bool Visible;
	uint32_t Color;
};

struct BaseEventViewerConfig
{
};

class BaseEventManager
{
protected:
	vector<DebugEventInfo> _debugEvents;
	vector<DebugEventInfo> _prevDebugEvents;
	vector<DebugEventInfo> _sentEvents;

	vector<DebugEventInfo> _snapshotCurrentFrame;
	vector<DebugEventInfo> _snapshotPrevFrame;
	int16_t _snapshotScanline = -1;
	int16_t _snapshotScanlineOffset = 0;
	uint16_t _snapshotCycle = 0;
	bool _forAutoRefresh = false;
	SimpleLock _lock;

	virtual bool ShowPreviousFrameEvents() = 0;

	void FilterEvents();
	void DrawDot(uint32_t x, uint32_t y, uint32_t color, bool drawBackground, uint32_t* buffer);
	virtual int GetScanlineOffset() { return 0; }

	void DrawLine(uint32_t* buffer, FrameInfo size, uint32_t color, uint32_t row);
	void DrawEvents(uint32_t* buffer, FrameInfo size);

	virtual void ConvertScanlineCycleToRowColumn(int32_t& x, int32_t& y) = 0;
	virtual void DrawScreen(uint32_t* buffer) = 0;
	void DrawEvent(DebugEventInfo& evt, bool drawBackground, uint32_t* buffer);

public:
	virtual ~BaseEventManager() {}

	virtual void SetConfiguration(BaseEventViewerConfig& config) = 0;

	virtual void AddEvent(DebugEventType type, MemoryOperationInfo& operation, int32_t breakpointId = -1) = 0;
	virtual void AddEvent(DebugEventType type) = 0;

	void GetEvents(DebugEventInfo* eventArray, uint32_t& maxEventCount);
	void GetLegacyEvents(LegacyDebugEventInfo* eventArray, uint32_t& maxEventCount);
	uint32_t GetEventCount();
	virtual void ClearFrameEvents();

	virtual EventViewerCategoryCfg GetEventConfig(DebugEventInfo& evt) = 0;

	virtual uint32_t TakeEventSnapshot(bool forAutoRefresh) = 0;
	virtual FrameInfo GetDisplayBufferSize() = 0;
	virtual DebugEventInfo GetEvent(uint16_t scanline, uint16_t cycle) = 0;

	void GetDisplayBuffer(uint32_t* buffer, uint32_t bufferSize);
};
