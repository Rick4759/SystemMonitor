using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class InternetSpeedGraph : Control
    {
        readonly bool latency;
        readonly List<InternetSample> points = new List<InternetSample>();
        int? cursor;

        public InternetSpeedGraph(bool latency)
        {
            this.latency = latency;
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            BackColor = Theme.Surface;
            DoubleBuffered = true;
            ResizeRedraw = true;
            AccessibleName = latency ? "測定中のTCP遅延" : "測定中の実効速度";
        }

        public void Reset() { points.Clear(); cursor = null; Invalidate(); }
        public void Add(InternetSample sample) { points.Add(sample); Invalidate(); }
        protected override void OnMouseMove(MouseEventArgs e) { cursor = e.X; Invalidate(); base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { cursor = null; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var plot = Rectangle.FromLTRB(46, 29, Width - 14, Height - 25);
            if (plot.Width < 60 || plot.Height < 20) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            long zero = points.Count == 0 ? 0 : points[0].PhaseStarted;
            double end = points.Count == 0 ? 0 : Seconds(points[points.Count - 1], zero);
            double step = end <= 10 ? 2.5 : end <= 25 ? 5 : 10;
            double horizon = Math.Max(4 * step, Math.Ceiling(end / step) * step);
            double peak = points.Select(item => Metric(item).GetValueOrDefault()).DefaultIfEmpty().Max();
            double limit = AxisLimit(peak);
            using (var rule = new Pen(Theme.Grid))
            {
                for (int row = 0; row <= 4; row++)
                {
                    int y = plot.Bottom - row * plot.Height / 4;
                    g.DrawLine(rule, plot.Left, y, plot.Right, y);
                    Theme.Text(g, (limit * row / 4).ToString("0.#"), Theme.Small,
                        new Rectangle(0, y - 8, plot.Left - 7, 16), Theme.Muted, TextFormatFlags.Right);
                }
                for (double tick = 0; tick <= horizon; tick += step)
                {
                    int x = plot.Left + (int)(tick / horizon * plot.Width);
                    g.DrawLine(rule, x, plot.Top, x, plot.Bottom);
                    Theme.Text(g, tick.ToString("0.#") + "秒", Theme.Small,
                        new Rectangle(x - 23, plot.Bottom + 4, 46, 18), Theme.Muted, TextFormatFlags.HorizontalCenter);
                }
            }
            string units = latency ? "ms" : "Mbps";
            Theme.Text(g, units, Theme.Small, new Rectangle(0, 1, plot.Left - 6, 21), Theme.Muted, TextFormatFlags.Right);
            Legend(g, plot.Left, "下り", Theme.Blue);
            Legend(g, plot.Left + 67, "上り", Theme.Violet);
            if (!points.Any(item => Metric(item).HasValue))
            {
                Theme.Text(g, latency && points.Count > 0 ? "応答時間の取得を待っています" : "測定データがここに表示されます",
                    Theme.Small, plot, Theme.Muted, TextFormatFlags.HorizontalCenter);
                return;
            }

            var saved = g.Save();
            g.SetClip(Rectangle.Inflate(plot, 1, 1));
            InternetSample previous = null;
            PointF point = PointF.Empty;
            foreach (var item in points)
            {
                var value = Metric(item);
                if (!value.HasValue) { previous = null; continue; }
                var current = new PointF(plot.Left + (float)(Seconds(item, zero) / horizon * plot.Width),
                    plot.Bottom - (float)(value.Value / limit * plot.Height));
                Color color = item.Upload ? Theme.Violet : Theme.Blue;
                if (previous != null && previous.PhaseStarted == item.PhaseStarted)
                {
                    using (var brush = new SolidBrush(Color.FromArgb(36, color)))
                        g.FillPolygon(brush, new[] { point, current, new PointF(current.X, plot.Bottom), new PointF(point.X, plot.Bottom) });
                    using (var line = new Pen(color, 2)) g.DrawLine(line, point, current);
                }
                using (var dot = new SolidBrush(color)) g.FillEllipse(dot, current.X - 2.4f, current.Y - 2.4f, 4.8f, 4.8f);
                previous = item;
                point = current;
            }
            g.Restore(saved);

            if (cursor.HasValue && cursor.Value >= plot.Left && cursor.Value <= plot.Right)
            {
                double seconds = (cursor.Value - plot.Left) / (double)plot.Width * horizon;
                var closest = points.Where(item => Metric(item).HasValue).OrderBy(item => Math.Abs(Seconds(item, zero) - seconds)).First();
                double selected = Seconds(closest, zero);
                if (Math.Abs(selected - seconds) <= .65)
                {
                    float x = plot.Left + (float)(selected / horizon * plot.Width);
                    using (var guide = new Pen(Theme.Muted) { DashStyle = DashStyle.Dash })
                        g.DrawLine(guide, x, plot.Top, x, plot.Bottom);
                    string label = string.Format("{0:0.0}秒  {1:0.00} {2}", selected, Metric(closest).GetValueOrDefault(), units);
                    var box = new Rectangle(Math.Max(plot.Left, Math.Min((int)x + 6, plot.Right - 133)), plot.Top + 4, 132, 23);
                    Theme.Box(g, box, 5, Theme.Elevated, Theme.Border);
                    Theme.Text(g, label, Theme.Small, box, Theme.Ink, TextFormatFlags.HorizontalCenter);
                }
            }
        }

        double? Metric(InternetSample item) { return latency ? item.RttMs : item.Mbps; }
        static double Seconds(InternetSample item, long zero) { return (item.Timestamp - zero) / (double)Stopwatch.Frequency; }
        static double AxisLimit(double peak)
        {
            if (peak <= 1) return 1;
            double power = Math.Pow(10, Math.Floor(Math.Log10(peak)));
            double scaled = peak / power;
            return power * (scaled <= 2 ? 2 : scaled <= 5 ? 5 : 10);
        }
        static void Legend(Graphics g, int x, string label, Color color)
        {
            using (var dot = new SolidBrush(color)) g.FillEllipse(dot, x, 10, 7, 7);
            Theme.Text(g, label, Theme.Small, new Rectangle(x + 12, 3, 49, 20), Theme.Muted);
        }
    }
}
