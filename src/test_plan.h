#pragma once

#include <algorithm>
#include <bit>
#include <cstdint>
#include <string>
#include <vector>

namespace vram {
using u32 = std::uint32_t;
using u64 = std::uint64_t;
constexpr u64 MiB = 1024 * 1024;
constexpr u64 chunkSize = 64 * MiB;
constexpr u32 wordsPerGroup = 1024;
static_assert(MiB % (4 * wordsPerGroup) == 0);
static_assert(chunkSize / (4 * wordsPerGroup) <= 65535);
static_assert(chunkSize * 8 <= UINT32_MAX);

enum class Kind : u32 { constant, low, folded, mixed };

struct Pattern {
    std::string name;
    Kind kind;
    u32 value;
    u32 invert;
    u64 wordBias = 0; // Self-test can cross 16 GiB on a small card.
};

inline std::vector<Pattern> patterns(u32 pass, bool quick) {
    const u32 seed = pass * 0x9e3779b9u;
    std::vector<Pattern> plan{
        {"zeros", Kind::constant, 0, 0},
        {"ones", Kind::constant, ~0u, 0},
        {"checkerboard A", Kind::constant, 0xaaaaaaaau, 0},
        {"checkerboard 5", Kind::constant, 0x55555555u, 0},
        {"word address (low)", Kind::low, 0, 0},
        {"inverse address (low)", Kind::low, 0, ~0u},
        {"folded address", Kind::folded, 0, 0},
        {"inverse folded address", Kind::folded, 0, ~0u},
        {"mixed address", Kind::mixed, seed, 0},
        {"inverse mixed address", Kind::mixed, seed, ~0u},
    };
    if (!quick) {
        for (u32 bit = 0; bit < 32; ++bit)
            plan.push_back({"walking one " + std::to_string(bit), Kind::constant, 1u << bit, 0});
        for (u32 bit = 0; bit < 32; ++bit)
            plan.push_back({"walking zero " + std::to_string(bit), Kind::constant, ~(1u << bit), 0});
    }
    return plan;
}

// Recompute on the host from a 64-bit logical word number. The upper bits
// distinguish addresses that are separated by multiples of 16 GiB.
inline u32 expected(const Pattern& p, u64 word) {
    word += p.wordBias;
    const u32 lo = static_cast<u32>(word);
    const u32 hi = static_cast<u32>(word >> 32);
    u32 x = p.value;
    switch (p.kind) {
    case Kind::constant: break;
    case Kind::low: x = lo; break;
    case Kind::folded: x = std::rotl(lo, 16) ^ hi; break;
    case Kind::mixed:
        x ^= lo ^ (hi * 0x85ebca6bu);
        x = (x ^ (x >> 16)) * 0x7feb352du;
        x = (x ^ (x >> 15)) * 0x846ca68bu;
        x ^= x >> 16;
        break;
    }
    return x ^ p.invert;
}

struct Mismatch {
    u64 offset = 0;  // Byte offset in the concatenated buffers
    u32 wanted = 0;
    u32 actual = 0;
};

struct Tally {
    u64 words = 0;
    u64 bits = 0;
    Mismatch sample;

    void add(const Tally& other) {
        if (!words && other.words) sample = other.sample;
        words += other.words;
        bits += other.bits;
    }
};

inline Tally compare(const u32* data, u32 count, u64 offset, const Pattern& p) {
    Tally errors;
    for (u32 i = 0; i < count; ++i) {
        const u32 wanted = expected(p, offset / 4 + i);
        const u32 actual = data[i];
        if (actual != wanted) {
            if (!errors.words) errors.sample = {offset + 4ull * i, wanted, actual};
            ++errors.words;
            errors.bits += std::popcount(actual ^ wanted);
        }
    }
    return errors;
}

// Inputs are byte counts. Avoid unsigned wraparound when the budget shrinks.
inline u64 available(u64 dedicated, u64 budget, u64 used, u64 reserve) {
    const u64 limit = std::min(dedicated, budget);
    if (used >= limit || reserve >= limit - used) return 0;
    return (limit - used - reserve) / MiB * MiB;
}
} // namespace vram
