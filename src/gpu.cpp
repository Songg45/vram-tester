#include "gpu.h"
#include "Fill.h"
#include "Verify.h"
#include <cstring>
#include <format>
#include <iostream>

namespace vram {
namespace {
void check(HRESULT result, const char* action) {
    if (FAILED(result))
        throw std::runtime_error(std::format("{} failed (HRESULT 0x{:08X})", action, u32(result)));
}

std::string utf8(const wchar_t* name) {
    char text[512]{};
    if (!WideCharToMultiByte(CP_UTF8, 0, name, -1, text, sizeof text, nullptr, nullptr))
        throw std::runtime_error("Cannot read adapter name");
    return text;
}

// Must match Summary in memory.hlsl. Each dispatch has independent 32-bit
// counters, then the CPU accumulates results in 64 bits.
struct Summary {
    u32 checkedWords, badWords, badBits, sampleWord, wanted, actual;
};
static_assert(sizeof(Summary) == 24);
constexpr u32 dataOffset = 256;

void transition(ID3D12GraphicsCommandList* list, ID3D12Resource* resource,
                D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after) {
    D3D12_RESOURCE_BARRIER barrier{};
    barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    barrier.Transition = {resource, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, before, after};
    list->ResourceBarrier(1, &barrier);
}

void put(ID3D12Resource* resource, const void* bytes, SIZE_T size) {
    void* mapped = nullptr;
    const D3D12_RANGE noRead{0, 0};
    check(resource->Map(0, &noRead, &mapped), "Map upload");
    std::memcpy(mapped, bytes, size);
    D3D12_RANGE written{0, size};
    resource->Unmap(0, &written);
}
} // namespace

std::vector<Adapter> enumerate(bool debug) {
    if (debug) {
        ComPtr<ID3D12Debug> layer;
        check(D3D12GetDebugInterface(IID_PPV_ARGS(&layer)), "Load Direct3D debug layer");
        layer->EnableDebugLayer();
    }

    ComPtr<IDXGIFactory4> factory;
    check(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)), "Create DXGI factory");
    std::vector<Adapter> cards;
    for (UINT i = 0; ; ++i) {
        ComPtr<IDXGIAdapter1> base;
        HRESULT hr = factory->EnumAdapters1(i, &base);
        if (hr == DXGI_ERROR_NOT_FOUND) break;
        check(hr, "Enumerate adapters");
        DXGI_ADAPTER_DESC1 desc{};
        check(base->GetDesc1(&desc), "Get adapter description");
        if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) ||
            (desc.VendorId != 0x1002 && desc.VendorId != 0x10de)) continue;

        Adapter card{i, utf8(desc.Description), desc.DedicatedVideoMemory, {}};
        ComPtr<ID3D12Device3> probe;
        D3D12_FEATURE_DATA_ARCHITECTURE arch{};
        if (FAILED(base.As(&card.dxgi)) ||
            FAILED(D3D12CreateDevice(base.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&probe))) ||
            FAILED(probe->CheckFeatureSupport(D3D12_FEATURE_ARCHITECTURE, &arch, sizeof arch))) {
            std::cerr << "Skipping " << card.name << " (Direct3D 12 device unavailable)\n";
            continue;
        }
        if (arch.UMA || !card.dedicated || probe->GetNodeCount() != 1) {
            std::cerr << "Skipping " << card.name << " (shared memory or linked adapter)\n";
            continue;
        }
        D3D12_FEATURE_DATA_D3D12_OPTIONS1 options{};
        if (SUCCEEDED(probe->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS1, &options, sizeof options)))
            card.lanes = options.TotalLaneCount;
        cards.push_back(std::move(card));
    }
    return cards;
}

DXGI_QUERY_VIDEO_MEMORY_INFO localMemory(const Adapter& gpu) {
    DXGI_QUERY_VIDEO_MEMORY_INFO info{};
    check(gpu.dxgi->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info),
          "Read local video memory budget");
    return info;
}

