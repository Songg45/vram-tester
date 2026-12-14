#include "gpu.h"
#include <winternl.h>
#include <d3dkmthk.h>
#include <cstring>
#include <type_traits>

// Windows x64 ABI shared with gui/Engine.cs. No COM interfaces or owning
// pointers cross the boundary. The desktop app serializes runs.
namespace {
using namespace vram;
using Listed = void (*)(u64 luid, u32 index, const wchar_t* name, u64 dedicated, u64 budget);
using Update = void (*)(u32 phase, u64 offset, u32 size, const Checks* delta);
using PatternStart = void (*)(u32 pass, u32 ordinal, u32 count, const char* name, int cpu);
static_assert(std::is_standard_layout_v<Checks> && sizeof(Checks) == 64 && sizeof(Tally) == 32);

u64 identity(const Adapter& card, DXGI_ADAPTER_DESC1& desc) {
    if (FAILED(card.dxgi->GetDesc1(&desc))) throw std::runtime_error("Cannot read GPU identity");
    return std::bit_cast<u64>(desc.AdapterLuid);
}

template<class F>
int guarded(char* error, F work) noexcept {
    try {
        return work();
    } catch (const std::exception& e) {
        strncpy_s(error, 512, e.what(), _TRUNCATE);
    } catch (...) {
        strcpy_s(error, 512, "Unexpected native engine error");
    }
    return 2;
}
} // namespace

#define EXPORT extern "C" __declspec(dllexport)

EXPORT int ListGpus(Listed emit, char* error) {
    return guarded(error, [&] {
        for (const auto& card : enumerate(false)) {
            DXGI_ADAPTER_DESC1 desc{};
            auto id = identity(card, desc);
            emit(id, card.index, desc.Description, card.dedicated, localMemory(card).Budget);
        }
        return 0;
    });
}

// WDDM exposes the main adapter sensor in tenths of a degree Celsius.
// Identify the card by LUID, including when the display order changes.
EXPORT int Temperature(u64 id) {
    D3DKMT_OPENADAPTERFROMLUID open{};
    open.AdapterLuid = std::bit_cast<LUID>(id);
    if (D3DKMTOpenAdapterFromLuid(&open) != 0) return -1;
    D3DKMT_ADAPTER_PERFDATA data{};
    D3DKMT_QUERYADAPTERINFO query{};
    query.hAdapter = open.hAdapter;
    query.Type = KMTQAITYPE_ADAPTERPERFDATA;
    query.pPrivateDriverData = &data;
    query.PrivateDriverDataSize = sizeof data;
    const auto result = D3DKMTQueryAdapterInfo(&query);
    D3DKMT_CLOSEADAPTER close{open.hAdapter};
    (void)D3DKMTCloseAdapter(&close);
    if (result || !data.Temperature || data.Temperature > 2000) return -1;
    return int(data.Temperature);
}

EXPORT void SetCancelled(int value) { cancelled.store(value != 0); }

EXPORT int RunTest(u64 id, u32 mode, u32 passes, u32 mib, u32 reserve, int cpuAll,
                   u32 holdMs, PatternStart start, Update emit, char* error) {
    const int result = guarded(error, [&] {
        const auto cards = enumerate(false);
        DXGI_ADAPTER_DESC1 desc{};
        auto card = std::find_if(cards.begin(), cards.end(),
            [&](const auto& a) { return identity(a, desc) == id; });
        if (card == cards.end()) throw std::runtime_error("GPU disconnected. Refresh the device list.");
        if (!passes || mode > 2) throw std::runtime_error("Invalid test configuration");
        checkStop();
        Tester tester(*card, false);
        tester.observe = [emit](Phase phase, u64 offset, u32 bytes, const Checks& result) {
            emit(u32(phase), offset, bytes, &result);
        };
        const bool inject = mode == 2;
        tester.allocate((inject ? 65 : mib) * MiB, reserve * MiB);
        if (inject) {
            const Pattern p{"Injected faults", Kind::mixed, 0x12345678u, 0, (1ull << 32) - MiB / 4};
            start(1, 1, 1, p.name.c_str(), 1);
            tester.fill(p);
            tester.injectFaults(p);
            const auto faults = tester.verify(p, true);
            tester.checkState();
            for (const auto& t : {faults.gpu, faults.cpu})
                if (t.words != 4 || t.bits != 38)
                    throw std::runtime_error("Expected 4 changed words and 38 changed bits per checker");
            return 0;
        }
        bool mismatch = false;
        for (u32 pass = 0; pass < passes; ++pass) {
            const auto plan = patterns(pass + 1, mode == 1);
            for (u32 i = 0; i < plan.size(); ++i) {
                const auto& p = plan[i];
                const bool cpu = cpuAll || p.kind == Kind::mixed;
                start(pass + 1, i + 1, u32(plan.size()), p.name.c_str(), cpu);
                tester.fill(p);
                for (u32 left = holdMs; left;) {
                    checkStop();
                    const auto step = std::min(50u, left);
                    Sleep(step);
                    left -= step;
                }
                const auto checks = tester.verify(p, cpu);
                mismatch |= checks.gpu.words || checks.cpu.words;
            }
            tester.checkState();
        }
        return mismatch ? 1 : 0;
    });
    return cancelled.load() ? 130 : result;
}
