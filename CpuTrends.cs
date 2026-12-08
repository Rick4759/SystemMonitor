using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class CpuTrendView : UserControl
    {
        const string Overall = "_Total";
        static readonly ResourceTrendMetric[] Metrics = {
            new ResourceTrendMetric("使用率", "%", false, 100, new[] { "CPU使用率" }, 0),
            new ResourceTrendMetric("周波数", "MHz", false, 0, new[] { "報告周波数" }, 1),
            new ResourceTrendMetric("ユーザー・カーネル", "%", false, 100, new[] { "ユーザー時間", "カーネル時間" }, 2, 3),
            new ResourceTrendMetric("DPC・割り込み", "%", false, 0, new[] { "DPC時間", "割り込み時間" }, 4, 5)
        };
        readonly Dictionary<string, List<ResourceHistorySample>> history =
            new Dictionary<string, List<ResourceHistorySample>>(StringComparer.OrdinalIgnoreCase);
        readonly ContextMenuStrip processors = new ContextMenuStrip();
        readonly ThemeButton processor = new ThemeButton(IconKind.Cpu) {
            Text = "CPU全体", Dropdown = true, Dock = DockStyle.Fill, BackColor = Theme.Surface, Margin = new Padding(0, 0, 8, 0)
        };
        readonly ThemeButton[] metricButtons, rangeButtons;
        readonly Label latest = MonitorWindow.MakeLabel("", 10, Theme.Ink);
        readonly Label peak = MonitorWindow.MakeLabel("", 9, Theme.Muted);
        readonly Label source = MonitorWindow.MakeLabel("", 9, Theme.Muted);
        readonly ResourceHistoryGraph chart = new ResourceHistoryGraph("CPUの推移グラフ");
        string[] cores = new string[0];
        string selected = Overall;
        int metric, range = 60;
        long now;

        public CpuTrendView()
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            var root = MonitorWindow.Stack(39, 9, 38, 10, -1);
            Controls.Add(root);
            var controls = Theme.Columns(100, -82, -82);
            controls.Controls.Add(processor, 0, 0);
            processor.Enabled = false;
            processor.Click += (sender, e) => processors.Show(processor, new System.Drawing.Point(0, processor.Height));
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

            var measures = Theme.Columns(25, 25, 25, 25);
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
            var content = MonitorWindow.Stack(28, 27, -1, 25);
            content.BackColor = Theme.Surface;
            content.Controls.Add(latest, 0, 0);
            content.Controls.Add(peak, 0, 1);
            content.Controls.Add(chart, 0, 2);
            content.Controls.Add(source, 0, 3);
            var panel = new SurfacePanel(Theme.Surface, 12);
            panel.Controls.Add(content);
            root.Controls.Add(panel, 0, 4);
            Display();
        }

        static ThemeButton Choice(string text, bool selected)
        {
            return new ThemeButton { Text = text, Selected = selected, Dock = DockStyle.Fill,
                BackColor = Theme.Canvas, Margin = new Padding(0, 0, 5, 0), Font = Theme.Small };
        }

        public void Record(Snapshot sample, string[] logicalProcessors)
        {
            now = Stopwatch.GetTimestamp();
            if (!logicalProcessors.SequenceEqual(cores, StringComparer.OrdinalIgnoreCase))
            {
                // Counter providers occasionally omit a row. Preserve the user's selection and accumulated identity in that case.
                var discovered = cores.Concat(logicalProcessors).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(key => key.Split(',')[0].PadLeft(8, '0')).ThenBy(key => key.Split(',').Last().PadLeft(8, '0')).ToArray();
                if (!discovered.SequenceEqual(cores, StringComparer.OrdinalIgnoreCase))
                {
                    cores = discovered;
                    while (processors.Items.Count > 0)
                    {
                        var item = processors.Items[0];
                        processors.Items.RemoveAt(0);
                        item.Dispose();
                    }
                    foreach (var id in new[] { Overall }.Concat(cores))
                    {
                        var item = new ToolStripMenuItem(ProcessorLabel(id));
                        item.Click += (sender, e) => { selected = id; Display(); };
                        processors.Items.Add(item);
                    }
                    processor.Enabled = cores.Length > 0;
                }
            }
            var measuredClocks = logicalProcessors.Select(key => MonitorData.Find(sample.Clock, key))
                .Where(value => value > 0).ToArray();
            Add(Overall, sample, measuredClocks.Length > 0 ? measuredClocks.Average() : MonitorData.Find(sample.Clock, Overall));
            foreach (var key in cores) Add(key, sample, MonitorData.Find(sample.Clock, key));
            long cutoff = now - 301 * Stopwatch.Frequency;
            foreach (var points in history.Values) points.RemoveAll(point => point.Time < cutoff);
            Display();
        }

        void Add(string key, Snapshot sample, double? frequency)
        {
            List<ResourceHistorySample> points;
            if (!history.TryGetValue(key, out points)) history[key] = points = new List<ResourceHistorySample>();
            points.Add(new ResourceHistorySample { Time = now, Values = new[] {
                MonitorData.Find(sample.Cpu, key), frequency,
                MonitorData.Find(sample.CpuUser, key), MonitorData.Find(sample.CpuKernel, key),
                MonitorData.Find(sample.Dpc, key), MonitorData.Find(sample.Interrupt, key)
            } });
        }

        void Display()
        {
            var option = Metrics[metric];
            processor.Text = ProcessorLabel(selected);
            long cutoff = now - range * Stopwatch.Frequency;
            List<ResourceHistorySample> values;
            var visible = history.TryGetValue(selected, out values)
                ? values.Where(point => point.Time >= cutoff).ToArray() : new ResourceHistorySample[0];
            var last = visible.LastOrDefault();
            latest.Text = "現在   " + Describe(option, column => last == null ? null : last.Values[column]);
            peak.Text = "期間内の最大   " + Describe(option, column => visible.Select(point => point.Values[column]).DefaultIfEmpty(null).Max());
            source.Text = metric == 1 && selected == Overall
                ? "報告周波数を取得できた論理プロセッサの平均 · 約1秒ごと"
                : "Windows CPUカウンター · 約1秒ごとに取得";
            chart.SetData(option, visible, now, range);
        }

        static string Describe(ResourceTrendMetric option, Func<int, double?> value)
        {
            return string.Join("     ", option.Labels.Select((label, index) => label + " " + option.Format(value(option.Columns[index]))));
        }

        static string ProcessorLabel(string key)
        {
            if (key == Overall) return "CPU全体  ·  " + MonitorData.CpuName;
            var parts = key.Split(',');
            return parts.Length == 2 ? "論理プロセッサ " + parts[1] + "  ·  グループ " + parts[0] : "論理プロセッサ " + key;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) processors.Dispose();
            base.Dispose(disposing);
        }
    }
}
