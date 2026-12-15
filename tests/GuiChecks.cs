using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vram;

internal static class GuiChecks
{
    private static void Expect(bool ok, string detail)
    {
        if (!ok) throw new Exception(detail);
    }

    private static void Capture(Dashboard window, string state)
    {
        window.UpdateLayout();
        var panel = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth),
            (int)Math.Ceiling(panel.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var view = new DrawingVisual();
        using (var ctx = view.RenderOpen())
        {
            var rect = new Rect(panel.RenderSize);
            ctx.DrawRectangle(window.Background, null, rect);
            ctx.DrawRectangle(new VisualBrush(panel), null, rect);
        }
        bitmap.Render(view);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "gui-" + state + ".png")))
            png.Save(stream);
    }

    private static void CheckFormula()
    {
        var clock = new Engine.Sensors { ClockHz = 134000, Tflops = 0.000617472 };
        Expect(clock.ClockText == "Unavailable" && clock.ComputeText == "Unavailable", "Invalid clock rounded to zero");
        clock = new Engine.Sensors { ClockHz = 1340000000, Tflops = 6.17472, Source = Engine.ClockSource.AmdOverdriveN };
        Expect(clock.ClockText == $"{1340:N0} MHz" && clock.ComputeText == $"{6.17472:N2} TFLOPS" &&
            clock.ClockProvider == "AMD ADL OverdriveN", "Incorrect Radeon telemetry formatting");
        Expect(System.Runtime.InteropServices.Marshal.SizeOf<Engine.Sensors>() == 40, "Sensor ABI mismatch");
        var session = new Session(new Card(), 1, 1, 65, 512, false, 0);
        clock.MemoryHz = 400000000;
        clock.MemorySource = Engine.ClockSource.AmdOverdriveN;
        session.TrackClocks(clock);
        Expect(clock.MemoryClockText == "400 MHz" && clock.MemoryProvider == "AMD ADL OverdriveN",
            "Incorrect VRAM clock at idle");
        clock = new Engine.Sensors { MemoryHz = 1500000000, MemorySource = Engine.ClockSource.AmdOverdrive5 };
        session.TrackClocks(clock);
        session.TrackClocks(default);
        Expect(session.PeakClock.ClockHz == 1340000000 && session.PeakMemoryClock.MemoryClockText == $"{1500:N0} MHz" &&
            session.PeakMemoryClock.MemoryProvider == "AMD ADL Overdrive5", "Clock peaks were not independent");
        Expect(clock.ComputeText == "Unavailable" && default(Engine.Sensors).MemoryClockText == "Unavailable",
            "GPU and VRAM clock availability must be independent");
        var model = new Decoder(8, 32, 32, 8, 128);
        TokenEstimate Estimate(int context = 4096, double compute = 19.077, int reserve = 512) =>
            new TokenEstimate(model, 4, context, 16, 256.032, compute, 7188, reserve);
        var t = Estimate();
        Expect(t.Weights == 4000000000 && t.Cache == 537001984 && t.Flops == 18148007936,
            "Unexpected weights, cache or FLOPs for the 8B example");
        Expect(t.Fits && !t.ComputeBound && Math.Abs(t.TokensPerSecond.Value - 56.43197885) < 1e-7,
            "Incorrect single-stream bandwidth ceiling");
        var slow = Estimate(compute: 0.1);
        Expect(slow.ComputeBound && Math.Abs(slow.Ceiling - 1e11 / t.Flops) < 1e-8, "Compute limit ignored");
        Expect(!Estimate(compute: 0).HasCompute && Estimate(compute: 0).Ceiling == t.Ceiling, "Missing compute limit");
        Expect(Estimate(reserve: 0).Ceiling == t.Ceiling && Estimate(reserve: 3000).TokensPerSecond == null,
            "Reserve must affect fit only");
        Expect(Estimate(context: 0).Cache == 131072 && Estimate(context: 8192).Ceiling < t.Ceiling,
            "Context cost missing from estimate");
        var exact = new TokenEstimate(new Decoder(0.001048576, 1, 1, 1, 1), 8, 524287, 8, 1, 0, 2, 0);
        Expect(exact.Fits && exact.Budget == exact.Required, "Exact VRAM fit rejected");
        Console.WriteLine("Offline token formulas passed.");
    }

    private static async Task CheckEstimator(Dashboard d)
    {
        d.Pages.SelectedIndex = 1;
        await Task.Delay(120);
        var ui = d.Estimator;
        var card = (Card)d.Devices.SelectedItem;
        Expect(ui.IsVisible && !d.RunButton.IsVisible && d.Last == null, "Estimator opened a GPU test");
        if (card?.Specs.Bandwidth > 0 && card.Budget > 0)
        {
            Expect(ui.Current != null && ui.Current.Budget == Math.Min(card.Capacity, card.Budget) / Engine.MiB * Engine.MiB &&
                ui.Current.HasCompute == (card.Specs.MaxFp32 > 0), "Selected hardware defaults missing");
        }
        Console.WriteLine($"Token estimate: {ui.Speed.Text} tokens/s | {ui.Latency.Text} | {ui.Footprint.Text} | {ui.Limit.Text}");
        Capture(d, "tokens");
        ui.SetCard(null);
        Expect(ui.Current == null && !ui.ResetGpu.IsEnabled, "Stale GPU information");
        d.Width = 965;
        d.Height = 900;
        ui.Bandwidth.Text = "256.032";
        ui.Budget.Text = "7188";
        Expect(!ui.Current.HasCompute && ui.Current.Fits && ui.Comparison.Items.Count == 5, "Manual assumptions failed");
        ui.Compute.Text = "0.1";
        Expect(ui.Current.ComputeBound, "Compute edit ignored");
        ui.WeightBits.Text = "16";
        Expect(!ui.Current.Fits && ui.Speed.Text == "—", "Reported full-GPU performance above budget");
        await Task.Delay(80);
        Capture(d, "tokens-over");
        Expect(ui.HardwareHint.TranslatePoint(new Point(0,ui.HardwareHint.ActualHeight),ui).Y <= ui.Results.ActualHeight,
            "Assumptions clipped at minimum size");
        var container = (ContentPresenter)ui.Comparison.ItemContainerGenerator.ContainerFromIndex(1);
        var precision = (Button)VisualTreeHelper.GetChild(container, 0);
        precision.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Expect(ui.Current.Weights == 4500000000 && ui.Current.Fits, "Precision row did not apply fractional weights");
        ui.WeightBits.Text = "4";
        ui.KvHeads.Text = "7";
        Expect(ui.Current == null && ui.Invalid.IsVisible, "Accepted incompatible head counts");
        ui.Preset.SelectedIndex = 2;
        ui.ContextTokens.Text = "-1";
        Expect(ui.Current == null && !ui.Results.IsVisible, "Invalid context retained stale results");
        ui.ContextTokens.Text = "4096";
        ui.CacheBits.SelectedIndex = 1;
        Expect(ui.Current.Cache == 537001984 / 2, "KV precision edit ignored");
        ui.CacheBits.SelectedIndex = 0;
        ui.SetCard(card);
        ui.Bandwidth.Text = "1";
        if (card != null)
        {
            ui.ResetGpu.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Expect(ui.Bandwidth.Text == (card.Specs.Bandwidth > 0 ? (card.Specs.Bandwidth / 1e9).ToString("0.###") : ""),
                "Use GPU did not restore detected bandwidth");
        }
        d.Width = 1120;
        d.Height = 934;
        d.Pages.SelectedIndex = 0;
        await Task.Delay(100);
        Expect(d.RunButton.IsVisible && d.Last == null, "VRAM dashboard did not return to idle");
        Console.WriteLine("Token estimator UI passed.");
    }

    private static async Task Check(bool full, bool estimateOnly)
    {
        var d = new Dashboard { ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
            WindowStartupLocation = WindowStartupLocation.Manual, Width = 1120, Height = 934 };
        d.Show();
        for (int i = 0; !d.RunButton.IsEnabled && d.Status.Text != "Unavailable" && i < 150; i++) await Task.Delay(100);
        await Task.Delay(800);
        Capture(d, "idle");
        await CheckEstimator(d);
        if (estimateOnly) { d.Close(); return; }
        Expect(d.RunButton.IsEnabled, "No device: " + d.Notice.Text);
        Console.WriteLine(d.Devices.SelectedItem + "  " + d.Temperature.Text);
        var specs = ((Card)d.Devices.SelectedItem).Specs;
        Expect(d.Processors.Text == specs.ProcessorText && d.Bandwidth.Text == specs.BandwidthText,
            "Dashboard does not match selected card");
        Expect(default(Engine.Sensors).ComputeText == "Unavailable" &&
            default(Engine.Specifications).BandwidthText == "Unavailable", "Missing sensor displayed as zero");
        Expect(d.VramClock.IsVisible && d.VramClock.Text != "—" && d.VramClockCell.ToolTip != null, "VRAM clock not updated");
        Console.WriteLine($"{d.Processors.Text} | GPU {d.ClockSpeed.Text} | VRAM {d.VramClock.Text} | {d.Bandwidth.Text} | {d.Compute.Text}");
        d.Suite.SelectedIndex = 2;
        await d.BeginRun();
        await Task.Delay(150);
        Expect(d.Last?.Status == 0 && d.Last.Errors.Count == 4 && d.Last.GpuBits == 38 && d.Last.CpuBits == 38,
            "Injection failed: " + d.Notice.Text);
        Expect(d.Last.Regions.All(b => b.Fault) && d.Report().Contains("Injected faults"), "Missing failed ranges");
        Expect(d.Rows.Columns.Skip(2).All(c => c.ActualWidth >= 95), "Clipped error columns");
        d.Map.SelectBlock(2);
        Expect(((Finding)d.Rows.SelectedItem).Block == 2, "Block to row selection failed");
        Expect(d.BitMask.Children.Count == 32, "Missing bit mask");
        var sample = ((Finding)d.Rows.SelectedItem).Data;
        for (int i=0; i<32; ++i)
        {
            bool diff = ((sample.Expected ^ sample.Actual) & (1u << i)) != 0;
            var bit = (System.Windows.Controls.Border)d.BitMask.Children[31-i];
            Expect(bit.Background == d.FindResource(diff ? "Rose" : "Line"), "Incorrect bit color");
        }
        Capture(d,"injected");
        d.Height = 620;
        d.Width = 950;
        await Task.Delay(100);
        Capture(d,"compact");
        Expect(d.Viewport.ScrollableHeight > 0, "Smaller window cannot scroll to error rows");
        d.Height = 934;
        d.Width = 1120;
        d.Suite.SelectedIndex = 1;
        d.SizeInput.Text = "invalid";
        await d.BeginRun();
        Expect(d.Alert.Visibility == Visibility.Visible, "Invalid size accepted");
        d.SizeInput.Text = "1";
        d.Reserve.Text = (d.Last.Card.Capacity / Engine.MiB).ToString();
        await d.BeginRun();
        Expect(d.Last.Status == 2 && d.Alert.Visibility == Visibility.Visible, "Allocation error not shown");
        d.Reserve.Text = "512";
        d.SizeInput.Text = "129";
        d.Hold.Text = "3000";
        var cancelled = d.BeginRun();
        var active = d.Last;
        d.Pages.SelectedIndex = 1;
        d.Estimator.Preset.SelectedIndex = 0;
        await Task.Delay(200);
        d.Pages.SelectedIndex = 0;
        await Task.Delay(100);
        Expect(d.Last == active && d.RunButton.IsVisible && d.RunButton.IsEnabled && !cancelled.IsCompleted,
            "Switching tabs interrupted the run or hid the stop button");
        d.Stop();
        await cancelled;
        Expect(d.Last.Status == 130 && d.Last.Progress < 1, "Cancelled test shown as complete");
        d.SizeInput.Text = full ? "Auto" : "193";
        d.Passes.Text = full ? "1" : "2";
        d.Hold.Text = full ? "0" : "160";
        d.Suite.SelectedIndex = full ? 0 : 1;
        var task = d.BeginRun();
        for (int i=0; i<400 && d.Last.Progress < 0.35 && !task.IsCompleted; i++) await Task.Delay(50);
        Capture(d, "running");
        await task;
        Expect(d.Last.Status == 0 && d.Last.Progress == 1 && d.Last.Errors.Count == 0, "Run failed: " + d.Notice.Text);
        Expect(d.Last.Regions.All(b => b.Verified == (full ? 74 : 20)), "Incomplete coverage");
        var peak = d.Last.PeakClock;
        Expect(Math.Abs(peak.Tflops - 2.0 * specs.Processors * peak.ClockHz / 1e12) < 1e-6,
            "Clock and FP32 estimate disagree");
        Expect(d.Report().Contains(specs.ProcessorText) && d.Report().Contains(specs.BandwidthText) &&
            d.Report().Contains(peak.ClockText) && d.Report().Contains(peak.ComputeText), "Missing report metrics");
        if (peak.HasClock)
            Expect(peak.Source != Engine.ClockSource.Unavailable && d.Report().Contains(peak.ClockProvider),
                "Missing peak clock source");
        var memoryPeak = d.Last.PeakMemoryClock;
        Expect(d.Report().Contains($"Peak sampled VRAM clock speed: {memoryPeak.MemoryClockText}") &&
            (!memoryPeak.HasMemoryClock || (memoryPeak.MemorySource != Engine.ClockSource.Unavailable &&
             d.Report().Contains($"VRAM clock source: {memoryPeak.MemoryProvider}"))), "Missing peak VRAM clock or source");
        if (!full) Expect(d.Last.Regions.Count == 4 && d.Last.Regions[3].Size == Engine.MiB, "Wrong last block");
        Console.WriteLine(d.Report().Split(new[]{"\nBlock"},StringSplitOptions.None)[0]);
        Capture(d, "passed");
        File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "gui-result.txt"), d.Report());
        d.Close();
    }

    [STAThread]
    public static int Main(string[] args)
    {
        CheckFormula();
        if (args.Contains("--formula")) return 0;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (s,e) =>
        {
            Console.Error.WriteLine(e.Exception);
            e.Handled = true;
            app.Shutdown(1);
        };
        app.Startup += async (s,e) =>
        {
            try { await Check(args.Contains("--full"), args.Contains("--estimate-only")); app.Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        };
        return app.Run();
    }
}