Tester::Tester(const Adapter& gpu, bool debug) : adapter(gpu) {
    check(D3D12CreateDevice(gpu.dxgi.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device)),
          "Create Direct3D 12 device");
    if (debug) check(device.As(&diagnostics), "Read Direct3D diagnostic queue");
    D3D12_COMMAND_QUEUE_DESC desc{};
    desc.Type = D3D12_COMMAND_LIST_TYPE_COMPUTE;
    check(device->CreateCommandQueue(&desc, IID_PPV_ARGS(&queue)), "Create queue");
    check(device->CreateCommandAllocator(desc.Type, IID_PPV_ARGS(&allocator)), "Create allocator");
    check(device->CreateCommandList(0, desc.Type, allocator.Get(), nullptr,
                                    IID_PPV_ARGS(&commands)), "Create command list");
    check(commands->Close(), "Close empty command list");
    check(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)), "Create fence");

    D3D12_ROOT_PARAMETER args[3]{};
    args[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
    args[0].Constants = {0, 0, 5};
    args[1].ParameterType = args[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
    args[1].Descriptor = {0, 0};
    args[2].Descriptor = {1, 0};
    D3D12_ROOT_SIGNATURE_DESC layout{3, args};
    ComPtr<ID3DBlob> signature;
    check(D3D12SerializeRootSignature(&layout, D3D_ROOT_SIGNATURE_VERSION_1, &signature, nullptr),
          "Serialize root signature");
    check(device->CreateRootSignature(0, signature->GetBufferPointer(), signature->GetBufferSize(),
                                      IID_PPV_ARGS(&root)), "Create root signature");
    D3D12_COMPUTE_PIPELINE_STATE_DESC pipeline{};
    pipeline.pRootSignature = root.Get();
    pipeline.CS = {kFill, sizeof kFill};
    check(device->CreateComputePipelineState(&pipeline, IID_PPV_ARGS(&writer)), "Create fill shader");
    pipeline.CS = {kVerify, sizeof kVerify};
    check(device->CreateComputePipelineState(&pipeline, IID_PPV_ARGS(&reader)), "Create verify shader");

    summary = buffer(sizeof(Summary), D3D12_HEAP_TYPE_DEFAULT);
    upload = buffer(sizeof(Summary), D3D12_HEAP_TYPE_UPLOAD);
    readback = buffer(dataOffset + chunkSize, D3D12_HEAP_TYPE_READBACK);
    const Summary zero{};
    put(upload.Get(), &zero, sizeof zero);
    event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!event) throw std::runtime_error("Cannot create GPU completion event");
}

Tester::~Tester() {
    if (event) CloseHandle(event);
}

Buffer Tester::buffer(u64 bytes, D3D12_HEAP_TYPE heap, bool defer) {
    D3D12_HEAP_PROPERTIES props{};
    props.Type = heap;
    props.CreationNodeMask = props.VisibleNodeMask = 1;
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    desc.Width = bytes;
    desc.Height = desc.DepthOrArraySize = desc.MipLevels = 1;
    desc.SampleDesc.Count = 1;
    desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    auto state = D3D12_RESOURCE_STATE_COMMON;
    if (heap == D3D12_HEAP_TYPE_DEFAULT) desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    if (heap == D3D12_HEAP_TYPE_READBACK) state = D3D12_RESOURCE_STATE_COPY_DEST;
    if (heap == D3D12_HEAP_TYPE_UPLOAD) state = D3D12_RESOURCE_STATE_GENERIC_READ;

    Buffer resource;
    HRESULT hr = device->CreateCommittedResource(&props,
        defer ? D3D12_HEAP_FLAG_CREATE_NOT_RESIDENT : D3D12_HEAP_FLAG_NONE,
        &desc, state, nullptr, IID_PPV_ARGS(&resource));
    if (defer && hr == E_OUTOFMEMORY) return {};
    check(hr, "Create buffer");
    if (defer) {
        ID3D12Pageable* object = resource.Get();
        hr = device->EnqueueMakeResident(D3D12_RESIDENCY_FLAG_DENY_OVERBUDGET, 1,
                                          &object, fence.Get(), ++timeline);
        if (hr == E_OUTOFMEMORY) return {};
        check(hr, "Make test buffer resident");
        wait();
    }
    return resource;
}

