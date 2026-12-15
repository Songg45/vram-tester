#include "gpu.h"
#include "metrics.h"
#include <charconv>
#include <chrono>
#include <format>
#include <iostream>
#include <optional>
#include <string_view>
#include <thread>

namespace {
using namespace vram;
using Clock = std::chrono::steady_clock;

const char* clockProvider(ClockSource source) {
    switch (source) {
    case ClockSource::windows: return "Windows";
    case ClockSource::amdOverdriveN: return "AMD ADL OverdriveN";
    case ClockSource::amdOverdrive5: return "AMD ADL Overdrive5";
    case ClockSource::nvml: return "NVIDIA NVML";
    default: return "unavailable";
    }
}

constexpr auto usage = R"(VRAM Tester | Direct3D 12 | AMD and NVIDIA discrete GPUs

  vram-tester --list
  vram-tester --run [--gpu N|all] [--mib N] [--passes N] [options]
  vram-tester --self-test [--gpu N|all]

  --run            Run on all eligible cards in sequence by default
  --gpu N          Select a DXGI index from --list
  --mib N          Require exactly N MiB (default uses the local budget)
  --reserve-mib N  Leave N MiB of budget unused (default 512, minimum 0)
  --passes N       Repeat the suite N times, changing the mixed pattern
  --quick          Run 10 patterns, skipping the 64 walking-bit patterns
  --cpu-all        Also check every pattern on the CPU (slower)
  --hold-ms N      Wait N milliseconds after each fill before reading it
  --self-test      Verify both checkers with known errors in 65 MiB
  --debug-layer    Enable the optional Direct3D 12 debug layer
  --help           Show these options

Without arguments, open the interactive console. Ctrl+C stops a run.
Exit codes: 0 success, 1 mismatch, 2 incomplete/error, 130 cancelled.
Only the allocated range is checked. Physical VRAM coverage is unknown.
)";

struct Options {
    std::optional<u32> gpu;
    u64 size = 0;
    u64 reserve = 512 * MiB;
    u32 passes = 1;
    u32 holdMs = 0;
    bool list = false, quick = false, cpuAll = false, selfTest = false, debug = false;
};

u32 number(std::string_view input, std::string_view option, bool allowZero = false) {
    u32 n = 0;
    auto [end, error] = std::from_chars(input.data(), input.data() + input.size(), n);
    if (error != std::errc{} || end != input.data() + input.size() || (!n && !allowZero))
        throw std::invalid_argument(std::format("Invalid value for {}: '{}'", option, input));
    return n;
}

Options parse(int argc, char** argv) {
    Options o;
    bool run = false;
    for (int i = 1; i < argc; ++i) {
        const std::string_view arg = argv[i];
        auto value = [&]() -> std::string_view {
            if (++i == argc) throw std::invalid_argument(std::format("Missing value for {}", arg));
            return argv[i];
        };
        if (arg == "--run") run = true;
        else if (arg == "--list") o.list = true;
        else if (arg == "--gpu") {
            const auto id = value();
            if (id == "all") o.gpu.reset();
            else o.gpu = number(id, arg, true);
        }
        else if (arg == "--reserve-mib") o.reserve = number(value(), arg, true) * MiB;
        else if (arg == "--self-test") o.selfTest = true;
        else if (arg == "--debug-layer") o.debug = true;
        else {
            run = true;
            if (arg == "--mib") o.size = number(value(), arg) * MiB;
            else if (arg == "--passes") o.passes = number(value(), arg);
            else if (arg == "--hold-ms") o.holdMs = number(value(), arg, true);
            else if (arg == "--quick") o.quick = true;
            else if (arg == "--cpu-all") o.cpuAll = true;
            else throw std::invalid_argument(std::format("Unknown argument '{}'. See --help", arg));
        }
    }
    if (int(o.list) + int(run) + int(o.selfTest) > 1)
        throw std::invalid_argument("Choose one of --list, --run or --self-test");
    if (argc > 1 && !o.list && !o.selfTest && !run)
        throw std::invalid_argument("Specify --run, --list or --self-test. See --help");
    return o;
}

bool console(DWORD stream) {
    DWORD mode;
    return GetConsoleMode(GetStdHandle(stream), &mode) != FALSE;
}

BOOL WINAPI stop(DWORD signal) {
    if (signal != CTRL_C_EVENT && signal != CTRL_BREAK_EVENT) return FALSE;
    cancelled.store(true);
    return TRUE;
}

std::string prompt(const std::string& message) {
    std::cout << message << std::flush;
    std::string input;
    if (!std::getline(std::cin, input)) throw std::runtime_error("Input closed");
    return input;
}

