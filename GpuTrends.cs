using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class GpuTrendView : UserControl
    {
        sealed class AdapterHistory
        {
            public Adapter Device;
            public readonly List<ResourceHistorySample> Samples = new List<ResourceHistorySample>();
            public DateTime? SensorTime;
            public long LastSeen;
        }

        const double GiB = 1024d * 1024 * 1024;
        static readonly ResourceTrendMetric[] Metrics = {
            new ResourceTrendMetric("VRAM", "GiB", false, 0, new[] { "専用GPUメモリ" }, 0),
            new ResourceTrendMetric("共有メモリ", "GiB", false, 0, new[] { "共有GPUメモリ" }, 1),
            new ResourceTrendMetric("GPU負荷", "%", false, 100, new[] { "最大エンジン負荷" }, 2),
            new ResourceTrendMetric("温度", "°C", true, 0, new[] { "GPU温度" }, 3),
            new ResourceTrendMetric("電力", "W", true, 0, new[] { "消費電力" }, 4),
            new ResourceTrendMetric("クロック", "MHz", true, 0, new[] { "GPUクロック", "VRAMクロック" }, 5, 6),
            new ResourceTrendMetric("ファン", "%", true, 100, new[] { "ファン速度" }, 7)
        };

        readonly Dictionary<string, AdapterHistory> history = new Dictionary<string, AdapterHistory>(StringComparer.OrdinalIgnoreCase);
        readonly ContextMenuStrip devices = new ContextMenuStrip();
        readonly ThemeButton device = new ThemeButton(IconKind.Gpu) { Text = "GPUを取得中", Dropdown = true,
            Dock = DockStyle.Fill, BackColor = Theme.Surface, Margin = new Padding(0, 0, 8, 0) };
        readonly ThemeButton[] metricButtons, rangeButtons;
        readonly Label latest = MonitorWindow.MakeLabel("", 10, Theme.Ink);
        readonly Label summary = MonitorWindow.MakeLabel("", 9, Theme.Muted);
        readonly Label source = MonitorWindow.MakeLabel("", 9, Theme.Muted);
        readonly ResourceHistoryGraph chart = new ResourceHistoryGraph("GPUの推移グラフ");
        string selected;
        string[] available = new string[0];
        int metric, range = 60;
        long now;

        public GpuTrendView()
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            var root = MonitorWindow.Stack(39, 9, 38, 10, -1);
            Controls.Add(root);
            var controls = Theme.Columns(100, -82, -82);
            controls.Controls.Add(device, 0, 0);
            device.Enabled = false;
            device.Click += (sender, e) => devices.Show(device, new Point(0, device.Height));
            rangeButtons = new[] { "60秒", "5分" }.Select((name, index) => {
                var button = Choice(name, index == 0);
                button.Click += (sender, e) => {
                    range = index == 0 ? 60 : 300;
                    foreach (ThemeButton item in rangeButtons) item.Selected = item == button;
                    Display();
                };
                controls.Controls.Add(button, index + 1, 0);
                return button;
            }).ToArray();
            root.Controls.Add(controls, 0, 0);
            var measures = Theme.Columns(14, 16, 14, 14, 14, 14, 14);
            metricButtons = Metrics.Select((option, index) => {
                var button = Choice(option.Name, index == 0);
                button.Click += (sender, e) => {
                    metric = index;
                    foreach (ThemeButton item in metricButtons) item.Selected = item == button;
                    Display();
                };
                measures.Controls.Add(button, index, 0);
                return button;
            }).ToArray();
            root.Controls.Add(measures, 0, 2);
            var main = MonitorWindow.Stack(28, 27, -1, 25);
            main.BackColor = Theme.Surface;
            var card = new SurfacePanel(Theme.Surface, 12);
            main.Controls.Add(latest, 0, 0);
            main.Controls.Add(summary, 0, 1);
            main.Controls.Add(chart, 0, 2);
            main.Controls.Add(source, 0, 3);
            card.Controls.Add(main);
            root.Controls.Add(card, 0, 4);
            Display();
        }

        static ThemeButton Choice(string text, bool active)
        {
            return new ThemeButton { Text = text, Selected = active, Dock = DockStyle.Fill,
                BackColor = Theme.Canvas, Margin = new Padding(0, 0, 5, 0), Font = Theme.Small };
        }

        public void Record(Snapshot snapshot)
        {
            now = Stopwatch.GetTimestamp();
            var physical = snapshot.Gpus.Where(gpu => gpu.Kind == GraphicsKind.Hardware).ToArray();
            var sensors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string[] row in snapshot.Sensors)
            {
                Adapter matched = MonitorWindow.MatchSensor(physical, row);
                if (matched != null) sensors[matched.Id] = row;
            }
            foreach (Adapter adapter in physical)
            {
                AdapterHistory item;
                if (!history.TryGetValue(adapter.Id, out item)) history[adapter.Id] = item = new AdapterHistory();
                item.Device = adapter;
                item.LastSeen = now;
                item.Samples.Add(new ResourceHistorySample { Time = now, Values = new[] {
                    adapter.Dedicated / GiB, adapter.Shared / GiB, adapter.Engines.Values.Select(value => (double?)value).DefaultIfEmpty(null).Max(),
                    null, null, null, null, null
                } });
                string[] values;
                if (snapshot.SensorTime.HasValue && snapshot.SensorTime != item.SensorTime && sensors.TryGetValue(adapter.Id, out values))
                {
                    item.SensorTime = snapshot.SensorTime;
                    var sample = item.Samples[item.Samples.Count - 1];
                    sample.Values[3] = MonitorData.Number(values[3]);
                    sample.Values[4] = MonitorData.Number(values[8]);
                    sample.Values[5] = MonitorData.Number(values[9]);
                    sample.Values[6] = MonitorData.Number(values[10]);
                    sample.Values[7] = MonitorData.Number(values[11]);
                }
            }
            long cutoff = now - 301 * Stopwatch.Frequency;
            foreach (var id in history.Keys.ToArray())
            {
                var item = history[id];
                if (item.LastSeen < cutoff) history.Remove(id);
                else item.Samples.RemoveAll(sample => sample.Time < cutoff);
            }
            var identifiers = physical.Select(gpu => gpu.Id).ToArray();
            if (!available.SequenceEqual(identifiers, StringComparer.OrdinalIgnoreCase))
            {
                available = identifiers;
                if (!available.Contains(selected, StringComparer.OrdinalIgnoreCase)) selected = available.FirstOrDefault();
                while (devices.Items.Count > 0)
                {
                    var item = devices.Items[0];
                    devices.Items.RemoveAt(0);
                    item.Dispose();
                }
                foreach (var adapter in physical)
                {
                    var option = new ToolStripMenuItem(adapter.Label);
                    option.Click += (sender, e) => { selected = adapter.Id; Display(); };
                    devices.Items.Add(option);
                }
                device.Enabled = physical.Length != 0;
            }
            Display();
        }

        void Display()
        {
            var definition = Metrics[metric];
            AdapterHistory item = null;
            if (selected != null) history.TryGetValue(selected, out item);
            device.Text = item == null ? "物理GPUを取得できませんでした" : item.Device.Label;
            long cutoff = now - range * Stopwatch.Frequency;
            var visible = item == null ? new ResourceHistorySample[0] : item.Samples.Where(point => point.Time >= cutoff).ToArray();
            long fresh = now - (definition.SensorOnly ? 6 : 3) * Stopwatch.Frequency;
            var columns = definition.Columns.Select(index => visible.Where(point => point.Values[index].HasValue).ToArray()).ToArray();
            latest.Text = "現在   " + string.Join("     ", definition.Labels.Select((label, index) => {
                var point = columns[index].LastOrDefault();
                return label + " " + definition.Format(point != null && point.Time >= fresh ? point.Values[definition.Columns[index]] : null);
            }));
            summary.Text = "期間内の最大   " + string.Join("     ", definition.Labels.Select((label, index) =>
                label + " " + definition.Format(columns[index].Select(point => point.Values[definition.Columns[index]]).DefaultIfEmpty(null).Max())));
            double capacity = 0;
            if (item != null && definition.Unit == "GiB")
                capacity = (metric == 0 ? item.Device.DedicatedCapacity : item.Device.SharedCapacity) / GiB;
            if (definition.Unit == "GiB")
                summary.Text += "     縦軸上限 " + (capacity > 0 ? definition.Format(capacity) : "自動（容量未取得）");
            source.Text = definition.SensorOnly
                ? "NVIDIAセンサー · 対応するGPUで約3秒ごとに取得"
                : "Windows GPUカウンター · 約1秒ごとに取得";
            chart.SetData(definition, visible, now, range, capacity);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) devices.Dispose();
            base.Dispose(disposing);
        }
    }
}
