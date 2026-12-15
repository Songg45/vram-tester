using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Vram
{
    public partial class Dashboard : Window
    {
        [STAThread]
        public static void Main()
        {
            // Keep rendering independent of the adapter under stress.
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            new Application().Run(new Dashboard());
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private readonly DispatcherTimer redraw = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        private readonly DispatcherTimer sensors = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly ObservableCollection<Finding> findings = new ObservableCollection<Finding>();
        private bool busy, reading, loading, closeWhenDone;
        private (string size, string passes, string hold, int cpu)? ordinarySettings;
        private double? current;
        private Card Selected => Devices.SelectedItem as Card;
        internal Session Last;
        private Brush ColorOf(string name) => (Brush)FindResource(name);

        public Dashboard()
        {
            InitializeComponent();
            Height = Math.Min(Height, SystemParameters.WorkArea.Height);
            Width = Math.Min(Width, SystemParameters.WorkArea.Width);
            SourceInitialized += (s,e) =>
            {
                int on = 1;
                DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, 4);
            };
            Suite.ItemsSource = new[] { "Full · 74 patterns", "Quick · 10 patterns", "Fault check" };
            Cpu.ItemsSource = new[] { "Mixed patterns", "All patterns" };
            Cpu.SelectedIndex = 0;
            Suite.SelectedIndex = 0;
            Rows.ItemsSource = findings;
            Map.SelectBlock = block =>
            {
                var entry = findings.FirstOrDefault(f => f.Block == block);
                if (entry == null) return;
                Rows.SelectedItem = entry;
                Rows.ScrollIntoView(entry);
            };
            foreach (var input in new[] { SizeInput, Passes, Hold, Reserve })
            {
                input.GotKeyboardFocus += (s,e) => input.SelectAll();
                input.TextChanged += (s,e) => Preview();
            }
            ProgressTrack.SizeChanged += (s,e) => UpdateProgress();
            redraw.Tick += (s,e) => DrawSession();
            sensors.Tick += async (s,e) => await ReadTelemetry();
            Loaded += async (s,e) => { sensors.Start(); await LoadCards(); };
            Closing += CloseRequested;
            Closed += (s,e) => { redraw.Stop(); sensors.Stop(); };
        }

        private void AlertUser(string message)
        {
            Notice.Text = message ?? "";
            Alert.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            LayoutBounds.MinHeight = string.IsNullOrEmpty(message) ? 857 : 928;
        }

        private async void RefreshClick(object sender, RoutedEventArgs e) => await LoadCards();

        private async Task LoadCards()
        {
            if (busy || loading) return;
            loading = true;
            ulong? prior = Selected?.Id;
            Devices.ItemsSource = null;
            Status.Text = "Detecting";
            AlertUser(null);
            Controls();
            try
            {
                var cards = await Task.Run(Engine.Devices);
                if (cards.Count == 0) throw new InvalidOperationException("No compatible discrete AMD or NVIDIA GPU found.");
                Devices.ItemsSource = cards;
                Devices.SelectedItem = cards.FirstOrDefault(c => c.Id == prior) ?? cards[0];
            }
            catch (Exception e)
            {
                Status.Text = "Unavailable";
                Status.Foreground = ColorOf("Rose");
                AlertUser(e.Message);
            }
            finally { loading = false; Controls(); }
        }

        private async void CardChanged(object sender, SelectionChangedEventArgs e)
        {
            current = null;
            Estimator.SetCard(Selected);
            Processors.Text = Selected?.Specs.ProcessorText ?? "—";
            Bandwidth.Text = Selected?.Specs.BandwidthText ?? "—";
            BandwidthCell.ToolTip = Selected?.Specs.BandwidthDetail;
            ClockSpeed.Text = VramClock.Text = Compute.Text = "—";
            ClockCell.ToolTip = VramClockCell.ToolTip = null;
            Temperature.Text = "—";
            Peak.Text = "Peak —";
            Sensor.Text = "Reading sensor";
            History.Reset();
            ClearSession();
            if (Selected != null) await ReadTelemetry();
        }

        private async Task ReadTelemetry()
        {
            Card card = Selected;
            if (reading || card == null) return;
            reading = true;
            Session run = busy ? Last : null;
            Engine.Sensors sample = default;
            try
            {
                sample = await Task.Run(() =>
                {
                    Engine.ReadSensors(card.Id, card.Specs.Processors, out var data);
                    return data;
                });
            }
            catch (Exception) { /* Missing sensor support should never prevent testing. */ }
            finally { reading = false; }
            if (Selected != card) return;
            current = sample.Temperature <= 0 ? (double?)null : sample.Temperature / 10.0;
            ClockSpeed.Text = sample.ClockText;
            ClockCell.ToolTip = sample.HasClock ? $"Live clock from {sample.ClockProvider}, sampled once per second."
                : "The driver did not report a usable live GPU clock. FP32 needs a valid clock and processor count.";
            VramClock.Text = sample.MemoryClockText;
            VramClockCell.ToolTip = sample.HasMemoryClock
                ? $"Live memory clock from {sample.MemoryProvider}, sampled once per second. The effective data rate depends on the memory type."
                : "The driver did not report a usable live memory clock.";
            Compute.Text = sample.ComputeText;
            if (busy && run != null && run == Last)
            {
                if (current.HasValue) run.Peak = Math.Max(current.Value, run.Peak ?? current.Value);
                run.TrackClocks(sample);
            }
            Temperature.Text = current.HasValue ? $"{current:F1} °C" : "—";
            History.Sample(current);
            Sensor.Text = current.HasValue ? $"Last {History.WindowSeconds} s" : "Sensor unavailable";
            Peak.Text = Last?.Peak != null ? $"Test peak  {Last.Peak:F1} °C" : "Test peak —";
        }

        private void SettingsChanged(object sender, SelectionChangedEventArgs e)
        {
            if (busy) return;
            if (Suite.SelectedIndex == 2)
            {
                ordinarySettings = (SizeInput.Text, Passes.Text, Hold.Text, Cpu.SelectedIndex);
                SizeInput.Text = "65";
                Passes.Text = "1";
                Hold.Text = "0";
                Cpu.SelectedIndex = 1;
            }
            else if (ordinarySettings.HasValue)
            {
                var saved = ordinarySettings.Value;
                SizeInput.Text = saved.size;
                Passes.Text = saved.passes;
                Hold.Text = saved.hold;
                Cpu.SelectedIndex = saved.cpu;
                ordinarySettings = null;
            }
            Controls();
            Preview();
        }

        private void Controls()
        {
            bool editing = !busy && !loading;
            bool ordinary = Suite.SelectedIndex != 2;
            Refresh.IsEnabled = Devices.IsEnabled = Suite.IsEnabled = Reserve.IsEnabled = editing;
            SizeInput.IsEnabled = Cpu.IsEnabled = Hold.IsEnabled = Passes.IsEnabled = editing && ordinary;
            RunButton.IsEnabled = !loading && Selected != null && (!busy || !Last.Stopping);
            RunButton.Background = ColorOf(busy ? "Rose" : "Mint");
            RunGlyph.Data = Geometry.Parse(busy ? "M0 0H10V10H0Z" : "M0 0L10 6 0 12Z");
            RunLabel.Text = busy ? (Last.Stopping ? "Stopping" : "Stop test") : ordinary ? "Start test" : "Inject";
            RunButton.ToolTip = busy || ordinary ? null : "Intentionally change four words in the program’s own 65 MiB test allocation.";
            Export.IsEnabled = !busy && Last != null;
        }

        private void ClearSession()
        {
            Last = null;
            Map.Run = null;
            findings.Clear();
            Rows.Visibility = Visibility.Collapsed;
            Empty.Visibility = Visibility.Visible;
            EmptyIcon.Stroke = ColorOf("Muted");
            DetailCount.Text = "";
            Percent.Foreground = ColorOf("Mint");
            AlertUser(null);
            GpuBits.Text = CpuBits.Text = "0";
            GpuBits.ToolTip = CpuBits.ToolTip = null;
            GpuBits.Foreground = CpuBits.Foreground = Foreground;
            Elapsed.Text = "00:00:00";
            UpdateProgress();
            Preview();
        }

        private void Preview()
        {
            if (Last != null || (Selected == null && !loading)) return;
            var card = Selected;
            bool inject = Suite.SelectedIndex == 2;
            bool exact = uint.TryParse(SizeInput.Text, out uint specified);
            uint.TryParse(Reserve.Text, out uint spare);
            Status.Text = card == null ? "Detecting" : "Ready";
            Status.Foreground = ColorOf("Mint");
            ulong budget = (card?.Budget ?? 0) / Engine.MiB;
            ulong target = inject ? 65 : exact ? specified : budget > spare ? budget - spare : 0;
            Map.Preview = (int)Math.Min(4096UL, (target + 63) / 64);
            Map.InvalidateVisual();
            Allocation.Text = card == null ? "Waiting for a graphics card" :
                $"{card.Capacity / Engine.MiB:N0} MiB dedicated    /    {budget:N0} MiB local budget";
            BlockCount.Text = card == null ? "" : $"{(exact || inject ? "Target" : "Estimate")}  {target:N0} MiB";
            CurrentPattern.Text = inject ? "Detector check · 65 MiB" : "Ready to test";
            ProgressInfo.Text = inject ? "Writes 4 deliberate errors to the test buffers." :
                "Each block represents up to 64 MiB. Hover for details.";
            EmptyText.Text = inject ? "Expect 38 changed bits per checker. These errors are intentional." :
                "Mismatched words will appear here";
            ErrorLegend.Text = inject ? "Injected" : "Error";
            ErrorTitle.Text = inject ? "Injected bits" : "Bit errors";
            DetailTitle.Text = inject ? "Injected error details" : "Error details";
        }

        private static uint Input(TextBox control, string name, uint min, uint max)
        {
            if (!uint.TryParse(control.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint n) ||
                n < min || n > max)
            {
                control.Focus();
                control.SelectAll();
                throw new ArgumentException($"{name} must be a whole number from {min:N0} to {max:N0}.");
            }
            return n;
        }

        private Session Configure()
        {
            var card = Selected;
            bool inject = Suite.SelectedIndex == 2;
            var sizeText = SizeInput.Text.Trim();
            uint size = inject || sizeText.Length == 0 || sizeText.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? 0 : Input(SizeInput, "Size in MiB", 1, (uint)(card.Capacity / Engine.MiB));
            return new Session(card, (uint)Suite.SelectedIndex, inject ? 1 : Input(Passes,"Passes",1,100000),
                size, Input(Reserve, "Spare memory in MiB", 0, (uint)(card.Capacity / Engine.MiB)),
                Cpu.SelectedIndex == 1, inject ? 0 : Input(Hold, "Hold time in milliseconds", 0, 3600000));
        }

        private async void RunClick(object sender, RoutedEventArgs e)
        {
            if (busy) { Stop(); return; }
            await BeginRun();
        }

        internal async Task BeginRun()
        {
            if (busy || loading || Selected == null) return;
            Session run;
            try
            {
                run = Configure();
                Engine.SetCancelled(0);
            }
            catch (Exception e) { AlertUser(e.Message); return; }
            ClearSession();
            busy = true;
            Last = run;
            Last.Peak = current;
            Peak.Text = current.HasValue ? $"Test peak  {current:F1} °C" : "Test peak —";
            Map.Run = Last;
            Controls();
            DrawSession();
            redraw.Start();
            var work = Task.Run(run.Run);
            await ReadTelemetry();
            await work;
            redraw.Stop();
            busy = false;
            DrawSession();
            Controls();
            if (closeWhenDone) Close();
        }

        internal void Stop()
        {
            if (!busy || Last.Stopping) return;
            Last.Stopping = true;
            Engine.SetCancelled(1);
            Controls();
        }

        private void CloseRequested(object sender, CancelEventArgs e)
        {
            if (!busy) return;
            closeWhenDone = true;
            e.Cancel = true;
            Stop();
        }

        private void UpdateProgress()
        {
            double fraction = Last?.Progress ?? 0;
            Percent.Text = fraction >= 1 ? "100%" : fraction == 0 ? "0%" : $"{Math.Floor(fraction*1000)/10:F1}%";
            ProgressFill.Width = ProgressTrack.ActualWidth * fraction;
        }

        private void ErrorCounter(TextBlock control, ulong bits, ulong words)
        {
            control.Text = bits.ToString("N0");
            control.FontSize = bits < 100000 ? 25 : bits < 1000000000 ? 17 : 13;
            control.ToolTip = $"{bits:N0} bit differences in {words:N0} words";
            control.Foreground = bits == 0 ? Foreground : ColorOf("Rose");
        }

        private void SampleChanged(object sender, SelectionChangedEventArgs e)
        {
            BitMask.Children.Clear();
            var sample = Rows.SelectedItem as Finding;
            BitView.Visibility = sample == null ? Visibility.Collapsed : Visibility.Visible;
            if (sample == null) return;
            for (int i = 31; i >= 0; i--)
            {
                uint wanted = (sample.Data.Expected >> i) & 1;
                uint actual = (sample.Data.Actual >> i) & 1;
                BitMask.Children.Add(new Border
                {
                    Width = 6, Height = 15, Margin = new Thickness(0,0,i % 8 == 0 ? 5 : 2,0),
                    Background = wanted == actual ? ColorOf("Line") : ColorOf("Rose"),
                    CornerRadius = new CornerRadius(1),
                    ToolTip = $"Bit {i}   ·   Expected {wanted}   ·   Read {actual}"
                });
            }
        }

        private void DrawSession()
        {
            var run = Last;
            if (run == null) return;
            lock (run)
            {
                UpdateProgress();
                var time = run.Clock.Elapsed;
                Elapsed.Text = $"{(int)time.TotalHours:D2}:{time.Minutes:D2}:{time.Seconds:D2}";
                Status.Text = run.Verdict;
                Status.Foreground = run.Status == 1 || run.Status == 2 ? ColorOf("Rose") :
                    run.Status == 130 ? ColorOf("Muted") : ColorOf("Mint");
                ProgressFill.Background = Status.Foreground;
                Percent.Foreground = Status.Foreground;
                BlockCount.Text = $"{run.Regions.Count:N0} {(run.Regions.Count == 1 ? "block" : "blocks")}";
                Allocation.Text = $"{run.Allocated / Engine.MiB:N0} MiB allocated    /    {run.Card.Capacity / Engine.MiB:N0} MiB dedicated";
                Map.InvalidateVisual();
                CurrentPattern.Text = run.Status < 0 ?
                    (run.Step == 0 ? run.Name : $"{run.Phase}   ·   {run.Name}") :
                    run.Status == 0 ? (run.Injected ? "Both checkers detected the injected faults" : "All patterns passed") :
                    run.Status == 1 ? "Test completed with memory errors" :
                    run.Status == 130 ? "Stopped before completion" : "Test incomplete";
                if (run.Status == 2) AlertUser(run.Failure);
                ProgressInfo.Text = run.Step == 0 ? "Preparing test buffers" :
                    $"Pass {run.Pass} of {run.Passes}    /    Pattern {run.Number} of {run.Count}    /    {run.Verified / Engine.MiB:N0} MiB checked this pattern";
                ErrorCounter(GpuBits, run.GpuBits, run.GpuWords);
                ErrorCounter(CpuBits, run.CpuBits, run.CpuWords);
                while (findings.Count < run.Errors.Count) findings.Add(run.Errors[findings.Count]);
                if (findings.Count > 0)
                {
                    Rows.Visibility = Visibility.Visible;
                    Empty.Visibility = Visibility.Collapsed;
                    if (Rows.SelectedItem == null) Rows.SelectedIndex = 0;
                    int bad = run.Regions.Count(b => b.Fault);
                    DetailCount.Text = $"{bad:N0} affected {(bad == 1 ? "block" : "blocks")}   /   " +
                        (findings.Count == 2000 ? "First 2,000 samples" : $"{findings.Count:N0} samples");
                }
                else
                {
                    EmptyText.Text = run.Injected ? "Waiting for deliberate mismatches" :
                        run.Status == 0 ? "No mismatches detected" :
                        run.Status == 130 || run.Status == 2 ? "Incomplete test. No mismatches recorded." :
                        run.Step == 0 ? "Waiting for the first comparison" : "No mismatches detected so far";
                    EmptyIcon.Stroke = run.Status == 0 ? ColorOf("Mint") : ColorOf("Muted");
                }
            }
        }

        internal string Report()
        {
            var r = Last;
            var text = new StringBuilder();
            text.AppendLine($"VRAM Tester   |   GPU {r.Card.Index}   |   {r.Card.Name}");
            text.AppendLine($"Result: {r.Verdict}   {r.Failure}");
            text.AppendLine(r.Injected ? "Fault check. All injected errors are intentional." :
                $"Suite: {(r.Mode == 1 ? "Quick" : "Full")}   CPU: {(r.CpuAll ? "all patterns" : "mixed patterns")}");
            text.AppendLine($"Dedicated: {r.Card.Capacity / Engine.MiB} MiB   Allocated: {r.Allocated / Engine.MiB} MiB   Spare setting: {r.Reserve} MiB");
            text.AppendLine($"Stream processors: {r.Card.Specs.ProcessorText}   Peak sampled GPU clock speed: {r.PeakClock.ClockText}");
            if (r.PeakClock.HasClock) text.AppendLine($"GPU clock source: {r.PeakClock.ClockProvider}");
            text.AppendLine($"Peak sampled VRAM clock speed: {r.PeakMemoryClock.MemoryClockText}");
            if (r.PeakMemoryClock.HasMemoryClock) text.AppendLine($"VRAM clock source: {r.PeakMemoryClock.MemoryProvider}");
            text.AppendLine($"Peak memory bandwidth: {r.Card.Specs.BandwidthText}   {r.Card.Specs.BandwidthDetail}");
            text.AppendLine($"FP32 compute estimate at peak sampled clock: {r.PeakClock.ComputeText} (one FMA per processor per cycle)");
            text.AppendLine("Offsets are logical. Physical VRAM coverage is unknown.");
            text.AppendLine($"Elapsed: {r.Clock.Elapsed}   Test peak GPU temperature: {(r.Peak.HasValue ? $"{r.Peak:F1} °C" : "unavailable")}");
            text.AppendLine($"Progress: {r.Progress:P2}   Pass {r.Pass}/{r.Passes}   Pattern {r.Number}/{r.Count}   {r.Name}   Hold: {r.Hold} ms");
            text.AppendLine($"GPU: {r.GpuBits} bits in {r.GpuWords} words   CPU: {r.CpuBits} bits in {r.CpuWords} words");
            text.AppendLine("\nBlock\tOffset (bytes)\tSize (bytes)\tPatterns checked\tGPU bits\tCPU bits");
            for (int i = 0; i < r.Regions.Count; ++i)
            {
                var b = r.Regions[i];
                text.AppendLine($"{i+1}\t{b.Offset}\t{b.Size}\t{b.Verified}\t{b.GpuBits}\t{b.CpuBits}");
            }
            text.AppendLine("\nSamples (up to 2,000, one per failing block, checker and pattern)");
            text.AppendLine("Block\tChecker\tPass / Pattern\tByte offset\tExpected\tRead\tXOR\tBad words\tBad bits");
            foreach (var f in r.Errors)
                text.AppendLine($"{f.Block}\t{f.Source}\t{f.Step}\t{f.Address}\t{f.Wanted}\t{f.Actual}\t{f.Mask}\t{f.Data.Words}\t{f.Data.Bits}");
            return text.ToString();
        }

        private void SaveClick(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { Filter = "Text report (*.txt)|*.txt",
                FileName = $"VRAM-GPU{Last.Card.Index}-{DateTime.Now:yyyyMMdd-HHmmss}.txt" };
            if (dialog.ShowDialog(this) != true) return;
            try { File.WriteAllText(dialog.FileName, Report(), Encoding.UTF8); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not save report"); }
        }
    }
}
