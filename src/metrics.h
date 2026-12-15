#pragma once

#include "test_plan.h"

namespace vram {
struct Adapter;
enum class BandwidthSource : u32 { unavailable, windows, nvidia, amd };
enum class ProcessorSource : u32 { unavailable, simd, cuda };
enum class ClockSource : u32 { unavailable, windows, amdOverdriveN, amdOverdrive5, nvml };

// Blittable Windows x64 layouts shared with gui/Engine.cs. A zero reading
// means that the driver did not provide that metric.
struct Specifications {
    u32 processors = 0;
    ProcessorSource source{};
    u64 bandwidth = 0; // bytes per second
    BandwidthSource bandwidthSource{};
    u32 busWidth = 0;
    double maxFp32 = 0; // stable, driver-reported maximum or reference clock baseline
};

// Windows specifies Hz. Reject tiny nonzero values and sentinel readings
// instead of guessing their units or feeding them to the FP32 calculation.
constexpr bool validGpuClock(u64 hz) {
    return hz >= 10000000 && hz <= 10000000000ull && hz != UINT32_MAX;
}

// One FP32 fused multiply-add (two operations) per processor per cycle.
// This common baseline deliberately excludes dual-issue and matrix units.
constexpr double fp32Estimate(u32 processors, u64 clockHz) {
    return validGpuClock(clockHz) ? 2.0 * processors * double(clockHz) / 1e12 : 0;
}

struct Sensors {
    u64 clockHz = 0;
    double tflops = 0;
    int temperature = 0; // tenths of one degree Celsius
    ClockSource clockSource{};
    u64 memoryHz = 0;
    ClockSource memorySource{};

    constexpr bool tryClock(u32 processors, u64 hz, ClockSource source) {
        if (!validGpuClock(hz)) return false;
        clockHz = hz;
        clockSource = source;
        tflops = fp32Estimate(processors, hz);
        return true;
    }

    // The memory domain can report higher clocks than the core. Its
    // frequency has no part in FP32 or the static peak bandwidth figure.
    constexpr bool tryMemoryClock(u64 hz, ClockSource source) {
        if (hz < 10000000 || hz >= 100000000000ull || hz == UINT32_MAX) return false;
        memoryHz = hz;
        memorySource = source;
        return true;
    }
};

constexpr u64 ddrBandwidth(u32 clockMHz, u32 busBits) {
    return u64(clockMHz) * 1000000 * 2 * busBits / 8;
}

Specifications specifications(const Adapter& card);
struct WindowsClocks { u64 coreHz = 0, memoryHz = 0; };
Sensors sampleSensors(u64 id, u32 processors, WindowsClocks* raw = nullptr);
} // namespace vram