u64 Tester::allocate(u64 requested, u64 reserve) {
    const auto headroom = [&] {
        const auto info = localMemory(adapter);
        return available(adapter.dedicated, info.Budget, info.CurrentUsage, reserve);
    };
    const u64 limit = headroom();
    if (!limit || requested > limit)
        throw std::runtime_error(std::format("Only {} MiB available within the current budget and reserve",
                                             limit / MiB));
    const u64 target = requested ? requested : limit;
    u64 total = 0;
    while (total < target) {
        checkStop();
        u64 size = std::min({target - total, chunkSize, headroom()});
        Buffer data;
        while (size >= MiB) {
            data = buffer(size, D3D12_HEAP_TYPE_DEFAULT, true);
            if (data) break;
            size = (size / MiB / 2) * MiB;
        }
        if (!data) break;
        chunks.push_back({std::move(data), total, u32(size)});
        if (observe) observe(Phase::allocated, total, u32(size), {});
        total += size;
    }
    if (!total || (requested && total != requested))
        throw std::runtime_error(std::format("Could only allocate {} of {} MiB", total / MiB, target / MiB));
    if (total < target)
        std::cerr << "Allocation stopped below the initial target of " << target / MiB << " MiB.\n";
    checkState();
    return total;
}

void Tester::checkState() const {
    if (chunks.empty()) throw std::runtime_error("No memory allocated for testing");
    if (diagnostics) {
        const auto count = diagnostics->GetNumStoredMessagesAllowedByRetrievalFilter();
        for (u64 i = 0; i < count; ++i) {
            SIZE_T size = 0;
            check(diagnostics->GetMessage(i, nullptr, &size), "Get debug message size");
            std::vector<char> storage(size);
            auto* message = reinterpret_cast<D3D12_MESSAGE*>(storage.data());
            check(diagnostics->GetMessage(i, message, &size), "Get debug message");
            if (message->Severity <= D3D12_MESSAGE_SEVERITY_ERROR)
                throw std::runtime_error(message->pDescription);
            if (message->Severity == D3D12_MESSAGE_SEVERITY_WARNING)
                std::cerr << "Direct3D warning: " << message->pDescription << '\n';
        }
        diagnostics->ClearStoredMessages();
    }
    const auto info = localMemory(adapter);
    if (info.CurrentUsage > info.Budget)
        throw std::runtime_error("Local video memory budget fell below usage. Retry with a smaller --mib");
    const u64 allocated = chunks.back().offset + chunks.back().bytes;
    if (info.CurrentUsage < allocated)
        throw std::runtime_error(std::format("DXGI reports only {} MiB local usage for {} MiB allocated",
                                             info.CurrentUsage / MiB, allocated / MiB));
}

void Tester::wait() {
    if (fence->GetCompletedValue() < timeline) {
        check(fence->SetEventOnCompletion(timeline, event), "Set GPU completion event");
        if (WaitForSingleObject(event, 30000) != WAIT_OBJECT_0)
            throw std::runtime_error("GPU wait timed out or failed");
    }
    const auto completed = fence->GetCompletedValue();
    if (completed == UINT64_MAX || completed < timeline) {
        check(device->GetDeviceRemovedReason(), "GPU removed or reset");
        throw std::runtime_error("GPU work did not complete");
    }
}

void Tester::begin(ID3D12PipelineState* pipeline) {
    checkStop();
    check(allocator->Reset(), "Reset command allocator");
    check(commands->Reset(allocator.Get(), pipeline), "Reset command list");
    if (pipeline) {
        commands->SetComputeRootSignature(root.Get());
        commands->SetComputeRootUnorderedAccessView(2, summary->GetGPUVirtualAddress());
    }
}

void Tester::dispatch(const Chunk& chunk, const Pattern& p) {
    const u64 base = chunk.offset / 4 + p.wordBias;
    const u32 args[]{u32(base), u32(base >> 32), u32(p.kind), p.value, p.invert};
    commands->SetComputeRoot32BitConstants(0, 5, args, 0);
    commands->SetComputeRootUnorderedAccessView(1, chunk.data->GetGPUVirtualAddress());
    commands->Dispatch(chunk.bytes / (4 * wordsPerGroup), 1, 1);
}

