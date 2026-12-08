using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class LanSpeedView : UserControl
    {
        readonly AddressChoice clientAddress, hostAddress;
        readonly TextBox destination = Field(), code = Field(), seconds = Field("15"), streams = Field("4");
        readonly TextBox hostIp = Field("—"), hostCode = Field("—");
        readonly Label status = MonitorWindow.MakeLabel("同じLANにある別のPCで待受を開始し、アドレスとコードを入力します。", 10, Theme.Muted);
        readonly Label hostStatus = MonitorWindow.MakeLabel("待受は停止中です。", 10, Theme.Muted);
        readonly Label details = MonitorWindow.MakeLabel("測定結果を選ぶと、応答数とTCPデータ量を表示します。", 9, Theme.Muted);
        readonly ThemeButton run = Button("測定を開始", IconKind.Play, true);
        readonly ThemeButton cancel = Button("中止", IconKind.Stop);
        readonly ThemeButton listen = Button("待受を開始", IconKind.Play, true);
        readonly ThemeButton stop = Button("待受を停止", IconKind.Stop);
        readonly DataGridView grid = MonitorWindow.Table("区間", "平均速度", "1秒ピーク", "UDPロス", "平均RTT", "RTT p95", "ジッター", "TCP再送量");
        readonly SpeedTimeline timeline = new SpeedTimeline();
        readonly List<SpeedMeasurement> completed = new List<SpeedMeasurement>();
        readonly AddressOption[] localAddresses;
        CancellationTokenSource running;
        LanSpeedTest.Host host;
        public event EventHandler BusyChanged;
        public bool IsBusy { get { return running != null || host != null; } }

        public LanSpeedView(NetworkSnapshot snapshot, string preferred)
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            BackColor = Theme.Canvas;
            ForeColor = Theme.Ink;
            Font = Theme.Body;
            var options = localAddresses = snapshot == null ? new AddressOption[0] : snapshot.Adapters
                .Where(adapter => adapter.Status == OperationalStatus.Up)
                .SelectMany(adapter => adapter.Addresses.Where(LanSpeedTest.IsLanAddress)
                    .Select(ip => new AddressOption { Id = adapter.Id, Name = adapter.Name, Ip = ip,
                        Wifi = adapter.Type == NetworkInterfaceType.Wireless80211,
                        Wired = adapter.Type == NetworkInterfaceType.Ethernet || adapter.Type == NetworkInterfaceType.GigabitEthernet,
                        Gateway = adapter.Gateways.Length > 0 })).ToArray();
            var optimizedClient = options.FirstOrDefault(item => item.Wifi && item.Id == preferred)
                ?? options.FirstOrDefault(item => item.Wifi) ?? options.FirstOrDefault(item => item.Id == preferred);
            var optimizedHost = options.FirstOrDefault(item => item.Wired && item.Gateway) ?? options.FirstOrDefault(item => item.Wired);
            clientAddress = new AddressChoice(options, optimizedClient, "測定元のIPv4アドレス");
            hostAddress = new AddressChoice(options, optimizedHost, "待受のIPv4アドレス");

            var root = MonitorWindow.Stack(44, 9, -1);
            Controls.Add(root);
            var modes = Theme.Columns(-170, -194, 100);
            var clientMode = Button("測定する", IconKind.Transfer);
            var serverMode = Button("測定相手になる", IconKind.Disk);
            modes.Controls.Add(clientMode, 0, 0);
            modes.Controls.Add(serverMode, 1, 0);
            root.Controls.Add(modes, 0, 0);
            var page = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
            root.Controls.Add(page, 0, 2);
            var clientPage = BuildClient();
            var serverPage = BuildHost();
            page.Controls.Add(clientPage);
            page.Controls.Add(serverPage);
            Action<bool> showServer = show => {
                clientMode.Selected = !show;
                serverMode.Selected = show;
                clientPage.Visible = !show;
                serverPage.Visible = show;
            };
            clientMode.Click += (sender, e) => showServer(false);
            serverMode.Click += (sender, e) => showServer(true);
            showServer(false);
            RefreshButtons();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (running != null) running.Cancel();
                if (host != null) { host.Dispose(); host = null; }
            }
            base.Dispose(disposing);
        }

        Control BuildClient()
        {
            var body = MonitorWindow.Stack(175, 10, 182, 10, -1);
            var settings = MonitorWindow.Stack(37, 37, 36, 29);
            settings.BackColor = Theme.Surface;
            var first = Theme.Columns(-116, 100, -158, -89);
            first.Controls.Add(MonitorWindow.MakeLabel("測定元", 10, Theme.Ink), 0, 0);
            first.Controls.Add(clientAddress, 1, 0);
            first.Controls.Add(MonitorWindow.MakeLabel("秒数 / 方向（5〜120）", 9, Theme.Muted), 2, 0);
            first.Controls.Add(seconds, 3, 0);
            settings.Controls.Add(first, 0, 0);

            var second = Theme.Columns(-116, 55, -105, 45, -122, -49);
            second.Controls.Add(MonitorWindow.MakeLabel("相手のIPv4", 10, Theme.Ink), 0, 0);
            second.Controls.Add(destination, 1, 0);
            second.Controls.Add(MonitorWindow.MakeLabel("ペアリングコード", 9, Theme.Muted), 2, 0);
            second.Controls.Add(code, 3, 0);
            second.Controls.Add(MonitorWindow.MakeLabel("並列TCP（1〜8）", 9, Theme.Muted), 4, 0);
            second.Controls.Add(streams, 5, 0);
            settings.Controls.Add(second, 0, 1);

            var actions = Theme.Columns(-148, -101, 100);
            actions.Controls.Add(run, 0, 0);
            actions.Controls.Add(cancel, 1, 0);
            actions.Controls.Add(MonitorWindow.MakeLabel("下り・上りを順番に測定します。各方向の最初の2秒は集計から除きます。", 9, Theme.Muted), 2, 0);
            settings.Controls.Add(actions, 0, 2);
            settings.Controls.Add(status, 0, 3);
            var card = new SurfacePanel(Theme.Surface, 12);
            card.Controls.Add(settings);
            body.Controls.Add(card, 0, 0);
            run.Click += async (sender, e) => await Run();
            cancel.Click += (sender, e) => {
                if (running == null) return;
                cancel.Enabled = false;
                status.Text = "測定を中止しています…";
                running.Cancel();
            };

            var result = MonitorWindow.Stack(-1, 25);
            result.Controls.Add(new GridViewport(grid), 0, 0);
            result.Controls.Add(details, 0, 1);
            body.Controls.Add(MonitorWindow.Section("測定結果", result, 26), 0, 2);
            body.Controls.Add(MonitorWindow.Section("1秒ごとの実効速度", timeline, 27), 0, 4);
            grid.RowTemplate.Height = 24;
            grid.Columns[0].FillWeight = 68;
            grid.SelectionChanged += (sender, e) => {
                int row = grid.SelectedRows.Count == 0 ? -1 : grid.SelectedRows[0].Index;
                if (row >= 0 && row < completed.Count) Describe(completed[row]);
            };
            return body;
        }

        Control BuildHost()
        {
            var page = MonitorWindow.Stack(216, 13, -1);
            var body = MonitorWindow.Stack(42, 39, 39, 34);
            var address = Theme.Columns(-137, 100, -144, -128);
            address.Controls.Add(MonitorWindow.MakeLabel("待受アドレス", 10, Theme.Ink), 0, 0);
            address.Controls.Add(hostAddress, 1, 0);
            address.Controls.Add(listen, 2, 0);
            address.Controls.Add(stop, 3, 0);
            body.Controls.Add(address, 0, 0);
            var credentials = Theme.Columns(-137, 50, -118, 50);
            credentials.Controls.Add(MonitorWindow.MakeLabel("相手に入力するIPv4", 9, Theme.Muted), 0, 0);
            credentials.Controls.Add(hostIp, 1, 0);
            credentials.Controls.Add(MonitorWindow.MakeLabel("ペアリングコード", 9, Theme.Muted), 2, 0);
            credentials.Controls.Add(hostCode, 3, 0);
            hostIp.ReadOnly = hostCode.ReadOnly = true;
            body.Controls.Add(credentials, 0, 1);
            body.Controls.Add(hostStatus, 0, 2);
            body.Controls.Add(MonitorWindow.MakeLabel("測定用PCが接続するまでこの画面を開いておきます。使用ポート  TCP/UDP " + LanSpeedTest.Port, 9, Theme.Muted), 0, 3);
            page.Controls.Add(MonitorWindow.Section("測定相手の設定", body, 33), 0, 0);

            var guide = MonitorWindow.MakeLabel("1. このPCをルーターに有線接続します。\r\n\r\n" +
                "2. 「待受を開始」を押します。\r\n\r\n" +
                "3. Wi-Fiで接続した別のPCの「測定する」画面に、表示されたアドレスとコードを入力します。\r\n\r\n" +
                "両方のPCで同じ版の System Monitor を使用してください。", 11, Theme.Muted);
            guide.TextAlign = ContentAlignment.TopLeft;
            guide.AutoEllipsis = false;
            page.Controls.Add(MonitorWindow.Section("測定相手として使う手順", guide, 42), 0, 2);
            listen.Click += (sender, e) => {
                if (hostAddress.Selected == null) return;
                try
                {
                    host = new LanSpeedTest.Host(hostAddress.Selected.Ip);
                    hostIp.Text = hostAddress.Selected.Ip.ToString();
                    hostCode.Text = host.Code.ToString("X8", CultureInfo.InvariantCulture);
                    hostStatus.Text = "接続を待ち受けています  ·  " + host.Info;
                    RefreshButtons();
                }
                catch (System.Net.Sockets.SocketException error)
                {
                    hostStatus.Text = "待受を開始できませんでした。ポートの使用状況を確認してください。(" + error.SocketErrorCode + ")";
                }
            };
            stop.Click += (sender, e) => {
                if (host != null) host.Dispose();
                host = null;
                hostIp.Text = hostCode.Text = "—";
                hostStatus.Text = "待受は停止中です。";
                RefreshButtons();
            };
            return page;
        }

        async Task Run()
        {
            IPAddress peer;
            uint credential;
            int duration, parallel;
            if (!IPAddress.TryParse(destination.Text.Trim(), out peer) || !LanSpeedTest.IsLanAddress(peer))
            {
                status.Text = "測定相手に表示されたLAN内のIPv4アドレスを入力してください。";
                return;
            }
            if (localAddresses.Any(address => address.Ip.Equals(peer)))
            {
                status.Text = "測定相手には別のPCのアドレスを指定してください。";
                return;
            }
            if (!uint.TryParse(code.Text.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out credential) ||
                credential == 0 || code.Text.Trim().Length != 8)
            {
                status.Text = "測定相手に表示された8桁のペアリングコードを入力してください。";
                return;
            }
            if (!int.TryParse(seconds.Text, out duration) || duration < LanSpeedTest.MinimumSeconds || duration > LanSpeedTest.MaximumSeconds ||
                !int.TryParse(streams.Text, out parallel) || parallel < 1 || parallel > LanSpeedTest.MaximumStreams)
            {
                status.Text = "測定時間は5〜120秒、並列TCPは1〜8で指定してください。";
                return;
            }
            running = new CancellationTokenSource();
            var active = running;
            CancellationToken token = active.Token;
            completed.Clear();
            grid.Rows.Clear();
            timeline.ShowMeasurement(null);
            details.Text = "ロスはUDPの往復で750 ms以内に応答がなかった割合です。";
            RefreshButtons();
            var progress = new Progress<string>(text => { if (!IsDisposed && !token.IsCancellationRequested && running == active) status.Text = text; });
            var data = new Progress<SpeedMeasurement>(result => { if (!IsDisposed) AddResult(result); });
            var source = clientAddress.Selected.Ip;
            try
            {
                await Task.Run(() => LanSpeedTest.RunAsync(source, peer, credential, duration, parallel, progress, data, token));
                status.Text = completed.All(item => item.Replies.Length == 0)
                    ? "測定が完了しました。UDP応答を受信できなかったため、相手PCのUDP通信の許可も確認してください。"
                    : "測定が完了しました。結果の行を選ぶと、詳細とグラフを切り替えられます。";
            }
            catch (OperationCanceledException) { if (!IsDisposed) status.Text = "測定を中止しました。"; }
            catch (Exception error)
            {
                if (!IsDisposed) status.Text = token.IsCancellationRequested ? "測定を中止しました。" :
                    "測定できませんでした。 " + error.GetBaseException().Message;
            }
            finally
            {
                running.Dispose();
                running = null;
                if (!IsDisposed) RefreshButtons();
            }
        }

        void AddResult(SpeedMeasurement result)
        {
            completed.Add(result);
            int index = grid.Rows.Add(result.Name,
                result.Buckets == null ? "—" : Mbps(result.AverageMbps),
                result.Buckets == null ? "—" : Mbps(result.PeakMbps),
                result.Sent == 0 ? "—" : (1 - (double)result.Replies.Length / result.Sent).ToString("P1"),
                result.Replies.Length == 0 ? "—" : Milliseconds(result.Replies.Average()),
                result.Replies.Length == 0 ? "—" : Milliseconds(Percentile(result.Replies, 0.95)),
                Milliseconds(result.Jitter), MonitorWindow.Bytes(result.Retransmitted));
            grid.ClearSelection();
            grid.Rows[index].Selected = true;
            Describe(result);
        }

        void Describe(SpeedMeasurement result)
        {
            timeline.ShowMeasurement(result);
            details.Text = string.Format("{0}   ·   UDP応答 {1}/{2}   ·   中央値 {3}   ·   最大RTT {4}{5}",
                result.Name, result.Replies.Length, result.Sent,
                Milliseconds(result.Replies.Length > 0 ? Percentile(result.Replies, 0.5) : (double?)null),
                Milliseconds(result.Replies.Length > 0 ? result.Replies.Max() : (double?)null),
                result.Buckets == null ? "" : "   ·   受信データ量 " + MonitorWindow.Bytes(result.Bytes));
        }

        void RefreshButtons()
        {
            bool idle = running == null;
            listen.Enabled = idle && host == null && hostAddress.Selected != null;
            stop.Enabled = host != null;
            hostAddress.Enabled = host == null && idle;
            run.Enabled = idle && host == null && clientAddress.Selected != null;
            cancel.Enabled = !idle;
            clientAddress.Enabled = destination.Enabled = code.Enabled = seconds.Enabled = streams.Enabled = idle && host == null;
            var changed = BusyChanged;
            if (changed != null) changed(this, EventArgs.Empty);
        }

        static double Percentile(double[] values, double proportion)
        {
            var sorted = values.OrderBy(value => value).ToArray();
            return sorted[(int)Math.Ceiling(proportion * sorted.Length) - 1];
        }

        static string Milliseconds(double? value) { return value.HasValue ? value.Value.ToString("0.00") + " ms" : "—"; }
        internal static string Mbps(double value) { return value.ToString(value >= 100 ? "0.0" : "0.00") + " Mbps"; }
        static TextBox Field(string value = "")
        {
            return new TextBox { Text = value, Font = Theme.Body, ForeColor = Theme.Ink, BackColor = Theme.Elevated,
                BorderStyle = BorderStyle.FixedSingle, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(5, 2, 10, 2) };
        }
        static ThemeButton Button(string text, IconKind icon, bool primary = false)
        {
            return new ThemeButton(icon) { Text = text, BackColor = Theme.Surface, Primary = primary, Dock = DockStyle.Fill,
                Margin = new Padding(0, 2, 7, 2) };
        }
    }

    sealed class AddressOption
    {
        public string Id, Name;
        public IPAddress Ip;
        public bool Wifi, Wired, Gateway;
        public string Label { get { return (Wifi ? "Wi-Fi  ·  " : "") + Name + "  /  " + Ip; } }
    }

    sealed class AddressChoice : Panel
    {
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        public AddressOption Selected { get; private set; }

        public AddressChoice(AddressOption[] choices, AddressOption initial, string accessibility)
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(0, 0, 10, 0);
            Selected = initial ?? choices.FirstOrDefault();
            var button = new ThemeButton { Text = Selected == null ? "接続中のLANアドレスなし" : Selected.Label,
                Dock = DockStyle.Fill, Dropdown = true, BackColor = Theme.Surface, Enabled = choices.Length > 0,
                AccessibleName = accessibility };
            Controls.Add(button);
            foreach (var choice in choices)
            {
                var item = new ToolStripMenuItem(choice.Label) { Checked = choice == Selected };
                item.Click += (sender, e) => {
                    Selected = choice;
                    button.Text = choice.Label;
                    foreach (ToolStripMenuItem option in menu.Items) option.Checked = option == item;
                };
                menu.Items.Add(item);
            }
            button.Click += (sender, e) => menu.Show(button, new Point(0, button.Height));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) menu.Dispose();
            base.Dispose(disposing);
        }
    }

    sealed class SpeedTimeline : Control
    {
        SpeedMeasurement measurement;
        public SpeedTimeline() { Dock = DockStyle.Fill; Margin = new Padding(0); DoubleBuffered = true; ResizeRedraw = true; }
        public void ShowMeasurement(SpeedMeasurement result) { measurement = result; Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (measurement == null || measurement.Buckets == null)
            {
                Theme.Text(e.Graphics, "下りまたは上りの測定結果を選択してください。", Theme.Small, ClientRectangle,
                    Theme.Muted, TextFormatFlags.HorizontalCenter);
                return;
            }
            var rect = Rectangle.FromLTRB(107, 6, Width - 17, Height - 25);
            if (rect.Width < 40 || rect.Height < 15) return;
            var graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            double peak = Math.Max(1, measurement.PeakMbps);
            double limit = Math.Ceiling(peak / Math.Pow(10, Math.Floor(Math.Log10(peak)))) * Math.Pow(10, Math.Floor(Math.Log10(peak)));
            using (var rule = new Pen(Theme.Grid))
            {
                for (int line = 0; line <= 4; line++)
                {
                    int y = rect.Bottom - line * rect.Height / 4;
                    graphics.DrawLine(rule, rect.Left, y, rect.Right, y);
                    Theme.Text(graphics, LanSpeedView.Mbps(limit * line / 4), Theme.Small,
                        new Rectangle(0, y - 9, 97, 18), Theme.Muted, TextFormatFlags.Right);
                }
            }
            var buckets = measurement.Buckets;
            float pitch = (float)rect.Width / buckets.Length;
            Color color = measurement.Name == "下り" ? Theme.Blue : Theme.Violet;
            using (var brush = new SolidBrush(color))
            {
                for (int index = 0; index < buckets.Length; index++)
                {
                    float bar = (float)(buckets[index] * 8d / 1000000 / limit * rect.Height);
                    graphics.FillRectangle(brush, rect.Left + pitch * index, rect.Bottom - bar, Math.Max(1, pitch - 2), bar);
                }
            }
            Theme.Text(graphics, "0秒", Theme.Small, new Rectangle(rect.Left, rect.Bottom + 5, 50, 18), Theme.Muted);
            Theme.Text(graphics, buckets.Length + "秒", Theme.Small, new Rectangle(rect.Right - 50, rect.Bottom + 5, 50, 18),
                Theme.Muted, TextFormatFlags.Right);
        }
    }
}
