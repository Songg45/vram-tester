using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

[assembly: System.Reflection.AssemblyVersion("0.3.0.0")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("GuiChecks")]

namespace Vram
{
    internal sealed class Card
    {
        public ulong Id, Capacity, Budget;
        public uint Index;
        public string Name;
        internal Engine.Specifications Specs;
        public override string ToString() => $"GPU {Index}    {Name}";
    }

    // Mirrors the x64 layout in src/desktop.cpp. All callbacks run on the
    // background thread that called RunTest and expire when it returns.
    internal static class Engine
    {
        internal const ulong MiB = 1048576;
        private const string Library = "vram-engine.dll";
        internal enum ProcessorSource : uint { Unavailable, Simd, Cuda }
        internal enum BandwidthSource : uint { Unavailable, Windows, Nvidia, Amd }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Specifications
        {
            internal uint Processors;
            internal ProcessorSource Source;
            internal ulong Bandwidth;
            internal BandwidthSource Provider;
            internal uint BusWidth;
            internal double MaxFp32;
            internal string ProcessorText => Processors == 0 ? "Unavailable" :
                $"{Processors:N0} {(Source == ProcessorSource.Cuda ? "CUDA cores" : "SIMD lanes")}";
            internal string BandwidthText => Bandwidth == 0 ? "Unavailable" : $"{Bandwidth / 1e9:N1} GB/s";
            internal string BandwidthDetail => Provider == BandwidthSource.Nvidia ?
                $"Estimated from the maximum memory clock and {BusWidth}-bit bus reported by NVIDIA." :
                Provider == BandwidthSource.Amd ? "Default memory bandwidth reported by AMD." :
                Provider == BandwidthSource.Windows ? "Maximum memory bandwidth reported by Windows." :
                "The driver did not report a memory bandwidth limit.";
        }
        internal enum ClockSource : uint { Unavailable, Windows, AmdOverdriveN, AmdOverdrive5, Nvml }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Sensors
        {
            internal ulong ClockHz;
            internal double Tflops;
            internal int Temperature;
            internal ClockSource Source;
            internal ulong MemoryHz;
            internal ClockSource MemorySource;
            internal bool HasClock => ClockHz >= 10000000 && ClockHz <= 10000000000 && ClockHz != uint.MaxValue;
            internal bool HasMemoryClock => MemoryHz >= 10000000 && MemoryHz < 100000000000 && MemoryHz != uint.MaxValue;
            internal string ClockText => HasClock ? $"{ClockHz / 1e6:N0} MHz" : "Unavailable";
            internal string MemoryClockText => HasMemoryClock ? $"{MemoryHz / 1e6:N0} MHz" : "Unavailable";
            private static string Provider(ClockSource source) =>
                source == ClockSource.AmdOverdriveN ? "AMD ADL OverdriveN" :
                source == ClockSource.AmdOverdrive5 ? "AMD ADL Overdrive5" :
                source == ClockSource.Nvml ? "NVIDIA NVML" :
                source == ClockSource.Windows ? "Windows" : "Unavailable";
            internal string ClockProvider => HasClock ? Provider(Source) : "Unavailable";
            internal string MemoryProvider => HasMemoryClock ? Provider(MemorySource) : "Unavailable";
            internal string ComputeText => !HasClock || !(Tflops > 0) ? "Unavailable" :
                Tflops < 0.005 ? "<0.01 TFLOPS" : $"{Tflops:N2} TFLOPS";
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Tally
        {
            public ulong Words, Bits, Offset;
            public uint Expected, Actual;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Checks { public Tally Gpu, Cpu; }
        internal enum Phase : uint { Allocated, Written, Verified }
        internal delegate void Update(Phase phase, ulong offset, uint bytes, ref Checks delta);
        internal delegate void Pattern(uint pass, uint number, uint count, [MarshalAs(UnmanagedType.LPStr)] string name, int cpu);
        private delegate void Listed(ulong id, uint index, [MarshalAs(UnmanagedType.LPWStr)] string name,
                                     ulong capacity, ulong budget, ref Specifications specs);
        [DllImport(Library)] private static extern int ListGpusWithSpecs(Listed emit, StringBuilder error);
        [DllImport(Library, EntryPoint = "ReadSensorsV2")] internal static extern void ReadSensors(ulong id, uint processors, out Sensors sensors);
        [DllImport(Library)] internal static extern void SetCancelled(int value);
        [DllImport(Library)] internal static extern int RunTest(ulong id, uint mode, uint passes, uint mib, uint reserve,
            int cpuAll, uint holdMs, Pattern start, Update update, StringBuilder error);

        internal static List<Card> Devices()
        {
            var cards = new List<Card>();
            var error = new StringBuilder(512);
            int status = ListGpusWithSpecs((ulong id, uint index, string name, ulong capacity, ulong budget, ref Specifications specs) =>
                cards.Add(new Card { Id = id, Index = index, Name = name, Capacity = capacity, Budget = budget, Specs = specs }), error);
            if (status != 0) throw new InvalidOperationException(error.ToString());
            return cards;
        }
    }

    internal sealed class Region
    {
        internal ulong Offset, Size, GpuBits, CpuBits;
        internal uint Verified;
        internal bool Fault => GpuBits != 0 || CpuBits != 0;
        internal string Range => $"{Offset / Engine.MiB:N0}–{(Offset + Size) / Engine.MiB:N0} MiB";
    }