// Each submission is fenced before reuse. D3D12 buffers decay to COMMON
// between completed ExecuteCommandLists calls and promote on first access.
void Tester::submit() {
    check(commands->Close(), "Close GPU command list");
    ID3D12CommandList* lists[]{commands.Get()};
    queue->ExecuteCommandLists(1, lists);
    check(queue->Signal(fence.Get(), ++timeline), "Signal GPU fence");
    wait();
}

void Tester::fill(const Pattern& p) {
    checkState();
    for (const auto& chunk : chunks) {
        begin(writer.Get());
        dispatch(chunk, p);
        submit();
        if (observe) observe(Phase::written, chunk.offset, chunk.bytes, {});
    }
}

Checks Tester::verify(const Pattern& p, bool readBack) {
    checkState();
    Checks totals;
    for (const auto& chunk : chunks) {
        begin(reader.Get());
        commands->CopyBufferRegion(summary.Get(), 0, upload.Get(), 0, sizeof(Summary));
        transition(commands.Get(), summary.Get(), D3D12_RESOURCE_STATE_COPY_DEST,
                   D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        dispatch(chunk, p);
        transition(commands.Get(), summary.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                   D3D12_RESOURCE_STATE_COPY_SOURCE);
        commands->CopyBufferRegion(readback.Get(), 0, summary.Get(), 0, sizeof(Summary));
        if (readBack) {
            transition(commands.Get(), chunk.data.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                       D3D12_RESOURCE_STATE_COPY_SOURCE);
            commands->CopyBufferRegion(readback.Get(), dataOffset, chunk.data.Get(), 0, chunk.bytes);
        }
        submit();

        void* bytes = nullptr;
        D3D12_RANGE range{0, readBack ? dataOffset + chunk.bytes : sizeof(Summary)};
        check(readback->Map(0, &range, &bytes), "Map results");
        Summary s{};
        std::memcpy(&s, bytes, sizeof s);
        Checks result;
        if (readBack) {
            auto* words = static_cast<const u32*>(bytes) + dataOffset / 4;
            result.cpu = compare(words, chunk.bytes / 4, chunk.offset, p);
        }
        D3D12_RANGE noWrite{0, 0};
        readback->Unmap(0, &noWrite);

        if (s.checkedWords != chunk.bytes / 4 || s.badWords > s.checkedWords ||
            s.badBits < s.badWords || s.badBits > s.badWords * 32 ||
            (s.badWords && (s.sampleWord >= s.checkedWords || s.wanted == s.actual ||
                            s.wanted != expected(p, chunk.offset / 4 + s.sampleWord))))
            throw std::runtime_error("Incomplete or inconsistent GPU verification result");
        result.gpu = {s.badWords, s.badBits, {chunk.offset + 4ull * s.sampleWord, s.wanted, s.actual}};
        totals.gpu.add(result.gpu);
        totals.cpu.add(result.cpu);
        if (observe) observe(Phase::verified, chunk.offset, chunk.bytes, result);
    }
    return totals;
}

void Tester::injectFaults(const Pattern& p) {
    // A real copy into both ends of both test buffers, after filling them.
    // Exercises bit 0, bit 31, multiple bad bits and an entire bad word.
    if (chunks.size() != 2) throw std::runtime_error("Self-test requires two buffers");
    const u32 masks[2][2]{{1u, 0x80000000u}, {0xa5u, ~0u}};
    for (size_t i = 0; i < chunks.size(); ++i) {
        const auto& chunk = chunks[i];
        const u32 values[]{
            expected(p, chunk.offset / 4) ^ masks[i][0],
            expected(p, (chunk.offset + chunk.bytes) / 4 - 1) ^ masks[i][1]
        };
        put(upload.Get(), values, sizeof values);
        begin(nullptr);
        commands->CopyBufferRegion(chunk.data.Get(), 0, upload.Get(), 0, 4);
        commands->CopyBufferRegion(chunk.data.Get(), chunk.bytes - 4, upload.Get(), 4, 4);
        submit();
    }
    const Summary zero{};
    put(upload.Get(), &zero, sizeof zero);
}
} // namespace vram
