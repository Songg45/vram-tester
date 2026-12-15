#pragma once

#include "test_plan.h"
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <atomic>
#include <functional>
#include <stdexcept>

namespace vram {
using Microsoft::WRL::ComPtr;
using Buffer = ComPtr<ID3D12Resource>;

struct Adapter {
    u32 index;
    std::string name;
    u64 dedicated;
    ComPtr<IDXGIAdapter3> dxgi;
    u32 lanes = 0;
};

std::vector<Adapter> enumerate(bool debug);
DXGI_QUERY_VIDEO_MEMORY_INFO localMemory(const Adapter& gpu);
inline std::atomic<bool> cancelled = false;
inline void checkStop() {
    if (cancelled.load()) throw std::runtime_error("Cancelled by user");
}

struct Checks {
    Tally gpu;
    Tally cpu;
};

// Notifications are synchronous on the worker thread, after the corresponding
// fence completes. A verification includes both checkers for just this range.
enum class Phase : u32 { allocated, written, verified };
using Observe = std::function<void(Phase, u64, u32, const Checks&)>;

class Tester {
public:
    Tester(const Adapter& gpu, bool debug);
    Tester(const Tester&) = delete;
    Tester& operator=(const Tester&) = delete;
    ~Tester();

    u64 allocate(u64 requested, u64 reserve);
    void fill(const Pattern& pattern);
    Checks verify(const Pattern& pattern, bool readBack);
    void injectFaults(const Pattern& pattern);
    void checkState() const;
    Observe observe;

private:
    struct Chunk {
        Buffer data;
        u64 offset;
        u32 bytes;
    };

    const Adapter& adapter;
    ComPtr<ID3D12Device3> device;
    ComPtr<ID3D12InfoQueue> diagnostics;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> commands;
    ComPtr<ID3D12Fence> fence;
    u64 timeline = 0;
    HANDLE event = nullptr;
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> writer, reader;
    Buffer upload, summary, readback;
    std::vector<Chunk> chunks;

    Buffer buffer(u64 bytes, D3D12_HEAP_TYPE heap, bool defer = false);
    void wait();
    void begin(ID3D12PipelineState* pipeline);
    void dispatch(const Chunk& chunk, const Pattern& pattern);
    void submit();
};
} // namespace vram