Options menu() {
    Options o;
    auto gpu = prompt("\nGPU index [Enter for all]: ");
    if (!gpu.empty()) o.gpu = number(gpu, "GPU", true);
    auto mode = prompt("Test [F]ull, [Q]uick, [S]elf-test or [X] exit [F]: ");
    if (mode == "x" || mode == "X") { o.list = true; return o; }
    if (mode == "s" || mode == "S") { o.selfTest = true; return o; }
    o.quick = mode == "q" || mode == "Q";
    if (!mode.empty() && !o.quick && mode != "f" && mode != "F")
        throw std::invalid_argument("Unknown test mode");
    auto size = prompt("MiB to test [Enter for automatic with 512 MiB spare]: ");
    if (!size.empty()) o.size = number(size, "MiB") * MiB;
    auto passes = prompt("Passes [1]: ");
    if (!passes.empty()) o.passes = number(passes, "passes");
    return o;
}

void report(const Tally& errors, std::string_view via, u32 pass, const Pattern& p) {
    if (!errors.words) return;
    const auto& s = errors.sample;
    std::cout << std::format("\nMISMATCH | {} | pass {} | {} | {} words, {} bits\n"
                             "  Sample byte offset 0x{:X}  expected 0x{:08X}  read 0x{:08X}  XOR 0x{:08X}\n",
                             via, pass, p.name, errors.words, errors.bits, s.offset,
                             s.wanted, s.actual, s.wanted ^ s.actual) << std::flush;
}

void hold(u32 ms) {
    while (ms) {
        checkStop();
        const u32 interval = std::min(ms, 50u);
        std::this_thread::sleep_for(std::chrono::milliseconds(interval));
        ms -= interval;
    }
}

int runCard(const Adapter& card, const Options& o) {
    std::cout << std::format("\n[{}] {} | {} MiB dedicated\n", card.index, card.name, card.dedicated / MiB)
              << std::flush;
    const auto start = Clock::now();
    Tester tester(card, o.debug);
    const auto info = localMemory(card);
    const u64 target = o.selfTest ? 65 * MiB : o.size;
    std::cout << std::format("Local budget {} MiB | process usage {} MiB | reserve {} MiB\n",
                             info.Budget / MiB, info.CurrentUsage / MiB, o.reserve / MiB) << std::flush;
    const u64 bytes = tester.allocate(target, o.reserve);
    std::cout << std::format("Allocated {} MiB ({:.2f}% of DXGI capacity by size). "
                             "Physical coverage is unknown.\n"
                             "DXGI local process usage after allocation: {} MiB\n",
                             bytes / MiB, 100.0 * bytes / card.dedicated, localMemory(card).CurrentUsage / MiB)
              << std::flush;

    if (o.selfTest) {
        const Pattern mixed{"injected faults", Kind::mixed, 0x12345678u, 0, (1ull << 32) - MiB / 4};
        tester.fill(mixed);
        tester.injectFaults(mixed);
        const auto injected = tester.verify(mixed, true);
        std::cout << std::format("Injected 4 bad words / 38 bits. GPU found {} / {}, CPU found {} / {}.\n",
                                 injected.gpu.words, injected.gpu.bits, injected.cpu.words, injected.cpu.bits);
        for (const auto& t : {injected.gpu, injected.cpu}) {
            if (t.words != 4 || t.bits != 38)
                throw std::runtime_error("Self-test did not detect the injected faults exactly");
            const auto& s = t.sample;
            if (!((s.offset == 0 && (s.wanted ^ s.actual) == 1u) ||
                  (s.offset == chunkSize - 4 && (s.wanted ^ s.actual) == 0x80000000u)))
                throw std::runtime_error("Self-test reported an incorrect error location or bit mask");
        }
        tester.fill({"zeros", Kind::constant, 0, 0});
        const auto dense = tester.verify({"ones", Kind::constant, ~0u, 0}, true);
        for (const auto& t : {dense.gpu, dense.cpu}) {
            if (t.words != bytes / 4 || t.bits != bytes * 8)
                throw std::runtime_error("Self-test did not count every mismatched bit");
        }
        std::cout << std::format("Both checkers counted all {} deliberately mismatched bits.\n", bytes * 8);
        std::cout << "Checking clean rewrites of all patterns on GPU and CPU.\n";
    }

    Checks total;
    const bool interactiveOutput = console(STD_OUTPUT_HANDLE);
    for (u32 i = 0; i < o.passes; ++i) {
        const auto plan = patterns(i + 1, o.quick);
        std::cout << std::format("Pass {}/{} | {} patterns | GPU checks all, CPU checks {}\n",
            i + 1, o.passes, plan.size(), (o.cpuAll || o.selfTest) ? "all" : "both mixed patterns")
            << std::flush;
        for (size_t index = 0; index < plan.size(); ++index) {
            const auto& p = plan[index];
            const bool readBack = o.cpuAll || o.selfTest || p.kind == Kind::mixed;
            if (interactiveOutput)
                std::cout << std::format("\r  [{:2}/{}] {:25} {:12}", index + 1, plan.size(),
                                         p.name, readBack ? "GPU + CPU" : "GPU") << std::flush;
            tester.fill(p);
            hold(o.holdMs);
            auto result = tester.verify(p, readBack);
            report(result.gpu, "GPU", i + 1, p);
            report(result.cpu, "CPU readback", i + 1, p);
            total.gpu.add(result.gpu);
            total.cpu.add(result.cpu);
        }
        if (interactiveOutput) std::cout << '\n';
        tester.checkState();
        checkStop();
    }
    const bool failed = total.gpu.words || total.cpu.words;
    const double seconds = std::chrono::duration<double>(Clock::now() - start).count();
    std::cout << std::format("{}{} | {} MiB ({} bit positions) | {} pass(es) | {:.2f} s\n"
                             "  GPU mismatches: {} words / {} bits\n"
                             "  CPU mismatches: {} words / {} bits\n",
                             o.selfTest ? "SELF-TEST " : "", failed ? "FAIL" : "PASS", bytes / MiB,
                             bytes * 8, o.passes, seconds, total.gpu.words, total.gpu.bits,
                             total.cpu.words, total.cpu.bits) << std::flush;
    return failed ? 1 : 0;
}

