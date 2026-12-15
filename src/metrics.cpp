#include "metrics.h"
#include "amd_metrics.h"
#include "gpu.h"
#include <winternl.h>
#include <d3dkmthk.h>
#include <cstdio>
#include <cstdlib>
#include <memory>

namespace vram {
namespace {
class DriverAdapter {
    D3DKMT_OPENADAPTERFROMLUID open{};
public:
    explicit DriverAdapter(LUID id) {
        open.AdapterLuid = id;
        if (D3DKMTOpenAdapterFromLuid(&open) != 0) open.hAdapter = 0;
    }
    DriverAdapter(const DriverAdapter&) = delete;
    DriverAdapter& operator=(const DriverAdapter&) = delete;
    ~DriverAdapter() {
        if (open.hAdapter) {
            D3DKMT_CLOSEADAPTER close{open.hAdapter};
            (void)D3DKMTCloseAdapter(&close);
        }
    }
    template<class T>
    bool query(KMTQUERYADAPTERINFOTYPE kind, T& data) const {
        D3DKMT_QUERYADAPTERINFO q{};
        q.hAdapter = open.hAdapter;
        q.Type = kind;
        q.pPrivateDriverData = &data;
        q.PrivateDriverDataSize = sizeof data;
        return open.hAdapter && D3DKMTQueryAdapterInfo(&q) == 0;
    }
    bool address(D3DKMT_ADAPTERADDRESS& pci) const {
        return query(KMTQAITYPE_ADAPTERADDRESS, pci) && pci.BusNumber <= 255 &&
               pci.DeviceNumber <= 31 && pci.FunctionNumber <= 7;
    }
};

// The vendor DLLs are optional driver components. Never search the current
// directory for a driver.
class Library {
    HMODULE handle;
public:
    explicit Library(const wchar_t* name) : handle(LoadLibraryExW(name, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32)) {}
    Library(const Library&) = delete;
    Library& operator=(const Library&) = delete;
    ~Library() { if (handle) FreeLibrary(handle); }
    template<class... Args>
    auto function(const char* name) const {
        using Fn = int (*)(Args...);
        return handle ? std::bit_cast<Fn>(GetProcAddress(handle, name)) : nullptr;
    }
};

constexpr int nvmlMemoryClock = 2; // NVML_CLOCK_MEM

template<class Query>
void withNvidiaDevice(D3DKMT_ADAPTERADDRESS pci, Query query) {
    Library lib(L"nvml.dll");
    auto init = lib.function<>("nvmlInit_v2");
    auto shutdown = lib.function<>("nvmlShutdown");
    auto find = lib.function<const char*, void**>("nvmlDeviceGetHandleByPciBusId_v2");
    if (!init || !shutdown || !find || init() != 0) return;
    char address[32]{};
    sprintf_s(address, "0000:%02X:%02X.%X", pci.BusNumber, pci.DeviceNumber, pci.FunctionNumber);
    void* device = nullptr;
    if (find(address, &device) == 0) query(lib, device);
    shutdown();
}

void nvidiaInfo(D3DKMT_ADAPTERADDRESS pci, Specifications& info) {
    withNvidiaDevice(pci, [&](const Library& lib, void* device) {
        auto cores = lib.function<void*, u32*>("nvmlDeviceGetNumGpuCores");
        auto bus = lib.function<void*, u32*>("nvmlDeviceGetMemoryBusWidth");
        auto clock = lib.function<void*, int, u32*>("nvmlDeviceGetMaxClockInfo");
        u32 processors = 0, width = 0, mhz = 0;
        if (cores && cores(device, &processors) == 0 && processors) {
            info.processors = processors;
            info.source = ProcessorSource::cuda;
        }
        if (bus && bus(device, &width) == 0 && width && width <= 16384) info.busWidth = width;
        if (!info.bandwidth && info.busWidth && clock && clock(device, nvmlMemoryClock, &mhz) == 0 &&
            mhz && mhz < 100000) {
            info.bandwidth = ddrBandwidth(mhz, info.busWidth);
            info.bandwidthSource = BandwidthSource::nvidia;
        }
    });
}

// AMD Display Library Windows ABI for AdapterInfo and ADLMemoryInfo2.
// ADL adapter indices need not match DXGI enumeration order.
struct AdlAdapter {
    int size, index;
    char udid[256];
    int bus, device, function, vendor;
    char name[256], display[256];
    int present, exists;
    char driver[256], driverExt[256], pnp[256];
    int displayIndex;
};
struct AdlMemory {
    int64_t bytes;
    char type[256];
    int64_t megabytesPerSecond, shared, invisible, visible;
};
static_assert(sizeof(AdlAdapter) == 1572 && sizeof(AdlMemory) == 296);

void* adlAllocate(int size) { return size > 0 ? std::malloc(size_t(size)) : nullptr; }

template<class Query>
void withAmdAdapter(D3DKMT_ADAPTERADDRESS pci, Query query) {
    Library lib(L"atiadlxx.dll");
    auto create = lib.function<decltype(&adlAllocate), int, void**>("ADL2_Main_Control_Create");
    auto destroy = lib.function<void*>("ADL2_Main_Control_Destroy");
    auto count = lib.function<void*, int*>("ADL2_Adapter_NumberOfAdapters_Get");
    auto list = lib.function<void*, AdlAdapter*, int>("ADL2_Adapter_AdapterInfo_Get");
    if (!create || !destroy || !count || !list) return;
    void* context = nullptr;
    if (create(adlAllocate, 1, &context) != 0) return;
    int n = 0;
    if (count(context, &n) == 0 && n > 0 && n <= 1024) {
        std::unique_ptr<AdlAdapter[]> adapters(new (std::nothrow) AdlAdapter[n]{});
        if (adapters) {
            for (int i = 0; i < n; ++i) adapters[i].size = sizeof(AdlAdapter);
            if (list(context, adapters.get(), n * int(sizeof(AdlAdapter))) == 0) {
                for (int i = 0; i < n; ++i) {
                    const auto& a = adapters[i];
                    if (a.bus != int(pci.BusNumber) || a.device != int(pci.DeviceNumber) ||
                        a.function != int(pci.FunctionNumber)) continue;
                    if (query(lib, context, a.index)) break;
                }
            }
        }
    }
    destroy(context);
}

void amdInfo(D3DKMT_ADAPTERADDRESS pci, Specifications& info) {
    withAmdAdapter(pci, [&](const Library& lib, void* context, int index) {
        if (!info.bandwidth) {
            auto memory = lib.function<void*, int, AdlMemory*>("ADL2_Adapter_MemoryInfo2_Get");
            AdlMemory data{};
            if (memory && memory(context, index, &data) == 0 && data.megabytesPerSecond > 0 &&
                data.megabytesPerSecond < 100000000) {
                info.bandwidth = u64(data.megabytesPerSecond) * 1000000;
                info.bandwidthSource = BandwidthSource::amd;
            }
        }
        if (info.processors && !info.maxFp32) {
            // AMD's information-center clock is in MHz. Use it for the
            // estimator only, never as a measurement of the active clock.
            auto reference = lib.function<void*, int, int*, int*>("ADL2_Adapter_ObservedClockInfo_Get");
            int coreMHz = 0, memoryMHz = 0;
            if (reference && reference(context, index, &coreMHz, &memoryMHz) == 0 && coreMHz > 0)
                info.maxFp32 = fp32Estimate(info.processors, u64(coreMHz) * 1000000);
        }
        return info.bandwidth && (info.maxFp32 || !info.processors);
    });
}

void fillMissingClocks(const DriverAdapter& driver, u32 processors, Sensors& result) {
    D3DKMT_ADAPTERADDRESS pci{};
    if (!driver.address(pci)) return;
    D3DKMT_QUERY_DEVICE_IDS ids{};
    const u32 vendor = driver.query(KMTQAITYPE_PHYSICALADAPTERDEVICEIDS, ids) ? ids.DeviceIds.VendorID : 0;
    if (!result.memoryHz && (!vendor || vendor == 0x10de)) {
        withNvidiaDevice(pci, [&](const Library& lib, void* device) {
            auto current = lib.function<void*, int, u32*>("nvmlDeviceGetClockInfo");
            u32 mhz = 0;
            if (current && current(device, nvmlMemoryClock, &mhz) == 0)
                result.tryMemoryClock(u64(mhz) * 1000000, ClockSource::nvml);
        });
    }
    if ((vendor && vendor != 0x1002) || (result.clockHz && result.memoryHz)) return;
    withAmdAdapter(pci, [&](const Library& lib, void* context, int index) {
        adl::ClockQueries clocks{
            lib.function<void*, int, adl::PerformanceStatus*>("ADL2_OverdriveN_PerformanceStatus_Get"),
            lib.function<void*, int, adl::Activity*>("ADL2_Overdrive5_CurrentActivity_Get")
        };
        clocks.fillMissing(context, index, processors, result);
        return result.clockHz && result.memoryHz;
    });
}
} // namespace

Specifications specifications(const Adapter& card) {
    Specifications info;
    if (card.lanes && card.lanes != UINT32_MAX) {
        info.processors = card.lanes;
        info.source = ProcessorSource::simd;
    }
    DXGI_ADAPTER_DESC1 desc{};
    if (FAILED(card.dxgi->GetDesc1(&desc))) return info;
    DriverAdapter driver(desc.AdapterLuid);
    D3DKMT_ADAPTER_PERFDATACAPS caps{};
    if (driver.query(KMTQAITYPE_ADAPTERPERFDATA_CAPS, caps) && caps.MaxMemoryBandwidth &&
        caps.MaxMemoryBandwidth != UINT64_MAX) {
        info.bandwidth = caps.MaxMemoryBandwidth;
        info.bandwidthSource = BandwidthSource::windows;
    }
    D3DKMT_NODE_PERFDATA node{};
    const bool haveNode = driver.query(KMTQAITYPE_NODEPERFDATA, node);
    D3DKMT_ADAPTERADDRESS pci{};
    const bool haveAddress = driver.address(pci);
    if (haveAddress && desc.VendorId == 0x10de) nvidiaInfo(pci, info);
    if (haveNode) info.maxFp32 = fp32Estimate(info.processors, node.MaxFrequency);
    if (haveAddress && desc.VendorId == 0x1002 && (!info.bandwidth || (info.processors && !info.maxFp32)))
        amdInfo(pci, info);
    return info;
}

Sensors sampleSensors(u64 id, u32 processors, WindowsClocks* raw) {
    Sensors result;
    DriverAdapter driver(std::bit_cast<LUID>(id));
    D3DKMT_ADAPTER_PERFDATA adapter{};
    const bool haveAdapter = driver.query(KMTQAITYPE_ADAPTERPERFDATA, adapter);
    if (haveAdapter) {
        if (adapter.Temperature <= 2000) result.temperature = int(adapter.Temperature);
        result.tryMemoryClock(adapter.MemoryFrequency, ClockSource::windows);
    }
    D3DKMT_NODE_PERFDATA node{}; // Primary GPU engine on the selected adapter
    const u64 hz = driver.query(KMTQAITYPE_NODEPERFDATA, node) ? node.Frequency : 0;
    if (raw) *raw = {hz, haveAdapter ? adapter.MemoryFrequency : 0};
    result.tryClock(processors, hz, ClockSource::windows);
    if (!result.clockHz || !result.memoryHz) fillMissingClocks(driver, processors, result);
    return result;
}
} // namespace vram
