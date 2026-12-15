using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Vram
{
    public partial class TokenEstimator : UserControl
    {
        // Illustrative dense layouts. The parameter count determines weight size,
        // while the attention dimensions determine KV storage and attention work.
        private static readonly Decoder[] Examples =
        {
            new Decoder(1.5, 28, 12, 2, 128),
            new Decoder(7, 28, 28, 4, 128),
            new Decoder(8, 32, 32, 8, 128),
            new Decoder(14, 48, 40, 8, 128),
            new Decoder(32, 64, 40, 8, 128),
            new Decoder(70, 80, 64, 8, 128)
        };
        private static readonly int[] Precisions = { 16, 8, 4, 32 };
        private static readonly double[] CompareBits = { 4, 4.5, 6, 8, 16 };
        private Card card;
        private bool updating;
        private (string bandwidth, string compute, string budget) defaults;
        internal TokenEstimate Current { get; private set; }

        public TokenEstimator()
        {
            InitializeComponent();
            Preset.ItemsSource = Examples.Select(m => $"{m.Billions}B   ·   {m.Layers} layers   ·   {m.KvHeads} KV heads")
                .Concat(new[] { "Custom layout" }).ToArray();
            CacheBits.ItemsSource = Precisions.Select(bits => $"{bits}-bit").ToArray();
            CacheBits.SelectedIndex = 0;
            CacheBits.SelectionChanged += (s,e) => Recalculate();
            Preset.SelectionChanged += (s,e) => ApplyPreset();
            foreach (var box in new[] { Parameters, Layers, QueryHeads, KvHeads, HeadWidth })
                box.TextChanged += (s,e) => { if (!updating) Preset.SelectedIndex = Examples.Length; };
            foreach (var box in new[] { Parameters, Layers, QueryHeads, KvHeads, HeadWidth,
                                        WeightBits, ContextTokens, Bandwidth, Compute, Budget, Reserve })
            {
                box.GotKeyboardFocus += (s,e) => box.SelectAll();
                box.TextChanged += (s,e) => Recalculate();
            }
            Preset.SelectedIndex = 2;
            SetCard(null);
        }

        private void ApplyPreset()
        {
            int index = Preset.SelectedIndex;
            if (index < 0 || index >= Examples.Length) return;
            Decoder model = Examples[index];
            updating = true;
            Parameters.Text = model.Billions.ToString();
            Layers.Text = model.Layers.ToString();
            QueryHeads.Text = model.QueryHeads.ToString();
            KvHeads.Text = model.KvHeads.ToString();
            HeadWidth.Text = model.HeadWidth.ToString();
            updating = false;
            Recalculate();
        }

        internal void SetCard(Card selected)
        {
            card = selected;
            ResetGpu.IsEnabled = card != null;
            updating = true;
            var specs = card?.Specs ?? default;
            ulong memory = card == null ? 0 : Math.Min(card.Capacity, card.Budget) / Engine.MiB;
            Bandwidth.Text = specs.Bandwidth > 0 ? (specs.Bandwidth / 1e9).ToString("0.###") : "";
            Compute.Text = specs.MaxFp32 > 0 ? specs.MaxFp32.ToString("0.###") : "";
            Budget.Text = memory > 0 ? memory.ToString() : "";
            defaults = (Bandwidth.Text, Compute.Text, Budget.Text);
            updating = false;
            Recalculate();
        }

        private void ResetHardware(object sender, RoutedEventArgs e) => SetCard(card);

        private static double Number(TextBox box, string name, double max)
        {
            string text = box.Text.Trim();
            const NumberStyles style = NumberStyles.AllowDecimalPoint;
            if ((!double.TryParse(text, style, CultureInfo.CurrentCulture, out double n) &&
                 !double.TryParse(text, style, CultureInfo.InvariantCulture, out n)) || !(n > 0 && n <= max))
                throw new ArgumentException($"Enter {name} greater than zero and at most {max:N0}.");
            return n;
        }

        private static int Whole(TextBox box, string name, int min, int max)
        {
            if (!int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < min || n > max)
                throw new ArgumentException($"Enter a whole number from {min:N0} to {max:N0} for {name}.");
            return n;
        }

        private void Recalculate()
        {
            if (updating || CacheBits.SelectedIndex < 0) return;
            bool fromGpu = card != null && defaults == (Bandwidth.Text, Compute.Text, Budget.Text);
            HardwareTitle.Text = fromGpu ? "GPU assumptions" : "Custom hardware";
            HardwareHint.Text = fromGpu
                ? "Defaults use peak bandwidth and the local VRAM budget. Compute uses the maximum clock for FP32 when available. Leave it blank to use bandwidth alone."
                : "The estimate uses the values above. Enter bandwidth and a VRAM budget. Leave compute blank for a bandwidth-only estimate.";
            try
            {
                var model = new Decoder(Number(Parameters, "a parameter count in billions", 10000),
                    Whole(Layers, "layers", 1, 4096), Whole(QueryHeads, "query heads", 1, 4096),
                    Whole(KvHeads, "KV heads", 1, 4096), Whole(HeadWidth, "head size", 1, 8192));
                double bits = Number(WeightBits, "bits per weight", 32);
                int context = Whole(ContextTokens, "context length", 0, 10000000);
                int kvBits = Precisions[CacheBits.SelectedIndex];
                double bandwidth = Number(Bandwidth, "bandwidth in GB/s", 1000000);
                double compute = string.IsNullOrWhiteSpace(Compute.Text) ? 0 : Number(Compute, "compute in TFLOPS", 10000000);
                int budget = Whole(Budget, "the VRAM budget in MiB", 1, 100000000);
                int reserve = Whole(Reserve, "the reserve in MiB", 0, 100000000);
                TokenEstimate Estimate(double b) => new TokenEstimate(model, b, context, kvBits, bandwidth, compute, budget, reserve);
                Current = Estimate(bits);
                ShowEstimate(Current);
                var options = CompareBits.Select(Estimate).ToArray();
                double best = options.Max(t => t.TokensPerSecond ?? 0);
                Comparison.ItemsSource = options.Select((t,i) =>
                {
                    double b = CompareBits[i];
                    double ratio = best > 0 && t.Fits ? t.Ceiling / best : 0;
                    return new
                    {
                        Label = $"{b}-bit", Bits = b, Size = GiB(t.Required),
                        Rate = t.Fits ? Rate(t.Ceiling) : "Over budget",
                        Bar = Star(ratio), Rest = Star(1 - ratio),
                        Background = b == bits ? "#1D3439" : "#192230",
                        Accent = !t.Fits ? "#FF8995" : b == bits ? "#50E3BF" : "#8FC2FF"
                    };
                }).ToArray();
                Results.Visibility = Visibility.Visible;
                Invalid.Visibility = Visibility.Collapsed;
            }
            catch (ArgumentException ex)
            {
                Current = null;
                Problem.Text = ex.Message;
                Results.Visibility = Visibility.Collapsed;
                Invalid.Visibility = Visibility.Visible;
            }
        }

        private static GridLength Star(double fraction) => new GridLength(fraction, GridUnitType.Star);
        private static string GiB(double bytes)
        {
            double value = bytes / (1024 * Engine.MiB);
            if (value > 0 && value < 0.01) return (bytes / Engine.MiB).ToString("G3") + " MiB";
            return (value > 9999 ? value.ToString("G3") : value.ToString("N2")) + " GiB";
        }
        private static string Value(double n) => n >= 100000 || n < 0.1 ? n.ToString("G3") : n.ToString("N1");
        private static string Rate(double rate) => Value(rate) + " tokens/s";

        private void ShowEstimate(TokenEstimate t)
        {
            Limit.Text = !t.Fits ? "Over budget" : !t.HasCompute ? "Bandwidth only" :
                t.ComputeBound ? "Compute limited" : "Bandwidth limited";
            Speed.Text = t.Fits ? Value(t.Ceiling) : "—";
            double ms = 1000 / t.Ceiling;
            Latency.Text = t.Fits ? (ms < 0.01 || ms > 100000 ? ms.ToString("G3") : ms.ToString("N2")) + " ms / token"
                                 : "Does not fit in VRAM";
            MemoryRate.Text = Rate(t.BandwidthLimit);
            ComputeRate.Text = t.HasCompute ? Rate(t.ComputeLimit) : "Not specified";

            double scale = Math.Max(t.Budget, t.Required);
            WeightPart.Width = Star(t.Weights / scale);
            CachePart.Width = Star(t.Cache / scale);
            ReservedPart.Width = Star(t.Reserve / scale);
            FreePart.Width = Star(Math.Max(0, t.Budget - t.Required) / scale);
            Footprint.Text = GiB(t.Required) + " / " + GiB(t.Budget);
            Weights.Text = "Weights  " + GiB(t.Weights);
            Cache.Text = "KV cache  " + GiB(t.Cache);
            Spare.Text = "Reserve  " + GiB(t.Reserve);
            Fit.SetResourceReference(TextBlock.ForegroundProperty, t.Fits ? "Mint" : "Rose");
            Fit.Text = t.Fits
                ? $"{GiB(t.Budget - t.Required)} remaining   ·   {(t.Weights + t.Cache) / 1e9:N2} GB transferred per token"
                : $"{GiB(t.Required - t.Budget)} over budget. Reduce weight precision, model size or context.";
        }

        private void ApplyPrecision(object sender, RoutedEventArgs e)
        {
            WeightBits.Text = ((Button)sender).Tag.ToString();
        }
    }
}
