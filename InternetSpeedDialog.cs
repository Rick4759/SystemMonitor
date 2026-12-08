using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class InternetSpeedView : UserControl
    {
        readonly StatTile down = new StatTile("下り", Theme.Blue), up = new StatTile("上り", Theme.Violet),
            rtt;
        readonly Label status = MonitorWindow.MakeLabel("同意して測定を開始すると、サーバーを自動で選択します。", 10, Theme.Muted);
        readonly Label target = MonitorWindow.MakeLabel("測定先  Measurement Lab（NDT7）", 9, Theme.Muted);
        readonly CheckBox consent = new CheckBox { Text = "IPアドレスと測定結果の公開に同意する", Dock = DockStyle.Fill };
        readonly ThemeButton start = new ThemeButton(IconKind.Play) { Text = "測定を開始", Primary = true, Dock = DockStyle.Fill, BackColor = Theme.Surface };
        readonly ThemeButton cancel = new ThemeButton(IconKind.Stop) { Text = "中止", Dock = DockStyle.Fill, BackColor = Theme.Surface };
        readonly ThemeButton loadServers = new ThemeButton { Text = "サーバー一覧を取得", Dock = DockStyle.Fill,
            BackColor = Theme.Surface, Margin = new Padding(0, 0, 8, 0) };
        readonly ThemeButton chooseServer = new ThemeButton { Text = "サーバーを選択", Dock = DockStyle.Fill, Dropdown = true, BackColor = Theme.Surface };
        readonly ContextMenuStrip serverMenu = new ContextMenuStrip();
        readonly InternetSpeedGraph speedGraph = new InternetSpeedGraph(false), latencyGraph = new InternetSpeedGraph(true);
        readonly DataGridView grid = MonitorWindow.Table("区間", "測定時間", "データ量", "集計元", "TCP RTT", "最小RTT", "TCP再送量", "状態");
        readonly Func<CancellationToken, Task<InternetTarget[]>> locate;
        readonly Func<Uri, bool, IProgress<InternetSample>, CancellationToken, Task<InternetMeasurement>> measure;
        readonly Func<CancellationToken, Task<LibreServer[]>> discover;
        readonly Func<LibreServer, bool, IProgress<InternetSample>, CancellationToken, Task<InternetMeasurement>> measureLibre;
        readonly bool libre;
        CancellationTokenSource running, loading;
        LibreServer selected;
        bool downFinal, upFinal;
        public event EventHandler BusyChanged;
        public bool IsBusy { get { return running != null; } }

        public InternetSpeedView(bool libre) : this(libre, InternetSpeedTest.Locate, InternetSpeedTest.Run,
            LibreSpeedTest.Discover, LibreSpeedTest.Run) { }

        internal InternetSpeedView(bool libre, Func<CancellationToken, Task<InternetTarget[]>> locate,
            Func<Uri, bool, IProgress<InternetSample>, CancellationToken, Task<InternetMeasurement>> measure,
            Func<CancellationToken, Task<LibreServer[]>> discover,
            Func<LibreServer, bool, IProgress<InternetSample>, CancellationToken, Task<InternetMeasurement>> measureLibre)
        {
            this.libre = libre;
            this.locate = locate;
            this.measure = measure;
            this.discover = discover;
            this.measureLibre = measureLibre;
            rtt = new StatTile(libre ? "HTTP応答時間（負荷中）" : "TCP RTT（負荷中）", Theme.Teal);
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            BackColor = Theme.Canvas;
            ForeColor = Theme.Ink;
            Font = Theme.Body;
            var root = MonitorWindow.Stack(135, 10, 82, 10, -1, 10, 130, 26);
            Controls.Add(root);
            var controls = libre ? MonitorWindow.Stack(32, 24, 33, 24) : MonitorWindow.Stack(27, 27, 34, 24);
            controls.BackColor = Theme.Surface;
            if (libre)
            {
                var servers = Theme.Columns(-162, 100);
                servers.Controls.Add(loadServers, 0, 0);
                servers.Controls.Add(chooseServer, 1, 0);
                controls.Controls.Add(servers, 0, 0);
                controls.Controls.Add(MonitorWindow.MakeLabel("選択したサーバーの運営元に、接続元IPと測定用の通信が届きます。", 9, Theme.Muted), 0, 1);
                status.Text = "一覧を取得して測定先を選択してください。";
                target.Text = "測定先  —";
                chooseServer.Enabled = false;
                chooseServer.Click += (sender, e) => serverMenu.Show(chooseServer, new Point(0, chooseServer.Height));
                loadServers.Click += async (sender, e) => await LoadServers();
                grid.Columns[4].HeaderText = "平均HTTP応答";
                grid.Columns[5].HeaderText = "最小HTTP応答";
                grid.Columns[6].HeaderText = "ジッター";
                grid.Columns[7].HeaderText = "HTTP成功";
            }
            else
            {
                var description = MonitorWindow.MakeLabel("M-Labは測定時の公開IPアドレス、日時、結果を収集・公開します。", 10, Theme.Ink);
                var policies = Theme.Columns(100, -206, -135);
                policies.Controls.Add(description, 0, 0);
                policies.Controls.Add(Policy("M-Lab プライバシーポリシー", "https://www.measurementlab.net/privacy/"), 1, 0);
                policies.Controls.Add(Policy("利用ポリシー", "https://www.measurementlab.net/aup/"), 2, 0);
                controls.Controls.Add(policies, 0, 0);
                consent.ForeColor = Theme.Ink;
                consent.BackColor = Theme.Surface;
                controls.Controls.Add(consent, 0, 1);
            }
            var buttons = Theme.Columns(-144, -100, 100);
            start.Margin = new Padding(0, 0, 8, 0);
            buttons.Controls.Add(start, 0, 0);
            buttons.Controls.Add(cancel, 1, 0);
            var caption = MonitorWindow.MakeLabel(libre ? "各方向10秒  ·  並列HTTP 2本" :
                "公開サーバーへ直接測定  ·  各方向は通常約10秒", 9, Theme.Muted);
            caption.Margin = new Padding(10, 0, 0, 0);
            buttons.Controls.Add(caption, 2, 0);
            controls.Controls.Add(buttons, 0, 2);
            controls.Controls.Add(status, 0, 3);
            var card = new SurfacePanel(Theme.Surface, 11);
            card.Controls.Add(controls);
            root.Controls.Add(card, 0, 0);
            root.Controls.Add(MonitorWindow.Tiles(down, up, rtt), 0, 2);
            var graphs = Theme.Columns(62, -12, 38);
            graphs.Controls.Add(MonitorWindow.Section("実効速度の推移", speedGraph, 29), 0, 0);
            graphs.Controls.Add(MonitorWindow.Section(libre ? "HTTP応答時間の推移" : "TCP遅延の推移", latencyGraph, 29), 2, 0);
            root.Controls.Add(graphs, 0, 4);
            grid.Columns[0].FillWeight = 58;
            grid.Columns[3].FillWeight = 133;
            root.Controls.Add(MonitorWindow.Section("測定の詳細", grid, 25), 0, 6);
            grid.RowTemplate.Height = 22;
            root.Controls.Add(target, 0, 7);

            start.Enabled = cancel.Enabled = false;
            consent.CheckedChanged += (sender, e) => RefreshActions();
            start.Click += async (sender, e) => await Start();
            cancel.Click += (sender, e) => {
                if (running == null) return;
                cancel.Enabled = false;
                status.Text = "測定を中止しています…";
                running.Cancel();
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (running != null) running.Cancel();
                if (loading != null) loading.Cancel();
                serverMenu.Dispose();
            }
            base.Dispose(disposing);
        }

        void RefreshActions()
        {
            bool idle = running == null;
            start.Enabled = idle && loading == null && (libre ? selected != null : consent.Checked);
            consent.Enabled = idle;
            cancel.Enabled = !idle;
            loadServers.Enabled = idle && loading == null;
            chooseServer.Enabled = idle && loading == null && serverMenu.Items.Count > 0;
            var handler = BusyChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        async Task LoadServers()
        {
            if (loading != null || running != null) return;
            var operation = loading = new CancellationTokenSource();
            RefreshActions();
            status.Text = "LibreSpeedの公開サーバー一覧を取得しています…";
            try
            {
                var servers = await discover(operation.Token);
                if (IsDisposed) return;
                while (serverMenu.Items.Count > 0)
                {
                    var item = serverMenu.Items[0];
                    serverMenu.Items.RemoveAt(0);
                    item.Dispose();
                }
                foreach (var server in servers)
                {
                    var option = new ToolStripMenuItem(server.Name);
                    option.Click += (sender, e) => SelectServer(server);
                    serverMenu.Items.Add(option);
                }
                SelectServer(servers.FirstOrDefault(server => selected != null && server.Download == selected.Download));
                status.Text = string.Format("{0}件の公開サーバーを取得しました。測定先を選択してください。", servers.Length);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!IsDisposed) status.Text = error is IOException ? error.Message : "サーバー一覧を取得できませんでした。";
            }
            finally
            {
                operation.Dispose();
                loading = null;
                if (!IsDisposed) RefreshActions();
            }
        }

        void SelectServer(LibreServer server)
        {
            selected = server;
            chooseServer.Text = server == null ? "サーバーを選択" : server.Name;
            target.Text = server == null ? "測定先  —" : "測定先  " + server.Name + "  ·  " + server.Download.Host;
            if (server != null) status.Text = "測定を開始できます。";
            RefreshActions();
        }

        static LinkLabel Policy(string label, string address)
        {
            var link = new LinkLabel { Text = label, LinkColor = Theme.Teal, ActiveLinkColor = Theme.Blue,
                VisitedLinkColor = Theme.Teal, Font = Theme.Small, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            link.LinkClicked += (sender, e) => {
                try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { MessageBox.Show(address, label); }
            };
            return link;
        }

        async Task Start()
        {
            if (running != null || loading != null || (libre ? selected == null : !consent.Checked)) return;
            var operation = running = new CancellationTokenSource();
            CancellationToken token = operation.Token;
            RefreshActions();
            grid.Rows.Clear();
            speedGraph.Reset();
            latencyGraph.Reset();
            downFinal = upFinal = false;
            down.SetValue("—");
            up.SetValue("—");
            rtt.SetValue("—");
            status.Text = libre ? "下りを測定しています…" : "M-Labの測定サーバーを検索しています…";
            if (!libre) target.Text = "測定先  Measurement Lab（NDT7）";
            try
            {
                var destination = selected;
                var mlab = libre ? null : await DownloadMlab(operation, token);
                var download = libre ? await measureLibre(destination, false, LiveProgress(operation), token) : mlab.Item2;
                token.ThrowIfCancellationRequested();
                ShowResult(download, false);
                status.Text = "上りを測定しています…";
                var upload = libre ? await measureLibre(destination, true, LiveProgress(operation), token)
                    : await measure(mlab.Item1.Upload, true, LiveProgress(operation), token);
                token.ThrowIfCancellationRequested();
                ShowResult(upload, true);
                status.Text = download.Interrupted || upload.Interrupted ?
                    "途中で接続が終了した区間があります。測定できた範囲を表示しています。" : "測定が完了しました。";
            }
            catch (OperationCanceledException) { if (!IsDisposed) status.Text = "測定を中止しました。"; }
            catch (Exception error)
            {
                if (!IsDisposed)
                {
                    status.Text = token.IsCancellationRequested ? "測定を中止しました。" :
                        error is IOException ? error.Message : "測定できませんでした。インターネット接続を確認して再試行してください。";
                }
            }
            finally
            {
                operation.Dispose();
                running = null;
                if (!IsDisposed) RefreshActions();
            }
        }

        async Task<Tuple<InternetTarget, InternetMeasurement>> DownloadMlab(CancellationTokenSource operation, CancellationToken token)
        {
            var servers = await locate(token);
            IOException failure = null;
            foreach (var candidate in servers)
            {
                token.ThrowIfCancellationRequested();
                status.Text = "下りを測定しています…";
                target.Text = "測定先  " + candidate.Label + "  ·  Measurement Lab";
                try
                {
                    var measured = await measure(candidate.Download, false, LiveProgress(operation), token);
                    return Tuple.Create(candidate, measured);
                }
                catch (IOException error) { failure = error; }
            }
            throw failure ?? new IOException("測定サーバーに接続できませんでした。");
        }

        IProgress<InternetSample> LiveProgress(CancellationTokenSource operation)
        {
            var token = operation.Token;
            return new Progress<InternetSample>(sample => {
                if (IsDisposed || running != operation || token.IsCancellationRequested) return;
                speedGraph.Add(sample);
                latencyGraph.Add(sample);
                if (sample.Upload ? upFinal : downFinal) return;
                (sample.Upload ? up : down).SetValue(LanSpeedView.Mbps(sample.Mbps), "測定中 · 約0.4秒ごと");
                if (sample.RttMs.HasValue) rtt.SetValue(Ms(sample.RttMs), sample.Upload ? "上り測定中" : "下り測定中");
            });
        }

        void ShowResult(InternetMeasurement value, bool upload)
        {
            if (upload) upFinal = true;
            else downFinal = true;
            (upload ? up : down).SetValue(LanSpeedView.Mbps(value.Mbps), "測定全体の平均");
            if (value.RttMs.HasValue) rtt.SetValue(Ms(value.RttMs), (upload ? "上り" : "下り") + (libre ? "測定中の平均" : "測定の最終値"));
            grid.Rows.Add(upload ? "上り" : "下り", value.Seconds.ToString("0.00") + " 秒", MonitorWindow.Bytes(value.Bytes),
                value.ReceiverCount ? (upload ? "サーバー受信" : "このPCの受信") : libre ? "応答済みの送信" : "このPCの送信",
                Ms(value.RttMs), Ms(value.MinRttMs), libre ? Ms(value.JitterMs) : MonitorWindow.Bytes(value.Retransmitted),
                libre ? (value.Requests == 0 ? "—" : (value.Requests - value.FailedRequests) + " / " + value.Requests) :
                    value.Interrupted ? "途中終了" : "完了");
            grid.ClearSelection();
        }

        static string Ms(double? value) { return value.HasValue ? value.Value.ToString("0.0") + " ms" : "—"; }
    }

}
