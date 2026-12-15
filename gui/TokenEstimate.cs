using System;

namespace Vram
{
    // One dense autoregressive decode step, batch size one. This model has
    // no dependencies on a GPU, inference runtime, model files or network.
    internal sealed class Decoder
    {
        internal readonly double Billions;
        internal readonly int Layers, QueryHeads, KvHeads, HeadWidth;

        internal Decoder(double billions, int layers, int queryHeads, int kvHeads, int headWidth)
        {
            if (!(billions > 0 && billions <= 10000) || layers < 1 || queryHeads < 1 ||
                kvHeads < 1 || headWidth < 1)
                throw new ArgumentException("Use positive model dimensions and parameter count.");
            if (kvHeads > queryHeads || queryHeads % kvHeads != 0)
                throw new ArgumentException("Query heads must be a multiple of KV heads.");
            Billions = billions;
            Layers = layers;
            QueryHeads = queryHeads;
            KvHeads = kvHeads;
            HeadWidth = headWidth;
        }
    }

    internal sealed class TokenEstimate
    {
        internal readonly double Weights, Cache, Reserve, Budget, BandwidthLimit, ComputeLimit, Flops;
        internal double Required => Weights + Cache + Reserve;
        internal bool Fits => Required <= Budget;
        internal bool HasCompute => ComputeLimit > 0;
        internal bool ComputeBound => HasCompute && ComputeLimit < BandwidthLimit;
        internal double Ceiling => ComputeBound ? ComputeLimit : BandwidthLimit;
        internal double? TokensPerSecond => Fits ? Ceiling : (double?)null;

        internal TokenEstimate(Decoder model, double weightBits, int context, int cacheBits,
                               double bandwidthGBs, double computeTflops, int budgetMiB, int reserveMiB)
        {
            if (!(weightBits > 0 && weightBits <= 32) || context < 0 || cacheBits <= 0 ||
                !(bandwidthGBs > 0 && bandwidthGBs <= 1000000) ||
                !(computeTflops >= 0 && computeTflops <= 10000000) || budgetMiB < 1 || reserveMiB < 0)
                throw new ArgumentException("Check the model and hardware inputs.");

            double parameters = model.Billions * 1e9;
            double positions = context + 1.0; // prior KV reads plus the next token's KV write
            Weights = parameters * weightBits / 8;
            Cache = 2.0 * model.Layers * model.KvHeads * model.HeadWidth * positions * cacheBits / 8;
            Budget = budgetMiB * (double)Engine.MiB;
            Reserve = reserveMiB * (double)Engine.MiB;

            // One pass over the weights and KV cache. Workspace is reserved
            // capacity, not additional traffic on every generated token.
            BandwidthLimit = bandwidthGBs * 1e9 / (Weights + Cache);
            // Dense matrix products plus Q*K and attention*V for all queries.
            Flops = 2 * parameters + 4.0 * model.Layers * model.QueryHeads * model.HeadWidth * positions;
            ComputeLimit = computeTflops * 1e12 / Flops;
        }
    }
}
