using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Vram
{
    public sealed class CoverageMap : FrameworkElement
    {
        private readonly Brush pending = new SolidColorBrush(Color.FromRgb(48,61,80));
        private readonly Brush written = new SolidColorBrush(Color.FromRgb(89,141,206));
        private readonly Brush compared = new SolidColorBrush(Color.FromRgb(64,172,193));
        private readonly Brush complete = new SolidColorBrush(Color.FromRgb(80,227,191));
        private readonly Brush failed = new SolidColorBrush(Color.FromRgb(255,120,134));
        private readonly Pen cursor = new Pen(Brushes.White, 1.6);
        private readonly Pen cross = new Pen(new SolidColorBrush(Color.FromRgb(105,22,40)), 1.6);
        private readonly ToolTip tip = new ToolTip();
        private readonly List<Rect> boxes = new List<Rect>();
        private readonly List<string> labels = new List<string>();
        internal Session Run;
        internal int Preview = 104;
        internal Action<int> SelectBlock;
        private int hover = -1;

        public CoverageMap()
        {
            ToolTip = tip;
            ToolTipService.SetInitialShowDelay(this, 100);
            ToolTipService.SetShowDuration(this, 60000);
            MouseLeave += (s,e) => { hover = -1; InvalidateVisual(); };
            MouseMove += (s,e) =>
            {
                var pt = e.GetPosition(this);
                int i = boxes.FindIndex(r => r.Contains(pt));
                if (hover == i) return;
                hover = i;
                UpdateTip();
                InvalidateVisual();
            };
            MouseLeftButtonDown += (s,e) => { if (hover >= 0) SelectBlock?.Invoke(hover + 1); };
        }

        private void UpdateTip()
        {
            var selected = hover >= 0 && hover < labels.Count ? labels[hover] : null;
            tip.Content = selected ?? "Hover over a block to see its range and verification count.";
            Cursor = selected != null && selected.Contains("GPU bits") ? Cursors.Hand : Cursors.Arrow;
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            boxes.Clear();
            labels.Clear();
            if (Run == null) Paint(dc);
            else lock (Run) Paint(dc);
            UpdateTip();
        }

        private void Paint(DrawingContext dc)
        {
            int count = Run == null ? Preview : Run.Regions.Count;
            if (count == 0 || ActualHeight < 1 || ActualWidth < 1) return;
            int columns = Math.Min(count, Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count * ActualWidth / ActualHeight / 1.65))));
            int rows = (count + columns - 1) / columns;
            double w = ActualWidth / columns, h = ActualHeight / rows;
            double gap = Math.Min(4, Math.Min(w,h) * 0.2);
            double padding = Math.Min(2, gap / 2);
            // One cell per actual allocation, including a smaller final buffer.
            for (int i = 0; i < count; i++)
            {
                var box = new Rect(i % columns * w + padding, i / columns * h + padding, w - gap, h - gap);
                boxes.Add(box);
                var region = Run?.Regions[i];
                Brush fill = pending;
                bool active = Run != null && Run.Status < 0 && Run.Active == i;
                if (region == null)
                    labels.Add("Estimated layout. Actual blocks appear when the test starts.");
                else
                {
                    if (region.Fault) fill = failed;
                    else if (Run.TotalSteps > 0 && region.Verified == Run.TotalSteps) fill = complete;
                    else if (Run.Written > region.Offset && region.Verified < Run.Step) fill = written;
                    else if (region.Verified > 0) fill = compared;
                    labels.Add($"Block {i + 1}   ·   {region.Range}\n{region.Verified:N0} of {Run.TotalSteps:N0} patterns verified" +
                        (region.Fault ? $"\nGPU bits {region.GpuBits:N0}   ·   CPU bits {region.CpuBits:N0}\nClick to locate a sample." : ""));
                }
                dc.DrawRoundedRectangle(fill, active || i == hover ? cursor : null, box, 3, 3);
                if (region != null && box.Width > 100 && box.Height > 65)
                {
                    var ink = region.Fault ? cross.Brush : fill == pending ? Brushes.White : Brushes.Black;
                    void Label(string value, double offset, double size)
                    {
                        var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                            new Typeface("Segoe UI Semibold"), size, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                        if (text.Width < box.Width - 10)
                            dc.DrawText(text, new Point(box.X + (box.Width - text.Width)/2, box.Y + (box.Height - text.Height)/2 + offset));
                    }
                    Label($"Block {i+1}   ·   {region.Size / Engine.MiB} MiB", -12, 13);
                    Label(region.Fault ? $"GPU {region.GpuBits:N0} bits   /   CPU {region.CpuBits:N0} bits" :
                        $"{region.Verified:N0} / {Run.TotalSteps:N0} patterns", 11, 12);
                }
                else if (region != null && region.Fault && Math.Min(h,w) > 9)
                {
                    double x = box.X + box.Width * .5, y = box.Y + box.Height * .5, d = Math.Min(5, Math.Min(w,h) * .2);
                    dc.DrawLine(cross, new Point(x-d,y-d), new Point(x+d,y+d));
                    dc.DrawLine(cross, new Point(x-d,y+d), new Point(x+d,y-d));
                }
            }
        }
    }

    public sealed class ThermalChart : FrameworkElement
    {
        private readonly List<Tuple<DateTime,double?>> samples = new List<Tuple<DateTime,double?>>();
        private readonly Brush accent = new SolidColorBrush(Color.FromRgb(181,163,255));
        private readonly Brush text = new SolidColorBrush(Color.FromRgb(150,166,188));
        private readonly Pen grid = new Pen(new SolidColorBrush(Color.FromRgb(46,56,73)), 1);
        private readonly LinearGradientBrush shade = new LinearGradientBrush(
            Color.FromArgb(83,158,130,255), Color.FromArgb(0,158,130,255), 90);
        internal int WindowSeconds => samples.Count < 2 ? 10 : Math.Max(10, Math.Min(60,
            (int)Math.Ceiling((samples.Last().Item1 - samples.First().Item1).TotalSeconds / 10) * 10));

        internal void Reset() { samples.Clear(); InvalidateVisual(); }
        internal void Sample(double? value)
        {
            DateTime now = DateTime.UtcNow;
            samples.Add(Tuple.Create(now,value));
            samples.RemoveAll(s => (now - s.Item1).TotalSeconds > 60);
            InvalidateVisual();
        }
        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth - 39, h = ActualHeight - 16;
            if (w < 1 || h < 1) return;
            var readings = samples.Where(s => s.Item2.HasValue).Select(s => s.Item2.Value).ToList();
            double mid = readings.Count == 0 ? 60 : Math.Round((readings.Max()+readings.Min()) / 10) * 5;
            double half = readings.Count == 0 ? 20 : Math.Max(10, Math.Ceiling(readings.Max(t => Math.Abs(mid-t))/5)*5);
            for (int i = 0; i <= 2; i++)
            {
                double y = 8 + h * i / 2;
                dc.DrawLine(grid, new Point(0, y), new Point(w,y));
                var label = new FormattedText((mid + (1 - i) * half).ToString("0") + "°",
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, text,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(label, new Point(w+10, y-label.Height/2));
            }
            if (readings.Count == 0) return;
            DateTime now = samples.Last().Item1;
            var line = new Pen(accent, 2);
            Point? prev = null;
            DateTime last = now;
            foreach (var sample in samples)
            {
                if (!sample.Item2.HasValue) { prev = null; continue; }
                double x = (1 - (now - sample.Item1).TotalSeconds/WindowSeconds) * w;
                double y = 8 + h * (mid + half - sample.Item2.Value) / (half * 2);
                var pt = new Point(x,y);
                if (prev.HasValue && (sample.Item1-last).TotalSeconds < 3)
                {
                    var p = prev.Value;
                    var area = new StreamGeometry();
                    using (var g = area.Open())
                    {
                        g.BeginFigure(p,true,true);
                        g.LineTo(pt,true,false);
                        g.LineTo(new Point(x,h+9),true,false);
                        g.LineTo(new Point(p.X,h+9),true,false);
                    }
                    dc.DrawGeometry(shade,null,area);
                    dc.DrawLine(line,p,pt);
                }
                else dc.DrawEllipse(accent,null,pt,2,2);
                last = sample.Item1;
                prev = pt;
            }
            if (prev.HasValue) dc.DrawEllipse(accent,null,prev.Value,3.5,3.5);
        }
    }
}