    internal sealed class Finding
    {
        public int Block { get; set; }
        public string Source { get; set; }
        public string Step { get; set; }
        public string Address => $"0x{Data.Offset:X8}";
        public string Wanted => $"0x{Data.Expected:X8}";
        public string Actual => $"0x{Data.Actual:X8}";
        public string Mask => $"0x{Data.Expected ^ Data.Actual:X8}";
        public string Bits => Data.Bits.ToString("N0");
        internal Engine.Tally Data;
    }

    internal sealed class Session
    {
        internal readonly Card Card;
        internal readonly uint Mode, Passes, Requested, Reserve, Hold;
        internal readonly bool CpuAll;
        internal readonly Stopwatch Clock = new Stopwatch();
        internal readonly List<Region> Regions = new List<Region>();
        internal readonly List<Finding> Errors = new List<Finding>();
        private readonly Dictionary<ulong, int> indices = new Dictionary<ulong, int>();
        internal uint Pass, Number, Count, Step;
        internal string Name = "Allocating memory", Failure;
        internal int Active = -1, Status = -1;
        internal ulong Allocated, GpuBits, CpuBits, GpuWords, CpuWords, Written, Verified;
        internal double? Peak;
        internal Engine.Sensors PeakClock, PeakMemoryClock;
        internal bool ReadBack, Stopping;
        internal bool Injected => Mode == 2;
        internal uint TotalSteps => Count * Passes;
        internal double Progress => Allocated == 0 || Step == 0 ? 0 :
            (Step - 1 + (Written + Verified) / (2.0 * Allocated)) / TotalSteps;
        internal string Phase => Step == 0 ? "Allocating" : Written < Allocated ? "Writing" :
            Verified == 0 && Hold > 0 ? "Holding" : ReadBack ? "Verifying on GPU + CPU" : "Verifying on GPU";
        internal string Verdict => Status == 130 ? "Stopped" : Status == 2 ? "Incomplete" :
            Status == 1 ? "Failed" : Status == 0 ? (Injected ? "Fault check passed" : "Passed") :
            Stopping ? "Stopping" : "Running";

        internal Session(Card card, uint mode, uint passes, uint size, uint reserve, bool cpu, uint hold)
        {
            Card = card;
            Mode = mode;
            Passes = Injected ? 1 : passes;
            Requested = Injected ? 65 : size;
            Reserve = reserve;
            CpuAll = Injected || cpu;
            Hold = Injected ? 0 : hold;
        }

        internal void TrackClocks(Engine.Sensors sample)
        {
            if (sample.HasClock && sample.ClockHz > PeakClock.ClockHz) PeakClock = sample;
            if (sample.HasMemoryClock && sample.MemoryHz > PeakMemoryClock.MemoryHz) PeakMemoryClock = sample;
        }

        private void StartPattern(uint pass, uint number, uint count, string name, int cpu)
        {
            lock (this)
            {
                Pass = pass;
                Number = number;
                Count = count;
                Step = (pass - 1) * count + number;
                Name = name;
                ReadBack = cpu != 0;
                Written = Verified = 0;
                Active = -1;
            }
        }

        private void Record(string source, Engine.Tally t)
        {
            if (t.Words == 0 || Errors.Count >= 2000) return;
            Errors.Add(new Finding { Block = Active + 1, Source = source, Step = $"{Pass} / {Name}", Data = t });
        }

        private void OnChunk(Engine.Phase phase, ulong offset, uint bytes, ref Engine.Checks checks)
        {
            lock (this)
            {
                if (phase == Engine.Phase.Allocated)
                {
                    indices[offset] = Regions.Count;
                    Regions.Add(new Region { Offset = offset, Size = bytes });
                    Allocated += bytes;
                    return;
                }
                Active = indices[offset];
                if (phase == Engine.Phase.Written) { Written += bytes; return; }
                Verified += bytes;
                var region = Regions[Active];
                region.Verified++;
                region.GpuBits += checks.Gpu.Bits;
                region.CpuBits += checks.Cpu.Bits;
                GpuBits += checks.Gpu.Bits;
                CpuBits += checks.Cpu.Bits;
                GpuWords += checks.Gpu.Words;
                CpuWords += checks.Cpu.Words;
                Record("GPU", checks.Gpu);
                Record("CPU", checks.Cpu);
            }
        }

        internal void Run()
        {
            var error = new StringBuilder(512);
            Clock.Start();
            try
            {
                int result = Engine.RunTest(Card.Id, Mode, Passes, Requested, Reserve, CpuAll ? 1 : 0, Hold,
                    StartPattern, OnChunk, error);
                lock (this)
                {
                    Failure = error.ToString();
                    Status = result;
                    if (result == 0 && (Step == 0 || Step != TotalSteps || Regions.Count == 0 ||
                        Regions.Any(b => b.Verified != TotalSteps) || (!Injected && (GpuBits != 0 || CpuBits != 0))))
                    {
                        Status = 2;
                        Failure = "The engine did not confirm complete coverage.";
                    }
                }
            }
            catch (Exception ex) { lock (this) { Status = 2; Failure = ex.Message; } }
            finally { Clock.Stop(); }
        }
    }
}
