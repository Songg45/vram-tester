#include "test_plan.h"
#include "metrics.h"
#include "amd_metrics.h"
#include <iostream>

using namespace vram;

#define REQUIRE(expr) do { if (!(expr)) { std::cerr << #expr << " failed\n"; return 1; } } while (false)

int main() {
    REQUIRE(ddrBandwidth(8001, 128) == 256032000000ull);
    REQUIRE(ddrBandwidth(0, 128) == 0);
    REQUIRE(ddrBandwidth(1000, 0) == 0);
    REQUIRE(fp32Estimate(3072, 2500000000ull) == 15.36);
    REQUIRE(fp32Estimate(0, 2500000000ull) == 0);
    REQUIRE(fp32Estimate(4096, 0) == 0);
    REQUIRE(fp32Estimate(2304, 134000) == 0);
    Sensors sample{};
    sample.temperature = 535;
    for (u64 invalid : {0ull, 1ull, 300ull, 30000ull, 134000ull, 300000ull, 1340000ull, 0xffffffffull, ~0ull})
        REQUIRE(!sample.tryClock(2304, invalid, ClockSource::windows));
    REQUIRE(!sample.clockHz && !sample.tflops && sample.clockSource == ClockSource::unavailable);

    // Driver-free regression for both ADL clock queries and their 10 kHz units.
    struct Radeon {
        int odN, od5, error = 0, legacyCalls = 0;
        int memoryN = 40000, memory5 = 150000;
    } gpu{134000, 30000};
    adl::ClockQueries clocks{
        [](void* ctx, int index, adl::PerformanceStatus* data) {
            auto& g = *static_cast<Radeon*>(ctx);
            data->coreClock = g.odN;
            data->memoryClock = g.memoryN;
            return index == 7 ? g.error : -1;
        },
        [](void* ctx, int index, adl::Activity* data) {
            auto& g = *static_cast<Radeon*>(ctx);
            ++g.legacyCalls;
            if (index != 7 || data->size != sizeof(*data)) return -1;
            data->engineClock = g.od5;
            data->memoryClock = g.memory5;
            return 0;
        }
    };
    clocks.fillMissing(&gpu, 7, 2304, sample);
    REQUIRE(sample.clockHz == 1340000000 && sample.tflops == 6.17472);
    REQUIRE(sample.memoryHz == 400000000 && sample.memorySource == ClockSource::amdOverdriveN);
    REQUIRE(sample.clockSource == ClockSource::amdOverdriveN && !gpu.legacyCalls && sample.temperature == 535);
    sample = {};
    gpu.error = -1;
    clocks.fillMissing(&gpu, 7, 2048, sample);
    REQUIRE(sample.clockHz == 300000000 && sample.tflops == 1.2288 && sample.clockSource == ClockSource::amdOverdrive5);
    REQUIRE(sample.memoryHz == 1500000000 && sample.memorySource == ClockSource::amdOverdrive5);
    sample = {};
    gpu.error = gpu.odN = 0;
    clocks.fillMissing(&gpu, 7, 2304, sample);
    REQUIRE(sample.clockHz == 300000000 && sample.memoryHz == 400000000 && gpu.legacyCalls == 2);
    sample = {};
    REQUIRE(sample.tryClock(2048, 1206000000, ClockSource::windows));
    gpu.memoryN = 0;
    clocks.fillMissing(&gpu, 7, 2048, sample);
    REQUIRE(sample.clockHz == 1206000000 && sample.tflops == 4.939776 && sample.clockSource == ClockSource::windows);
    REQUIRE(sample.memoryHz == 1500000000 && sample.memorySource == ClockSource::amdOverdrive5);
    sample = {};
    REQUIRE(sample.tryMemoryClock(400000000, ClockSource::windows));
    gpu.odN = 120600;
    clocks.fillMissing(&gpu, 7, 2048, sample);
    REQUIRE(sample.memoryHz == 400000000 && sample.memorySource == ClockSource::windows);
    REQUIRE(sample.clockHz == 1206000000 && sample.clockSource == ClockSource::amdOverdriveN);
    sample = {};
    clocks.performance = nullptr;
    clocks.fillMissing(&gpu, 7, 0, sample);
    REQUIRE(sample.clockHz == 300000000 && !sample.tflops && sample.memoryHz == 1500000000);
    sample = {};
    clocks.fillMissing(&gpu, 3, 2304, sample);
    REQUIRE(!sample.clockHz && !sample.memoryHz);
    gpu.od5 = -1;
    clocks.fillMissing(&gpu, 7, 2304, sample);
    REQUIRE(!sample.clockHz && !sample.tflops && sample.memoryHz == 1500000000);
    sample = {};
    clocks.activity = nullptr;
    clocks.fillMissing(&gpu, 7, 2304, sample);
    REQUIRE(!sample.clockHz && !sample.tflops && !sample.memoryHz);
    for (u64 invalid : {0ull, 400000ull, 1500000ull, 0xffffffffull, ~0ull})
        REQUIRE(!sample.tryMemoryClock(invalid, ClockSource::windows));
    REQUIRE(sample.tryMemoryClock(12001000000ull, ClockSource::nvml));
    REQUIRE(sample.memorySource == ClockSource::nvml && sample.memoryHz == 12001000000ull && !sample.tflops);
    REQUIRE(sample.tryClock(3072, 2250000000, ClockSource::windows) && sample.tflops == 13.824);
    const auto plan = patterns(1, false);
    REQUIRE(plan.size() == 74);
    REQUIRE(patterns(1, true).size() == 10);
    const u64 boundary = 1ull << 32;
    for (u64 word : {0ull, 1ull, boundary - 1, boundary, 7 * boundary + 19}) {
        for (size_t i = 0; i < 10; i += 2)
            REQUIRE(expected(plan[i], word) == ~expected(plan[i + 1], word));
        for (u32 bit = 0; bit < 32; ++bit) {
            REQUIRE(expected(plan[10 + bit], word) == (1u << bit));
            REQUIRE(expected(plan[42 + bit], word) == ~(1u << bit));
        }
        REQUIRE(expected(plan[8], word) != expected(patterns(2, true)[8], word));
        REQUIRE(expected(plan[8], word) != expected(plan[8], word + boundary));
    }
    REQUIRE(expected(plan[4], boundary - 1) == UINT32_MAX);
    REQUIRE(expected(plan[4], boundary) == 0);
    REQUIRE(expected(plan[6], boundary) == 1);
    REQUIRE(expected(plan[6], 1) == 0x10000u);
    auto shifted = plan[8];
    shifted.wordBias = boundary - 4;
    REQUIRE(expected(shifted, 4) == expected(plan[8], boundary));
    REQUIRE(available(100 * MiB, 80 * MiB, 11 * MiB, 7 * MiB) == 62 * MiB);
    REQUIRE(available(100 * MiB, 200 * MiB, 1, 0) == 99 * MiB);
    REQUIRE(available(100, 200, 101, 10) == 0);
    REQUIRE(available(100, 200, 50, 100) == 0);

    const u64 offset = 4 * boundary - 8;
    u32 data[4];
    for (u32 i = 0; i < 4; ++i) data[i] = expected(plan[8], offset / 4 + i);
    REQUIRE(compare(data, 4, offset, plan[8]).words == 0);
    data[2] ^= 0x80000001u;
    data[3] ^= ~0u;
    auto t = compare(data, 4, offset, plan[8]);
    REQUIRE(t.words == 2 && t.bits == 34);
    REQUIRE(t.sample.offset == 4 * boundary && t.sample.actual == data[2]);
    REQUIRE((t.sample.wanted ^ t.sample.actual) == 0x80000001u);
    t.add({UINT32_MAX, UINT32_MAX, {}});
    REQUIRE(t.words == boundary + 1 && t.bits == boundary + 33);
    REQUIRE(t.sample.offset == 4 * boundary);
    return 0;
}
