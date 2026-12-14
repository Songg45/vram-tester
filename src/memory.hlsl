// Each thread handles four contiguous 32-bit words. Every allocation is a
// multiple of 1 MiB, with exactly 4096 bytes per thread group.
cbuffer Parameters : register(b0) {
    uint baseLow, baseHigh, kind, operand, invertMask;
};
RWByteAddressBuffer memory : register(u0);

struct Summary {
    uint checkedWords, badWords, badBits, sampleWord, wanted, actual;
};
RWStructuredBuffer<Summary> result : register(u1);

uint4 pattern(uint first) {
    uint start = baseLow + first;
    uint hi = baseHigh + (start < baseLow ? 1u : 0u);
    uint4 lo = start + uint4(0, 1, 2, 3);
    uint4 x = operand;
    if (kind == 1) x = lo;
    if (kind == 2) x = ((lo << 16) | (lo >> 16)) ^ hi;
    if (kind == 3) {
        x ^= lo ^ (hi * 0x85ebca6bu);
        x = (x ^ (x >> 16)) * 0x7feb352du;
        x = (x ^ (x >> 15)) * 0x846ca68bu;
        x ^= x >> 16;
    }
    return x ^ invertMask;
}

[numthreads(256, 1, 1)]
void Fill(uint3 id : SV_DispatchThreadID) {
    memory.Store4(id.x * 16, pattern(id.x * 4));
}

// Keep global atomic contention bounded even if every word is bad.
groupshared uint groupWords, groupBits, sampleWord, wanted, observed;

[numthreads(256, 1, 1)]
void Verify(uint3 id : SV_DispatchThreadID, uint lane : SV_GroupIndex) {
    if (lane == 0) {
        groupWords = 0;
        groupBits = 0;
    }
    GroupMemoryBarrierWithGroupSync();
    uint4 actual = memory.Load4(id.x * 16);
    uint4 reference = pattern(id.x * 4);
    uint4 diff = actual ^ reference;
    if (any(diff)) {
        uint4 wrong = uint4(diff != 0);
        uint4 bits = countbits(diff);
        uint prior;
        InterlockedAdd(groupWords, wrong.x + wrong.y + wrong.z + wrong.w, prior);
        InterlockedAdd(groupBits, bits.x + bits.y + bits.z + bits.w);
        if (prior == 0) {
            uint slot = diff.x ? 0 : (diff.y ? 1 : (diff.z ? 2 : 3));
            sampleWord = id.x * 4 + slot;
            wanted = reference[slot];
            observed = actual[slot];
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (lane == 0) {
        InterlockedAdd(result[0].checkedWords, 1024);
        if (groupWords) {
            uint prior;
            InterlockedAdd(result[0].badWords, groupWords, prior);
            InterlockedAdd(result[0].badBits, groupBits);
            if (prior == 0) {
                result[0].sampleWord = sampleWord;
                result[0].wanted = wanted;
                result[0].actual = observed;
            }
        }
    }
}
