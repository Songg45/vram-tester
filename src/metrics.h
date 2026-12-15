#pragma once

#include "test_plan.h"

namespace vram {
struct Adapter;
enum class BandwidthSource : u32 { unavailable, windows, nvidia, amd };
enum class ProcessorSource : u32 { unavailable, simd, cuda };

// Blittable Windows x64 layouts shared with gui/Engine.cs. A zero reading
// means that the driver did not provide that metric.
struct Specifications {
    u32 processors = 0;
    ProcessorSource source{};
    u64 bandwidth = 0; // bytes per second
    BandwidthSource bandwidthSource{};
    u32 busWidth = 0;
    double maxFp32 = 0; // stable, driver-reported maximum clock baseline for estimates
};

struct Sensors {
    u64 clockHz = 0;
    double tflops = 0;
    int temperature = 0; // tenths of one degree Celsius
};

constexpr u64 ddrBandwidth(u32 clockMHz, u32 busBits) {
    return u64(clockMHz) * 1000000 * 2 * busBits / 8;
}

// One FP32 fused multiply-add (two operations) per processor per cycle.
// This common baseline deliberately excludes dual-issue and matrix units.
constexpr double fp32Estimate(u32 processors, u64 clockHz) {
    return 2.0 * processors * double(clockHz) / 1e12;
}

Specifications specifications(const Adapter& card);
Sensors sampleSensors(u64 id, u32 processors);
} // namespace vram
