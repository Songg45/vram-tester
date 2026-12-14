using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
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

    private static async Task Check(bool full)
    {
        var d = new Dashboard { ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
            WindowStartupLocation = WindowStartupLocation.Manual, Width = 1120, Height = 823 };
        d.Show();
        for (int i = 0; !d.RunButton.IsEnabled && i < 150; i++) await Task.Delay(100);
        Expect(d.RunButton.IsEnabled, "No device: " + d.Notice.Text);
        await Task.Delay(800);
        Console.WriteLine(d.Devices.SelectedItem + "  " + d.Temperature.Text);
        Capture(d, "idle");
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
        d.Height = 823;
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
        await Task.Delay(300);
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
        if (!full) Expect(d.Last.Regions.Count == 4 && d.Last.Regions[3].Size == Engine.MiB, "Wrong last block");
        Console.WriteLine(d.Report().Split(new[]{"\nBlock"},StringSplitOptions.None)[0]);
        Capture(d, "passed");
        File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "gui-result.txt"), d.Report());
        d.Close();
    }

    [STAThread]
    public static int Main(string[] args)
    {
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
            try { await Check(args.Contains("--full")); app.Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        };
        return app.Run();
    }
}