int execute(int argc, char** argv, bool interactive) {
    if ((!interactive && argc == 1) || (argc == 2 && std::string_view(argv[1]) == "--help")) {
        std::cout << usage;
        return 0;
    }
    auto o = parse(argc, argv);
    const auto cards = enumerate(o.debug);
    if (cards.empty()) throw std::runtime_error("No eligible discrete AMD or NVIDIA Direct3D 12 GPU found");
    if (interactive || o.list) {
        std::cout << "VRAM Tester   |   AMD and NVIDIA   |   Direct3D 12\n\n";
        for (const auto& card : cards) {
            const auto info = localMemory(card);
            std::cout << std::format("  [{}] {}  |  {} MiB dedicated  |  {} MiB local budget\n",
                card.index, card.name, card.dedicated / MiB, info.Budget / MiB);
            const auto specs = specifications(card);
            DXGI_ADAPTER_DESC1 desc{};
            Sensors now;
            WindowsClocks raw;
            if (SUCCEEDED(card.dxgi->GetDesc1(&desc)))
                now = sampleSensors(std::bit_cast<u64>(desc.AdapterLuid), specs.processors, &raw);
            std::cout << std::format("      Stream processors: {}  |  GPU clock: {}  |  VRAM clock: {}\n"
                                     "      Peak memory bandwidth: {}  |  FP32 estimate at current clock: {}\n",
                specs.processors ? std::format("{} {}", specs.processors,
                    specs.source == ProcessorSource::cuda ? "CUDA cores" : "SIMD lanes") : "unavailable",
                now.clockHz ? std::format("{:.0f} MHz", now.clockHz / 1e6) : "unavailable",
                now.memoryHz ? std::format("{:.0f} MHz", now.memoryHz / 1e6) : "unavailable",
                specs.bandwidth ? std::format("{:.1f} GB/s", specs.bandwidth / 1e9) : "unavailable",
                !now.tflops ? "unavailable" : now.tflops < 0.005 ? "<0.01 TFLOPS" : std::format("{:.2f} TFLOPS", now.tflops));
            if (o.list) {
                std::cout << std::format("      GPU clock source: {}  |  Raw Windows frequency: {} Hz\n"
                                         "      VRAM clock source: {}  |  Raw Windows frequency: {} Hz\n",
                    clockProvider(now.clockSource), raw.coreHz, clockProvider(now.memorySource), raw.memoryHz);
            }
        }
        if (interactive) o = menu();
        if (o.list) return 0;
    }
    if (!SetConsoleCtrlHandler(stop, TRUE)) throw std::runtime_error("Cannot install cancellation handler");
    std::cout << "Only allocated memory is tested. Press Ctrl+C to stop.\n";
    int status = 0;
    bool matched = false;
    for (const auto& card : cards) {
        if (o.gpu && *o.gpu != card.index) continue;
        matched = true;
        try {
            status = std::max(status, runCard(card, o));
        } catch (const std::exception& e) {
            std::cerr << "\nINCOMPLETE | " << card.name << " | " << e.what() << '\n';
            status = 2;
        }
        if (cancelled.load()) return 130;
    }
    if (!matched) throw std::invalid_argument("GPU index unavailable. Use --list to see eligible cards");
    return status;
}
} // namespace

int main(int argc, char** argv) {
    const bool interactive = argc == 1 && console(STD_INPUT_HANDLE) && console(STD_OUTPUT_HANDLE);
    int status = 2;
    try {
        status = execute(argc, argv, interactive);
    } catch (const std::exception& e) {
        std::cerr << "ERROR | " << e.what() << '\n';
    }
    if (interactive && !vram::cancelled.load()) {
        std::cout << "\nPress Enter to close." << std::flush;
        std::cin.get();
    }
    return status;
}
