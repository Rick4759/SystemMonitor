using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class ResourceHistorySample
    {
        public long Time;
        public double?[] Values;
    }

    sealed class ResourceTrendMetric
    {
        public readonly string Name, Unit;
        public readonly string[] Labels;
        public readonly int[] Columns;
        public readonly bool SensorOnly;
        public readonly double FixedScale;

        public ResourceTrendMetric(string name, string unit, bool sensorOnly, double fixedScale, string[] labels, params int[] columns)
        {
            Name = name;
            Unit = unit;
            SensorOnly = sensorOnly;
            FixedScale = fixedScale;
            Labels = labels;
            Columns = columns;
        }

        public string Format(double? value)
        {
            return value.HasValue ? value.Value.ToString(Unit == "GiB" ? "0.000" : "0.0") + " " + Unit : "—";
        }
    }

    sealed class ResourceHistoryGraph : Control
    {
        static readonly Color[] Colors = { Theme.Blue, Theme.Violet };
        ResourceHistorySample[] points = new ResourceHistorySample[0];
        ResourceTrendMetric metric;
        long now;
        int range;
        int? cursor;
        double capacity;

        public ResourceHistoryGraph(string accessibleName)
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            BackColor = Theme.Surface;
            DoubleBuffered = true;
            ResizeRedraw = true;
            AccessibleName = accessibleName;
        }

        public void SetData(ResourceTrendMetric definition, ResourceHistorySample[] data, long timestamp, int seconds, double capacity = 0)
        {
            metric = definition;
            points = data;
            now = timestamp;
            range = seconds;
            this.capacity = capacity;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e) { cursor = e.X; Invalidate(); base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { cursor = null; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var plot = Rectangle.FromLTRB(56, 32, Width - 20, Height - 31);
            if (metric == null || plot.Width < 80 || plot.Height < 25) return;
            var graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var sampled = points.Where(point => metric.Columns.Any(index => point.Values[index].HasValue)).ToArray();
            double limit = capacity > 0 ? capacity : metric.FixedScale;
            bool showScale = limit > 0 || sampled.Length > 0;
            if (limit <= 0)
            {
                double peak = points.SelectMany(point => metric.Columns.Select(column => point.Values[column].GetValueOrDefault()))
                    .DefaultIfEmpty().Max();
                double minimum = metric.Unit == "GiB" ? .25 : metric.Unit == "%" ? .1 : 1;
                limit = AxisLimit(peak, minimum);
            }
            using (var rules = new Pen(Theme.Grid))
            {
                for (int tick = 0; tick <= 4; tick++)
                {
                    int y = plot.Bottom - tick * plot.Height / 4;
                    graphics.DrawLine(rules, plot.Left, y, plot.Right, y);
                    if (showScale)
                        Theme.Text(graphics, (limit * tick / 4).ToString(capacity > 0 && tick == 4 ? "0.000" : limit < 1 ? "0.###" : "0.##"), Theme.Small,
                            new Rectangle(0, y - 9, 48, 18), Theme.Muted, TextFormatFlags.Right);
                }
                for (int tick = 0; tick <= 5; tick++)
                {
                    int x = plot.Left + tick * plot.Width / 5;
                    graphics.DrawLine(rules, x, plot.Top, x, plot.Bottom);
                    int seconds = (5 - tick) * range / 5;
                    string label = seconds == 0 ? "現在" : range == 60 ? seconds + "秒前" : seconds / 60 + "分前";
                    Theme.Text(graphics, label, Theme.Small, new Rectangle(x - 25, plot.Bottom + 5, 50, 20),
                        Theme.Muted, TextFormatFlags.HorizontalCenter);
                }
            }
            Theme.Text(graphics, metric.Unit, Theme.Small, new Rectangle(0, 0, 48, 24), Theme.Muted, TextFormatFlags.Right);
            for (int index = 0; index < metric.Labels.Length; index++)
            {
                int x = plot.Left + index * 132;
                using (var dot = new SolidBrush(Colors[index])) graphics.FillEllipse(dot, x, 9, 7, 7);
                Theme.Text(graphics, metric.Labels[index], Theme.Small, new Rectangle(x + 12, 0, 116, 24), Theme.Ink);
                DrawSeries(graphics, plot, index, limit);
            }
            if (sampled.Length == 0)
            {
                Theme.Text(graphics, "この項目の測定データがありません", Theme.Small, plot, Theme.Muted, TextFormatFlags.HorizontalCenter);
                return;
            }
            if (!cursor.HasValue || cursor.Value < plot.Left || cursor.Value > plot.Right) return;
            var nearest = sampled.OrderBy(point => Math.Abs(X(plot, point.Time) - cursor.Value)).First();
            float at = X(plot, nearest.Time);
            if (Math.Abs(at - cursor.Value) > Math.Max(10, plot.Width * 4d / range)) return;
            using (var rule = new Pen(Theme.Muted) { DashStyle = DashStyle.Dash })
                graphics.DrawLine(rule, at, plot.Top, at, plot.Bottom);
            string caption = string.Format("{0:0.0}秒前   {1}", (now - nearest.Time) / (double)Stopwatch.Frequency,
                string.Join("  /  ", metric.Columns.Select(index => metric.Format(nearest.Values[index]))));
            var info = new Rectangle(Math.Max(plot.Left, Math.Min((int)at + 6, plot.Right - 249)), plot.Top + 4, 248, 23);
            Theme.Box(graphics, info, 5, Theme.Elevated, Theme.Border);
            Theme.Text(graphics, caption, Theme.Small, info, Theme.Ink, TextFormatFlags.HorizontalCenter);
        }

        void DrawSeries(Graphics graphics, Rectangle plot, int series, double limit)
        {
            var state = graphics.Save();
            graphics.SetClip(Rectangle.Inflate(plot, 1, 1));
            using (var pen = new Pen(Colors[series], 2))
            using (var area = new SolidBrush(Color.FromArgb(35, Colors[series])))
            using (var dot = new SolidBrush(Colors[series]))
            {
                PointF? previous = null;
                long previousTime = 0;
                foreach (var point in points)
                {
                    double? value = point.Values[metric.Columns[series]];
                    if (!value.HasValue) continue;
                    var location = new PointF(X(plot, point.Time), plot.Bottom - (float)(value.Value / limit * plot.Height));
                    if (previous.HasValue && point.Time - previousTime <= (metric.SensorOnly ? 6 : 3) * Stopwatch.Frequency)
                    {
                        graphics.FillPolygon(area, new[] { previous.Value, location, new PointF(location.X, plot.Bottom),
                            new PointF(previous.Value.X, plot.Bottom) });
                        graphics.DrawLine(pen, previous.Value, location);
                    }
                    else graphics.FillEllipse(dot, location.X - 2, location.Y - 2, 4, 4);
                    previous = location;
                    previousTime = point.Time;
                }
                if (previous.HasValue) graphics.FillEllipse(dot, previous.Value.X - 3, previous.Value.Y - 3, 6, 6);
            }
            graphics.Restore(state);
        }

        float X(Rectangle plot, long time)
        {
            return plot.Right - (float)((now - time) / (double)Stopwatch.Frequency * plot.Width / range);
        }

        static double AxisLimit(double peak, double minimum)
        {
            if (peak <= minimum) return minimum;
            double power = Math.Pow(10, Math.Floor(Math.Log10(peak)));
            double scale = peak / power;
            return power * (scale <= 2 ? 2 : scale <= 5 ? 5 : 10);
        }
    }
}
