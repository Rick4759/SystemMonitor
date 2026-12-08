using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SystemMonitor
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string diagnostics = args.Length == 2 && args[0] == "--diagnostics" ? args[1] : null;
            using (var window = new MonitorWindow(diagnostics)) Application.Run(window);
        }
    }

    sealed class MonitorWindow : Form
    {
        internal static readonly Color Background = Theme.Canvas;
        internal static readonly Color Surface = Theme.Surface;
        internal static readonly Color Border = Theme.Border;
        internal static readonly Color Ink = Theme.Ink;
        internal static readonly Color Muted = Theme.Muted;
        static readonly string[] PageHints = {
            "CPU・GPU・メモリの負荷と直近60秒の推移", "論理プロセッサの負荷・周波数・割り込み処理",
            "グラフィックスエンジン・ビデオメモリ・センサー", "物理メモリ・コミット・ページングの内訳",
            "プロセスごとのCPU・GPU・メモリ使用量", "物理ディスクの転送速度と応答時間",
            "接続状況・アダプター別の転送速度・ゲートウェイ応答",
            "CPU・メモリ・GPU・ストレージなどの動作を確認"
        };
        static readonly IconKind[] PageIcons = { IconKind.Overview, IconKind.Cpu, IconKind.Gpu, IconKind.Memory,
            IconKind.Process, IconKind.Disk, IconKind.Transfer, IconKind.Health };
        const int HealthPage = 7;

        readonly MonitorData source = new MonitorData();
        readonly Timer tick = new Timer { Interval = 1000 };
        readonly Label status = MakeLabel("取得を開始しています…", 9, Muted);
        readonly Label pageTitle = MakeLabel("", 26, Ink), pageHint = MakeLabel("", 10, Muted);
        readonly Label machineGpu = MakeLabel("—", 10, Ink), availableRam = MakeLabel("—", 10, Ink);
        readonly Label activeProcesses = MakeLabel("—", 10, Ink);
        readonly LiveBadge live = new LiveBadge();
        readonly HistoryChart chart = new HistoryChart(Theme.Blue, Theme.Violet, Theme.Teal);
        readonly MetricCard cpuCard = new MetricCard("CPU", Theme.Blue, IconKind.Cpu);
        readonly MetricCard gpuCard = new MetricCard("GPU", Theme.Violet, IconKind.Gpu);
        readonly MetricCard ramCard = new MetricCard("メモリ", Theme.Teal, IconKind.Memory);
        readonly StatTile ramUsed = new StatTile("物理メモリ使用中", Theme.Teal),
            ramAvailable = new StatTile("利用可能", Theme.Blue), ramCommit = new StatTile("コミット", Theme.Violet);
        readonly CoreMap coreMap = new CoreMap();
        readonly Label cpuSummary = MakeLabel("", 11, Ink);
        readonly Label gpuNote = MakeLabel("", 9, Muted);
        readonly Label sensorNote = MakeLabel("", 9, Muted);
        readonly Label processNote = MakeLabel("", 9, Muted);
        readonly TextBox search = new TextBox();
        readonly TableLayoutPanel navigation = new TableLayoutPanel();
        readonly Panel pageHost = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        readonly List<Panel> pages = new List<Panel>();
        readonly List<ThemeButton> pageButtons = new List<ThemeButton>();
        readonly DataGridView cpu, gpus, engines, sensors, memory, processes, disk;
        readonly ThemeButton physicalGpu = new ThemeButton { Text = "物理GPU", Selected = true };
        readonly ThemeButton otherGpu = new ThemeButton { Text = "仮想・ソフトウェア" };
        readonly GpuTrendView gpuTrends = new GpuTrendView();
        readonly CpuTrendView cpuTrends = new CpuTrendView();
        readonly NetworkView network = new NetworkView();
        readonly HealthView health;
        readonly string diagnostics;
        readonly string overlaySettingsPath;
        readonly ThemeButton overlayButton = new ThemeButton(IconKind.Line) { Text = "常時表示HUD", Dock = DockStyle.Fill,
            Margin = new Padding(0, 32, 10, 32), BackColor = Theme.Canvas };
        OverlayOptions overlayOptions;
        MonitorOverlay overlay;
        NotifyIcon tray;
        ContextMenuStrip trayMenu;
        Snapshot latest;
        bool reading, closed, closeAfterCheck, showOtherGpu;
        int samples, sort = 2, selectedPage = -1;
        bool descending = true;

        public MonitorWindow(string diagnosticsPath, string settingsPath = null)
        {
            diagnostics = diagnosticsPath;
            overlaySettingsPath = settingsPath ?? OverlayOptions.DefaultPath;
            overlayOptions = diagnostics == null ? OverlayOptions.Load(overlaySettingsPath) : new OverlayOptions();
            Text = "System Monitor";
            Icon = AppIcon.Window;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1330, 830);
            MinimumSize = new Size(1040, 685);
            StartPosition = FormStartPosition.CenterScreen;
            Font = Theme.Body;
            BackColor = Background;
            ForeColor = Ink;

            var root = Theme.Columns(-198, 100);
            Controls.Add(root);
            var rail = Stack(77, -1);
            rail.Padding = new Padding(13, 6, 14, 0);
            rail.BackColor = Theme.Rail;
            rail.Controls.Add(new BrandMark(), 0, 0);
            rail.Controls.Add(navigation, 0, 1);
            root.Controls.Add(rail, 0, 0);
            navigation.Dock = DockStyle.Fill;
            navigation.Margin = new Padding(0);
            navigation.ColumnCount = 1;
            navigation.RowCount = 10;
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 9; i++)
                navigation.RowStyles.Add(new RowStyle(SizeType.Absolute, i == HealthPage ? 14 : 49));
            navigation.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var workspace = Stack(101, -1, 35);
            workspace.Padding = new Padding(24, 0, 24, 0);
            root.Controls.Add(workspace, 1, 0);
            var header = Theme.Columns(100, -137, -132);
            var headings = Stack(15, 47, 25, -1);
            pageTitle.Font = Theme.Title;
            headings.Controls.Add(pageTitle, 0, 1);
            headings.Controls.Add(pageHint, 0, 2);
            header.Controls.Add(headings, 0, 0);
            overlayButton.Click += (sender, e) => ConfigureOverlay();
            header.Controls.Add(overlayButton, 1, 0);
            header.Controls.Add(live, 2, 0);
            workspace.Controls.Add(header, 0, 0);
            workspace.Controls.Add(pageHost, 0, 1);
            workspace.Controls.Add(status, 0, 2);

            var overview = Page("リソース概要", 142, 15, -1);
            cpuCard.Click += (sender, e) => SelectPage(1);
            gpuCard.Click += (sender, e) => SelectPage(2);
            ramCard.Click += (sender, e) => SelectPage(3);
            overview.Controls.Add(Tiles(cpuCard, gpuCard, ramCard), 0, 0);
            var dashboard = Theme.Columns(100, -15, -246);
            var history = new SurfacePanel(Surface, 12);
            var historyLayout = Stack(42, -1);
            historyLayout.BackColor = Surface;
            history.Controls.Add(historyLayout);
            var filters = Theme.Columns(100, -255);
            var filterRow = Theme.Columns(25, 25, 25, 25);
            var filterButtons = new[] { "全体", "CPU", "GPU", "メモリ" }.Select((label, index) => {
                var button = new ThemeButton { Text = label, Dock = DockStyle.Fill, BackColor = Surface,
                    Accent = new[] { Theme.Teal, Theme.Blue, Theme.Violet, Theme.Teal }[index], Margin = new Padding(3, 3, 0, 5),
                    Font = Theme.Small, Selected = index == 0 };
                filterRow.Controls.Add(button, index, 0);
                return button;
            }).ToArray();
            for (int i = 0; i < filterButtons.Length; i++)
            {
                int index = i;
                filterButtons[i].Click += (sender, e) => {
                    for (int j = 0; j < filterButtons.Length; j++) filterButtons[j].Selected = j == index;
                    chart.ShowSeries(index - 1);
                };
            }
            var historyTitle = MakeLabel("使用率の推移", 12, Ink);
            historyTitle.Font = Theme.Heading;
            filters.Controls.Add(historyTitle, 0, 0);
            filters.Controls.Add(filterRow, 1, 0);
            historyLayout.Controls.Add(filters, 0, 0);
            historyLayout.Controls.Add(chart, 0, 1);
            dashboard.Controls.Add(history, 0, 0);
            dashboard.Controls.Add(SystemSummary(), 2, 0);
            overview.Controls.Add(dashboard, 0, 2);

            var cpuPage = Page("CPU", 40, 10, -1);
            var cpuDetails = Stack(184, 12, -1);
            AddTrendTabs(cpuPage, cpuTrends, cpuDetails);
            var processorLayout = Stack(28, -1);
            processorLayout.Controls.Add(cpuSummary, 0, 0);
            processorLayout.Controls.Add(coreMap, 0, 1);
            cpuDetails.Controls.Add(Section("論理プロセッサの負荷", processorLayout, 30), 0, 0);
            cpu = Table("論理プロセッサ", "使用率", "報告周波数", "DPC時間", "割り込み時間");
            GridMeter(cpu, 1, Theme.Blue);
            cpuDetails.Controls.Add(Section("プロセッサ別の詳細", cpu), 0, 2);

            var gpuPage = Page("GPU", 40, 10, -1);
            var gpuDetails = Stack(188, 10, -1, 10, 133);
            AddTrendTabs(gpuPage, gpuTrends, gpuDetails);
            gpus = Table("アダプター", "最大エンジン負荷", "専用メモリ", "共有メモリ");
            gpus.Columns[0].FillWeight = 210;
            GridMeter(gpus, 1, Theme.Violet);
            var gpuHeader = Theme.Columns(100, -114, -184);
            gpuHeader.Controls.Add(gpuNote, 0, 0);
            gpuHeader.Controls.Add(physicalGpu, 1, 0);
            gpuHeader.Controls.Add(otherGpu, 2, 0);
            foreach (var button in new[] { physicalGpu, otherGpu })
            {
                button.Dock = DockStyle.Fill;
                button.BackColor = Surface;
                button.Accent = Theme.Violet;
                button.Margin = new Padding(4, 0, 0, 6);
                button.Click += (sender, e) => {
                    showOtherGpu = sender == otherGpu;
                    physicalGpu.Selected = !showOtherGpu;
                    otherGpu.Selected = showOtherGpu;
                    if (latest != null) ShowGpu(latest);
                };
            }
            gpuDetails.Controls.Add(Section(gpuHeader, gpus, 39), 0, 0);
            engines = Table("アダプター", "エンジン名・番号", "使用率");
            engines.Columns[0].FillWeight = 170;
            GridMeter(engines, 2, Theme.Violet);
            gpuDetails.Controls.Add(Section("エンジン別の負荷", engines), 0, 2);
            sensors = Table("NVIDIA GPU", "温度", "電力", "GPU周波数", "VRAM周波数", "ファン", "GPU負荷", "VRAM使用量");
            sensors.Columns[0].FillWeight = 260;
            sensors.Columns[3].MinimumWidth = 85;
            sensors.Columns[4].MinimumWidth = 95;
            sensors.Columns[7].FillWeight = 140;
            gpuDetails.Controls.Add(Section(sensorNote, sensors, 31), 0, 4);

            var ramPage = Page("メモリ", 91, 13, -1);
            ramPage.Controls.Add(Tiles(ramUsed, ramAvailable, ramCommit), 0, 0);
            memory = Table("項目", "現在値", "内容");
            memory.Columns[2].FillWeight = 210;
            ramPage.Controls.Add(Section("メモリの内訳", memory), 0, 2);

            var procPage = Page("プロセス", -1);
            var searchRow = Theme.Columns(-132, -230, 100);
            searchRow.BackColor = Surface;
            searchRow.Controls.Add(MakeLabel("名前・PIDで検索", 10, Ink), 0, 0);
            search.BackColor = Surface;
            search.ForeColor = Ink;
            search.BorderStyle = BorderStyle.FixedSingle;
            search.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            search.AccessibleName = "名前・PIDで検索";
            search.TextChanged += (sender, e) => ShowProcesses();
            searchRow.Controls.Add(search, 1, 0);
            processes = Table("プロセス名", "PID", "CPU", "GPU", "作業セット", "プライベート", "専用GPU", "共有GPU", "スレッド", "ハンドル");
            processes.Columns[0].FillWeight = 190;
            processes.Columns[0].MinimumWidth = 104;
            GridMeter(processes, 2, Theme.Blue);
            GridMeter(processes, 3, Theme.Violet);
            foreach (DataGridViewColumn column in processes.Columns) column.SortMode = DataGridViewColumnSortMode.Programmatic;
            processes.Columns[sort].HeaderCell.SortGlyphDirection = SortOrder.Descending;
            processes.ColumnHeaderMouseClick += (sender, e) => {
                if (sort == e.ColumnIndex) descending = !descending;
                else { processes.Columns[sort].HeaderCell.SortGlyphDirection = SortOrder.None; sort = e.ColumnIndex; descending = sort != 0; }
                processes.Columns[sort].HeaderCell.SortGlyphDirection = descending ? SortOrder.Descending : SortOrder.Ascending;
                ShowProcesses();
            };
            processes.SelectionChanged += (sender, e) => UpdateProcessNote();
            var processBody = Stack(32, -1);
            processBody.Controls.Add(processNote, 0, 0);
            processBody.Controls.Add(new GridViewport(processes), 0, 1);
            procPage.Controls.Add(Section(searchRow, processBody, 43), 0, 0);

            var io = Page("ディスク", -1);
            disk = Table("ディスク", "読み取り", "書き込み", "読込応答", "書込応答", "未完了要求数");
            io.Controls.Add(Section("物理ディスク", disk), 0, 0);
            var networkPage = Page("通信", -1);
            networkPage.Controls.Add(network, 0, 0);

            var healthPage = Page("部品診断", -1);
            health = new HealthView();
            healthPage.Controls.Add(health, 0, 0);
            health.Finished += (sender, e) => { if (closeAfterCheck) Close(); };
            SelectPage(0);
            tick.Tick += (sender, e) => RefreshSample();
            Shown += (sender, e) => { ApplyOverlay(); tick.Start(); RefreshSample(); };
            FormClosing += (sender, e) => {
                if (!health.IsRunning) return;
                closeAfterCheck = true;
                if (overlay != null) overlay.Hide();
                health.Stop();
                e.Cancel = true;
            };
            FormClosed += (sender, e) => {
                closed = true;
                tick.Dispose();
                if (overlay != null) overlay.Dispose();
                if (tray != null) tray.Dispose();
                if (trayMenu != null) trayMenu.Dispose();
                if (!reading) source.Dispose();
            };
        }

        void ConfigureOverlay()
        {
            using (var dialog = new OverlaySettings(overlayOptions, latest))
            {
                dialog.PreviewChanged += settings => {
                    EnsureOverlay();
                    overlay.Configure(settings, latest, true);
                };
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    overlayOptions = dialog.Settings;
                    SaveOverlay();
                }
                ApplyOverlay();
            }
        }

        void EnsureOverlay()
        {
            if (overlay != null) return;
            overlay = new MonitorOverlay();
            overlay.PositionChanged += SaveOverlay;
        }

        void ApplyOverlay()
        {
            if (overlayOptions.Enabled)
            {
                EnsureOverlay();
                if (tray == null)
                {
                    trayMenu = new ContextMenuStrip();
                    trayMenu.Items.Add("System Monitorを開く", null, (sender, e) => RestoreWindow());
                    trayMenu.Items.Add("HUD設定", null, (sender, e) => { RestoreWindow(); ConfigureOverlay(); });
                    trayMenu.Items.Add("HUDを非表示", null, (sender, e) => {
                        overlayOptions.Enabled = false;
                        RestoreWindow();
                        ApplyOverlay();
                        SaveOverlay();
                    });
                    trayMenu.Items.Add(new ToolStripSeparator());
                    trayMenu.Items.Add("終了", null, (sender, e) => Close());
                    tray = new NotifyIcon { Text = "System Monitor HUD", Icon = AppIcon.Window, ContextMenuStrip = trayMenu };
                    tray.DoubleClick += (sender, e) => RestoreWindow();
                }
            }
            if (overlay != null) overlay.Configure(overlayOptions, latest);
            if (tray != null) tray.Visible = overlayOptions.Enabled;
            overlayButton.Selected = overlayOptions.Enabled;
        }

        void RestoreWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void SaveOverlay()
        {
            if (!overlayOptions.Save(overlaySettingsPath))
                MessageBox.Show(this, "HUDの設定を保存できませんでした。今回の起動中は設定が適用されます。",
                    "常時表示 HUD", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        async void RefreshSample()
        {
            if (reading || closed) return;
            reading = true;
            try
            {
                Snapshot sample = await Task.Run(() => source.Read());
                if (closed) return;
                latest = sample;
                if (overlay != null) overlay.UpdateReadings(sample);
                RenderSample(sample);
                if (diagnostics != null && ++samples == 4)
                {
                    SaveDiagnostics(sample);
                    Close();
                }
            }
            catch (Exception error)
            {
                if (!closed)
                {
                    live.SetState("更新できません", Theme.Amber);
                    status.Text = "更新に失敗しました　" + error.Message;
                }
                if (diagnostics != null)
                {
                    File.WriteAllText(Path.Combine(diagnostics, "error.txt"), error.ToString());
                    Close();
                }
            }
            finally
            {
                reading = false;
                if (closed) source.Dispose();
            }
        }

        void RenderSample(Snapshot s)
        {
            live.SetState("ライブ監視中", Theme.Teal);
            status.Text = string.Format("最終更新 {0:HH:mm:ss}     約1秒間隔     — 取得不可", s.Time);
            cpuCard.UpdateValue(s.CpuTotal, string.Format("{0} 論理プロセッサ", MonitorData.LogicalProcessors));
            Adapter hottest = s.Gpus.Where(gpu => gpu.Kind == GraphicsKind.Hardware && gpu.Engines.Count > 0)
                .OrderByDescending(gpu => gpu.Engines.Values.Max()).FirstOrDefault();
            gpuCard.UpdateValue(s.GpuTotal, hottest != null ? "最大エンジン負荷" :
                s.GpuTotal.HasValue ? "NVIDIA ドライバー値" : "使用率を取得できません");
            ramCard.UpdateValue(s.RamPercent, s.Memory.HasValue
                ? Bytes(s.Memory.Value.Bytes(s.Memory.Value.Physical) - s.Memory.Value.Bytes(s.Memory.Value.Available)) + " / " + Bytes(s.Memory.Value.Bytes(s.Memory.Value.Physical))
                : "物理メモリ");
            var installedGpu = hottest ?? s.Gpus.FirstOrDefault(gpu => gpu.Kind == GraphicsKind.Hardware);
            machineGpu.Text = installedGpu == null ? "—" : installedGpu.Label;
            availableRam.Text = s.Memory.HasValue ? Bytes(s.Memory.Value.Bytes(s.Memory.Value.Available)) : "—";
            activeProcesses.Text = (s.Memory.HasValue ? s.Memory.Value.ProcessCount.ToString("N0") : s.Processes.Count.ToString("N0")) + " 件";
            chart.Add(s);

            cpuSummary.Text = MonitorData.CpuName + "    ·    " + MonitorData.LogicalProcessors + " 論理プロセッサ    ·    全体 " + Percent(s.CpuTotal);
            var coreKeys = s.Cpu.Keys.Concat(s.Clock.Keys).Concat(s.Dpc.Keys).Concat(s.Interrupt.Keys)
                .Concat(s.CpuUser.Keys).Concat(s.CpuKernel.Keys)
                .Distinct().Where(key => !key.EndsWith("_Total", StringComparison.OrdinalIgnoreCase))
                .OrderBy(key => key.Split(',')[0].PadLeft(8, '0')).ThenBy(key => key.Split(',').Last().PadLeft(8, '0')).ToArray();
            coreMap.SetReadings(coreKeys.Select(key => new KeyValuePair<string, double?>(key, MonitorData.Find(s.Cpu, key))));
            Fill(cpu, coreKeys.Select(key => new[] { key, Percent(MonitorData.Find(s.Cpu, key)),
                Format(MonitorData.Find(s.Clock, key), "0", " MHz"), Percent(MonitorData.Find(s.Dpc, key)), Percent(MonitorData.Find(s.Interrupt, key)) }));

            cpuTrends.Record(s, coreKeys);
            gpuTrends.Record(s);
            ShowGpu(s);
            ShowMemory(s);
            if (selectedPage == 4) ShowProcesses();
            var diskKeys = s.DiskRead.Keys.Concat(s.DiskWrite.Keys).Concat(s.DiskQueue.Keys).Distinct().OrderBy(key => key);
            Fill(disk, diskKeys.Select(key => new[] { key == "_Total" ? "合計" : key,
                Speed(MonitorData.Find(s.DiskRead, key)), Speed(MonitorData.Find(s.DiskWrite, key)),
                Format(MonitorData.Find(s.DiskReadLatency, key) * 1000, "0.00", " ms"),
                Format(MonitorData.Find(s.DiskWriteLatency, key) * 1000, "0.00", " ms"),
                Format(MonitorData.Find(s.DiskQueue, key), "0", "") }));
            network.UpdateSnapshot(s.Network);
        }

        void ShowGpu(Snapshot s)
        {
            var physical = s.Gpus.Where(gpu => gpu.Kind == GraphicsKind.Hardware).ToArray();
            var other = s.Gpus.Where(gpu => gpu.Kind != GraphicsKind.Hardware).ToArray();
            physicalGpu.Text = "物理GPU  " + physical.Select(gpu => gpu.Number).Distinct().Count();
            otherGpu.Text = "仮想・ソフトウェア  " + other.Length;
            var displayed = showOtherGpu ? other : physical;
            gpuNote.Text = displayed.Length == 0 ? "表示できるアダプターがありません" :
                showOtherGpu ? "仮想ディスプレイ・ソフトウェア描画" : "グラフィックスアダプター";
            Fill(gpus, displayed.Select(gpu => new[] { GpuLabel(gpu), Percent(gpu.Engines.Values.Select(value => (double?)value).DefaultIfEmpty(null).Max()),
                Capacity(gpu.Dedicated, showOtherGpu ? 0 : gpu.DedicatedCapacity), Capacity(gpu.Shared, showOtherGpu ? 0 : gpu.SharedCapacity) }));
            Fill(engines, displayed.SelectMany(gpu => gpu.Engines
                .OrderBy(engine => engine.Key.Split('·')[0]).ThenBy(engine => engine.Key.Split('·').Last().Trim().PadLeft(6, '0'))
                .Select(engine => new[] { GpuLabel(gpu), engine.Key, Percent(engine.Value) })));
            sensorNote.Text = s.SensorTime.HasValue
                ? "NVIDIA センサー   ·   " + s.SensorTime.Value.ToString("HH:mm:ss") + " 取得"
                : "NVIDIA センサー   ·   取得不可";
            Fill(sensors, s.Sensors.Select(row => new[] {
                SensorLabel(physical, row), Sensor(row[3], " °C"), Sensor(row[8], " W"), Sensor(row[9], " MHz"),
                Sensor(row[10], " MHz"), Sensor(row[11], " %"), Sensor(row[4], " %"),
                Sensor(row[6], "") + " / " + Sensor(row[7], " MiB") }));
        }

        static string GpuLabel(Adapter gpu)
        {
            if (gpu.Kind == GraphicsKind.Virtual) return "仮想  ·  " + gpu.Name;
            if (gpu.Kind == GraphicsKind.Software) return "ソフトウェア  ·  " + gpu.Name;
            return gpu.Label;
        }

        static string SensorLabel(Adapter[] physical, string[] values)
        {
            var adapter = MatchSensor(physical, values);
            return adapter == null ? values[1] : "GPU " + adapter.Number + "  ·  " + values[1];
        }

        internal static Adapter MatchSensor(Adapter[] physical, string[] values)
        {
            string bus = values[12];
            int colon = bus.IndexOf(':');
            var matched = physical.Where(gpu => gpu.Bus != null && colon >= 0 &&
                string.Equals(gpu.Bus, bus.Substring(colon + 1), StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return matched.Select(gpu => gpu.Number).Distinct().Count() == 1
                ? matched.FirstOrDefault(gpu => gpu.Id.EndsWith("_phys_0", StringComparison.OrdinalIgnoreCase)) ?? matched[0] : null;
        }

        void ShowMemory(Snapshot s)
        {
            if (!s.Memory.HasValue) { Fill(memory, new string[0][]); return; }
            MemoryInfo m = s.Memory.Value;
            ramUsed.SetValue(Bytes(m.Bytes(m.Physical) - m.Bytes(m.Available)), "合計 " + Bytes(m.Bytes(m.Physical)));
            ramAvailable.SetValue(Bytes(m.Bytes(m.Available)), "直ちに再利用できるメモリ");
            ramCommit.SetValue(Bytes(m.Bytes(m.Commit)), "上限 " + Bytes(m.Bytes(m.CommitLimit)));
            Fill(memory, new[] {
                new[] { "物理メモリ使用中", Bytes(m.Bytes(m.Physical) - m.Bytes(m.Available)), "物理メモリ合計から利用可能分を引いた値" },
                new[] { "物理メモリ利用可能", Bytes(m.Bytes(m.Available)), "直ちに再利用できるメモリ" },
                new[] { "物理メモリ合計", Bytes(m.Bytes(m.Physical)), "Windowsから利用可能な物理メモリの総量" },
                new[] { "コミット / 上限", Bytes(m.Bytes(m.Commit)) + " / " + Bytes(m.Bytes(m.CommitLimit)), "Windowsが割り当てを約束したメモリとその上限" },
                new[] { "コミット最大値", Bytes(m.Bytes(m.CommitPeak)), "Windows起動後のコミットの最大値" },
                new[] { "システムキャッシュ", Bytes(m.Bytes(m.Cache)), "スタンバイリストとシステムの作業セット" },
                new[] { "ページプール", Bytes(m.Bytes(m.Paged)), "ページアウト可能なカーネルメモリ" },
                new[] { "非ページプール", Bytes(m.Bytes(m.NonPaged)), "物理RAMに保持されるカーネルメモリ" },
                new[] { "ページ読み込み / 書き出し", Format(s.PagesIn, "N0", "") + " / " + Format(s.PagesOut, "N0", " ページ/s"), "ハードページフォールト解消の読み込み / 物理RAM解放の書き出し" },
                new[] { "プロセス / スレッド", m.ProcessCount.ToString("N0") + " / " + m.ThreadCount.ToString("N0"), "システム全体の合計" }
            });
        }

        void ShowProcesses()
        {
            if (latest == null) return;
            string filter = search.Text.Trim();
            var matches = latest.Processes.Where(row => row.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 || row.Id.ToString().Contains(filter));
            IOrderedEnumerable<ProcessSample> ordered;
            if (sort == 0)
                ordered = descending ? matches.OrderByDescending(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
                    : matches.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase);
            else
                ordered = matches.OrderBy(row => !SortValue(row).HasValue)
                    .ThenBy(row => (descending ? -1 : 1) * SortValue(row).GetValueOrDefault());
            Fill(processes, ordered.ThenBy(row => row.Id).Select(row => new[] {
                row.Name, row.Id.ToString(), Percent(row.Cpu), Percent(row.Gpu), Bytes(row.Working), Bytes(row.Private),
                Bytes(row.Dedicated), Bytes(row.Shared), Format(row.Threads, "N0", ""), Format(row.Handles, "N0", "") }),
                1);
            UpdateProcessNote();
        }

        double? SortValue(ProcessSample row)
        {
            switch (sort)
            {
                case 1: return row.Id;
                case 2: return row.Cpu;
                case 3: return row.Gpu;
                case 4: return row.Working;
                case 5: return row.Private;
                case 6: return row.Dedicated;
                case 7: return row.Shared;
                case 8: return row.Threads;
                default: return row.Handles;
            }
        }

        void UpdateProcessNote()
        {
            if (latest == null || processes == null) return;
            int pid;
            ProcessSample row = processes.SelectedRows.Count > 0 &&
                int.TryParse(Convert.ToString(processes.SelectedRows[0].Cells[1].Value), out pid)
                ? latest.Processes.FirstOrDefault(item => item.Id == pid) : null;
            processNote.Text = string.Format("{0} / {1} 件　·　{2}", processes.RowCount, latest.Processes.Count,
                row == null ? "列見出しで並べ替え" : row.Name + "  (PID " + row.Id + ")　GPUエンジン  " + (row.Engine ?? "—"));
        }

        void SaveDiagnostics(Snapshot s)
        {
            var report = new[] {
                "CPU=" + s.CpuTotal, "Logical=" + MonitorData.LogicalProcessors, "CoreCounters=" + s.Cpu.Count,
                "ClockCounters=" + s.Clock.Count, "RAM=" + s.RamPercent, "PageInput=" + s.PagesIn, "GPU=" + s.GpuTotal,
                "GPUEngine=" + s.GpuEngineAvailable, "GPUProcessMemory=" + s.GpuMemoryAvailable,
                "GPUAdapters=" + string.Join(" | ", s.Gpus.Select(gpu => gpu.Kind + "/" + gpu.Label + "/" + gpu.Id + "/" + gpu.Engines.Count + "/" + gpu.Dedicated)),
                "NVIDIA=" + string.Join(" | ", s.Sensors.Select(row => string.Join(",", row))),
                "ProcessCount=" + s.Processes.Count, "ProcessCPU=" + s.Processes.Count(row => row.Cpu.HasValue),
                "ProcessGPU=" + s.Processes.Count(row => row.Gpu.HasValue), "Disk=" + s.DiskRead.Count,
                "Network=" + s.Network.Adapters.Count, "NetworkRate=" + s.Network.Adapters.Count(row => row.Receive.HasValue),
                "Connectivity=" + s.Network.WindowsConnectivity
            };
            File.WriteAllLines(Path.Combine(diagnostics, "readings.txt"), report, Encoding.UTF8);
            for (int page = 0; page < pages.Count; page++)
            {
                SelectPage(page);
                Refresh();
                using (var image = new Bitmap(ClientSize.Width, ClientSize.Height))
                {
                    Controls[0].DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                    image.Save(Path.Combine(diagnostics, "page-" + page + ".png"));
                }
            }
            SelectPage(4);
            search.Text = "unlikely-process-82b6aa";
            if (processes.RowCount != 0) throw new InvalidOperationException("Process filter did not exclude unmatched rows.");
            search.Text = "";
            if (processes.RowCount != s.Processes.Count) throw new InvalidOperationException("Process filter did not restore all rows.");
        }

        internal static void Fill(DataGridView grid, IEnumerable<string[]> rows, int idColumn = -1)
        {
            int top = grid.FirstDisplayedScrollingRowIndex;
            int horizontal = grid.HorizontalScrollingOffset;
            string selected = idColumn >= 0 && grid.SelectedRows.Count > 0
                ? Convert.ToString(grid.SelectedRows[0].Cells[idColumn].Value) : null;
            grid.SuspendLayout();
            try
            {
                grid.Rows.Clear();
                var newRows = rows.Select(values => {
                    var row = new DataGridViewRow();
                    row.Height = grid.RowTemplate.Height;
                    row.CreateCells(grid, values);
                    return row;
                }).ToArray();
                if (newRows.Length > 0) grid.Rows.AddRange(newRows);
                grid.ClearSelection();
                if (selected != null)
                {
                    DataGridViewRow match = newRows.FirstOrDefault(row => Convert.ToString(row.Cells[idColumn].Value) == selected);
                    if (match != null) match.Selected = true;
                }
                if (top >= 0 && newRows.Length > 0) grid.FirstDisplayedScrollingRowIndex = Math.Min(top, newRows.Length - 1);
                if (horizontal > 0) grid.HorizontalScrollingOffset = horizontal;
            }
            finally { grid.ResumeLayout(); }
            var viewport = grid.Parent as GridViewport;
            if (viewport != null) viewport.LayoutRails();
        }

        static string Sensor(string value, string unit)
        {
            return MonitorData.Number(value).HasValue ? value + unit : "—";
        }
        static string Format(double? value, string digits, string units) { return value.HasValue ? value.Value.ToString(digits) + units : "—"; }
        static string Percent(double? value) { return Format(value, "0.0", " %"); }
        internal static string Bytes(double? value)
        {
            if (!value.HasValue) return "—";
            double number = value.Value;
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
            int i = 0;
            while (number >= 1024 && i < units.Length - 1) { i++; number /= 1024; }
            return number.ToString(i == 0 ? "N0" : "0.00") + " " + units[i];
        }
        internal static string Speed(double? value) { return value.HasValue ? Bytes(value) + "/s" : "—"; }
        static string Capacity(double? value, ulong capacity) { return Bytes(value) + (capacity > 0 ? " / " + Bytes(capacity) : ""); }

        void SelectPage(int index)
        {
            if (selectedPage >= 0)
            {
                pages[selectedPage].Hide();
                pageButtons[selectedPage].Selected = false;
            }
            selectedPage = index;
            pageButtons[index].Selected = true;
            pageTitle.Text = pages[index].Text;
            pageHint.Text = PageHints[index];
            pages[index].Show();
            if (index == 4) ShowProcesses();
        }

        TableLayoutPanel Page(string title, params int[] sizes)
        {
            int index = pages.Count;
            var button = new ThemeButton(PageIcons[index]) { Text = index == 0 ? "概要" : title, Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 5), BackColor = Theme.Rail, Navigation = true };
            button.Click += (sender, e) => SelectPage(index);
            navigation.Controls.Add(button, 0, index == HealthPage ? HealthPage + 1 : index);
            pageButtons.Add(button);
            var page = new Panel { Text = title, Dock = DockStyle.Fill, BackColor = Background, Visible = false };
            var body = Stack(sizes);
            page.Controls.Add(body);
            pages.Add(page);
            pageHost.Controls.Add(page);
            return body;
        }

        Panel SystemSummary()
        {
            var facts = Stack(38, 22, 30, 22, 30, 22, 30, 22, 30, -1, 42);
            facts.BackColor = Surface;
            var title = MakeLabel("このPCの構成", 12, Ink);
            title.Font = Theme.Heading;
            facts.Controls.Add(title, 0, 0);
            var processor = MonitorData.CpuName.Replace("13th Gen ", "").Replace("(R)", "").Replace("(TM)", "");
            facts.Controls.Add(MakeLabel("プロセッサ", 9, Muted), 0, 1);
            facts.Controls.Add(MakeLabel(processor, 10, Ink), 0, 2);
            facts.Controls.Add(MakeLabel("グラフィックス", 9, Muted), 0, 3);
            facts.Controls.Add(machineGpu, 0, 4);
            facts.Controls.Add(MakeLabel("利用可能なメモリ", 9, Muted), 0, 5);
            facts.Controls.Add(availableRam, 0, 6);
            facts.Controls.Add(MakeLabel("実行中のプロセス", 9, Muted), 0, 7);
            facts.Controls.Add(activeProcesses, 0, 8);
            var openHealth = new ThemeButton(IconKind.Health) { Text = "部品診断を開く", BackColor = Surface, Dock = DockStyle.Fill };
            openHealth.Click += (sender, e) => SelectPage(HealthPage);
            facts.Controls.Add(openHealth, 0, 10);
            var panel = new SurfacePanel(Surface, 14);
            panel.Controls.Add(facts);
            return panel;
        }

        internal static TableLayoutPanel Tiles(params Control[] controls)
        {
            var widths = new List<float>();
            for (int i = 0; i < controls.Length; i++)
            {
                if (i != 0) widths.Add(-12);
                widths.Add(100f / controls.Length);
            }
            var row = Theme.Columns(widths.ToArray());
            for (int i = 0; i < controls.Length; i++) row.Controls.Add(controls[i], i * 2, 0);
            return row;
        }

        static void AddTrendTabs(TableLayoutPanel page, Control trends, Control details)
        {
            var buttons = Theme.Columns(-127, -127, 100);
            var showTrends = new ThemeButton(IconKind.Line) { Text = "推移", Dock = DockStyle.Fill, BackColor = Background,
                Selected = true, Margin = new Padding(0, 0, 7, 0) };
            var showDetails = new ThemeButton(IconKind.Process) { Text = "詳細", Dock = DockStyle.Fill, BackColor = Background };
            buttons.Controls.Add(showTrends, 0, 0);
            buttons.Controls.Add(showDetails, 1, 0);
            page.Controls.Add(buttons, 0, 0);
            var body = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
            page.Controls.Add(body, 0, 2);
            body.Controls.Add(details);
            body.Controls.Add(trends);
            Action<bool> activate = trend => {
                showTrends.Selected = trend;
                showDetails.Selected = !trend;
                trends.Visible = trend;
                details.Visible = !trend;
            };
            showTrends.Click += (sender, e) => activate(true);
            showDetails.Click += (sender, e) => activate(false);
            activate(true);
        }

        internal static SurfacePanel Section(string title, Control content, int titleHeight = 33)
        {
            var label = MakeLabel(title, 12, Ink);
            label.Font = Theme.Heading;
            return Section(label, content, titleHeight);
        }

        internal static SurfacePanel Section(Control title, Control content, int titleHeight)
        {
            var panel = new SurfacePanel(Surface, 12);
            var layout = Stack(titleHeight, -1);
            layout.BackColor = Surface;
            layout.Controls.Add(title, 0, 0);
            var grid = content as DataGridView;
            layout.Controls.Add(grid == null ? content : new GridViewport(grid), 0, 1);
            panel.Controls.Add(layout);
            return panel;
        }

        internal static TableLayoutPanel Stack(params int[] sizes)
        {
            var panel = new TableLayoutPanel { ColumnCount = 1, RowCount = sizes.Length, Dock = DockStyle.Fill, Margin = new Padding(0) };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int size in sizes) panel.RowStyles.Add(size < 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, size));
            return panel;
        }

        internal static Label MakeLabel(string text, float size, Color color)
        {
            return new Label { Text = text, Font = size == 9 ? Theme.Small : size == 10 ? Theme.Body : new Font("Yu Gothic UI", size),
                ForeColor = color, Dock = DockStyle.Fill,
                Margin = new Padding(0), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false };
        }

        internal static DataGridView Table(params string[] columns)
        {
            var grid = new MonitorGrid { Dock = DockStyle.Fill, Margin = new Padding(0), BorderStyle = BorderStyle.None,
                BackgroundColor = Surface, GridColor = Border, RowHeadersVisible = false, ReadOnly = true,
                AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                EnableHeadersVisualStyles = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
                ColumnHeadersHeight = 34, ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing };
            grid.RowTemplate.Height = 29;
            grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Theme.Elevated, ForeColor = Ink,
                SelectionBackColor = Theme.Elevated, Padding = new Padding(7, 0, 4, 0), Font = Theme.Small };
            grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Surface, ForeColor = Ink,
                SelectionBackColor = Theme.Selected, SelectionForeColor = Color.White, Padding = new Padding(7, 0, 4, 0),
                Font = Theme.Small };
            grid.AlternatingRowsDefaultCellStyle.BackColor = Theme.Blend(Surface, Theme.Elevated, .30);
            for (int i = 0; i < columns.Length; i++)
                grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "col" + i, HeaderText = columns[i],
                    MinimumWidth = 48, SortMode = DataGridViewColumnSortMode.NotSortable });
            return grid;
        }

        static void GridMeter(DataGridView grid, int column, Color accent)
        {
            grid.CellPainting += (sender, e) => {
                if (e.RowIndex < 0 || e.ColumnIndex != column) return;
                string text = Convert.ToString(e.FormattedValue);
                double percent;
                if (!text.EndsWith("%") || !double.TryParse(text.TrimEnd('%').Trim(), out percent) || percent <= 0) return;
                e.Paint(e.CellBounds, e.PaintParts);
                var bounds = e.CellBounds;
                using (var brush = new SolidBrush(accent))
                    e.Graphics.FillRectangle(brush, bounds.Left + 8, bounds.Bottom - 3,
                        Math.Max(2, (bounds.Width - 16) * (float)(MonitorData.Clamp(percent) / 100)), 2);
                e.Handled = true;
            };
        }
    }

    sealed class MetricCard : Button
    {
        readonly string title;
        readonly IconKind icon;
        readonly Color accent;
        readonly Queue<double?> history = new Queue<double?>();
        double? value;
        string subtitle = "";
        bool hover;

        public MetricCard(string title, Color accent, IconKind icon)
        {
            this.title = title;
            this.accent = accent;
            this.icon = icon;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw, true);
            Dock = DockStyle.Fill;
            BackColor = Theme.Canvas;
            Margin = new Padding(0);
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            AccessibleName = title + "の詳細";
        }

        public void UpdateValue(double? number, string detail)
        {
            value = number;
            subtitle = detail;
            history.Enqueue(number);
            while (history.Count > 32) history.Dequeue();
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(BackColor);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var fill = Theme.Blend(Theme.Surface, accent, hover ? .09 : .027);
            var border = Theme.Blend(Theme.Border, accent, hover || (Focused && ShowFocusCues) ? .62 : .18);
            Theme.Box(graphics, new RectangleF(.5f, .5f, Width - 1, Height - 1), 12, fill, border);
            Theme.Box(graphics, new RectangleF(15, 14, 30, 30), 7, Theme.Blend(fill, accent, .14), null);
            Theme.Icon(graphics, icon, new Rectangle(21, 20, 18, 18), accent);
            Theme.Text(graphics, title, Theme.Heading, new Rectangle(55, 14, Width - 89, 30), Theme.Ink);
            Theme.Icon(graphics, IconKind.Arrow, new Rectangle(Width - 33, 19, 17, 17), Theme.Muted);
            string reading = value.HasValue ? value.Value.ToString("0.0") : "—";
            int readingWidth = TextRenderer.MeasureText(reading, Theme.Numeric, Size.Empty, TextFormatFlags.NoPadding).Width;
            Theme.Text(graphics, reading, Theme.Numeric, new Rectangle(15, 46, readingWidth + 7, 51), Theme.Ink);
            if (value.HasValue)
                Theme.Text(graphics, "%", Theme.Heading, new Rectangle(11 + readingWidth, 62, 30, 30), accent);
            Theme.Text(graphics, subtitle, Theme.Small, new Rectangle(16, 103, Width - 30, 27), Theme.Muted);
            var plot = Rectangle.FromLTRB(Math.Max(122, Width * 53 / 100), 55, Width - 16, 97);
            if (plot.Width < 28) return;
            var values = history.ToArray();
            PointF? previous = null;
            using (var baseline = new Pen(Theme.Blend(border, fill, .3)))
                graphics.DrawLine(baseline, plot.Left, plot.Bottom, plot.Right, plot.Bottom);
            using (var pen = new Pen(accent, 1.8f))
            using (var wash = new LinearGradientBrush(plot, Color.FromArgb(64, accent), Color.FromArgb(2, accent), LinearGradientMode.Vertical))
            {
                for (int i = 0; i < values.Length; i++)
                {
                    if (!values[i].HasValue) { previous = null; continue; }
                    float x = plot.Right - (values.Length - 1 - i) * plot.Width / 31f;
                    float y = plot.Bottom - (float)(MonitorData.Clamp(values[i].Value) * plot.Height / 100);
                    var point = new PointF(x, y);
                    if (previous.HasValue)
                    {
                        graphics.FillPolygon(wash, new[] { previous.Value, point, new PointF(x, plot.Bottom), new PointF(previous.Value.X, plot.Bottom) });
                        graphics.DrawLine(pen, previous.Value, point);
                    }
                    previous = point;
                }
                if (previous.HasValue)
                    using (var brush = new SolidBrush(accent)) graphics.FillEllipse(brush, previous.Value.X - 3, previous.Value.Y - 3, 6, 6);
            }
        }
    }

    sealed class HistoryChart : Control
    {
        sealed class Reading
        {
            public DateTime Time;
            public double?[] Values;
        }

        readonly List<Reading> history = new List<Reading>();
        readonly Color[] colors;
        readonly string[] names = { "CPU", "GPU", "メモリ" };
        int shown = -1;
        Point? hover;

        public HistoryChart(params Color[] colors)
        {
            this.colors = colors;
            DoubleBuffered = true;
            Dock = DockStyle.Fill;
            BackColor = Theme.Surface;
            Margin = new Padding(0);
            ResizeRedraw = true;
        }

        public void Add(Snapshot sample)
        {
            history.Add(new Reading { Time = sample.Time, Values = new[] { sample.CpuTotal, sample.GpuTotal, sample.RamPercent } });
            history.RemoveAll(row => (sample.Time - row.Time).TotalSeconds > 62);
            if (history.Count > 100) history.RemoveAt(0);
            Invalidate();
        }

        public void ShowSeries(int index) { shown = index; Invalidate(); }
        protected override void OnMouseMove(MouseEventArgs e) { hover = e.Location; Invalidate(); base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = null; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var graph = Rectangle.FromLTRB(46, 47, Width - 21, Height - 36);
            if (graph.Width < 20 || graph.Height < 20) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var gridPen = new Pen(Theme.Grid))
            {
                for (int i = 0; i <= 4; i++)
                {
                    int y = graph.Top + i * graph.Height / 4;
                    e.Graphics.DrawLine(gridPen, graph.Left, y, graph.Right, y);
                    Theme.Text(e.Graphics, (100 - i * 25) + "%", Theme.Small, new Rectangle(1, y - 10, 34, 20),
                        Theme.Muted, TextFormatFlags.Right);
                }
                for (int i = 0; i <= 4; i++)
                {
                    int x = graph.Left + i * graph.Width / 4;
                    e.Graphics.DrawLine(gridPen, x, graph.Top, x, graph.Bottom);
                    Theme.Text(e.Graphics, i == 4 ? "現在" : (60 - i * 15) + "秒前", Theme.Small,
                        new Rectangle(x - 22, graph.Bottom + 7, 44, 20), Theme.Muted, TextFormatFlags.HorizontalCenter);
                }
            }
            Reading inspected = null;
            if (hover.HasValue && graph.Contains(hover.Value) && history.Count > 0)
            {
                var time = history[history.Count - 1].Time.AddSeconds(-60.0 * (graph.Right - hover.Value.X) / graph.Width);
                inspected = history.OrderBy(reading => Math.Abs((reading.Time - time).TotalSeconds)).First();
                if (Math.Abs((inspected.Time - time).TotalSeconds) > 2) inspected = null;
            }
            Reading labels = inspected ?? history.LastOrDefault();
            int legendWidth = Math.Min(116, Math.Max(70, graph.Width / 3));
            for (int series = 0; series < colors.Length; series++)
            {
                int x = graph.Left + legendWidth * series;
                if (shown >= 0 && shown != series) continue;
                using (var line = new Pen(colors[series], 2.2f))
                using (var brush = new SolidBrush(colors[series]))
                {
                    e.Graphics.FillEllipse(brush, x, 17, 7, 7);
                    string reading = labels != null && labels.Values[series].HasValue ? " " + labels.Values[series].Value.ToString("0.0") + "%" : "";
                    Theme.Text(e.Graphics, names[series] + reading, Theme.Small, new Rectangle(x + 11, 8, legendWidth - 13, 25), Theme.Ink);
                    DrawSeries(e.Graphics, graph, line, series);
                }
            }
            if (inspected != null)
            {
                int x = graph.Right - (int)((history.Last().Time - inspected.Time).TotalSeconds * graph.Width / 60);
                using (var line = new Pen(Theme.Muted) { DashStyle = DashStyle.Dash })
                    e.Graphics.DrawLine(line, x, graph.Top, x, graph.Bottom);
                var label = new Rectangle(Math.Min(graph.Right - 69, Math.Max(graph.Left, x - 34)), graph.Top + 4, 69, 23);
                Theme.Box(e.Graphics, label, 5, Theme.Elevated, Theme.Border);
                Theme.Text(e.Graphics, inspected.Time.ToString("HH:mm:ss"), Theme.Small, label, Theme.Ink, TextFormatFlags.HorizontalCenter);
            }
        }

        void DrawSeries(Graphics graphics, Rectangle graph, Pen line, int series)
        {
            if (history.Count == 0) return;
            var current = history[history.Count - 1].Time;
            PointF? previous = null;
            DateTime previousTime = DateTime.MinValue;
            var state = graphics.Save();
            graphics.SetClip(Rectangle.Inflate(graph, 1, 1));
            foreach (Reading sample in history)
            {
                double? value = sample.Values[series];
                if (!value.HasValue) { previous = null; continue; }
                var point = new PointF(graph.Right - (float)((current - sample.Time).TotalSeconds * graph.Width / 60),
                    graph.Bottom - (float)(MonitorData.Clamp(value.Value) * graph.Height / 100));
                if (previous.HasValue && (sample.Time - previousTime).TotalSeconds <= 3.5)
                    graphics.DrawLine(line, previous.Value, point);
                else graphics.DrawEllipse(line, point.X - 1, point.Y - 1, 2, 2);
                previous = point;
                previousTime = sample.Time;
            }
            graphics.Restore(state);
        }
    }
}
