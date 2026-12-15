#pragma once

#include "metrics.h"

namespace vram::adl {
// Windows ABI of ADLODNPerformanceStatus and ADLPMActivity.
struct PerformanceStatus {
    int coreClock, memoryClock, other[16];
};
struct Activity {
    int size, engineClock, memoryClock, other[7];
};
static_assert(sizeof(PerformanceStatus) == 72 && sizeof(Activity) == 40);

struct ClockQueries {
    int (*performance)(void*, int, PerformanceStatus*);
    int (*activity)(void*, int, Activity*);

    // Both Overdrive APIs use 10 kHz. Each can succeed with one counter
    // missing, so preserve valid readings independently within a sample.
    void fillMissing(void* context, int index, u32 processors, Sensors& result) const {
        auto accept = [&](int core, int memory, ClockSource source) {
            constexpr u64 unit = 10000;
            if (!result.clockHz && core > 0) result.tryClock(processors, u64(core) * unit, source);
            if (!result.memoryHz && memory > 0) result.tryMemoryClock(u64(memory) * unit, source);
        };
        PerformanceStatus status{};
        if (performance && performance(context, index, &status) == 0)
            accept(status.coreClock, status.memoryClock, ClockSource::amdOverdriveN);
        if (result.clockHz && result.memoryHz) return;

        Activity current{};
        current.size = sizeof current;
        if (activity && activity(context, index, &current) == 0)
            accept(current.engineClock, current.memoryClock, ClockSource::amdOverdrive5);
    }
};
} // namespace vram::adl
