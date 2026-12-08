using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class NetworkView : UserControl
    {
        readonly StatTile connection = new StatTile("インターネット接続（Windowsの判定）", Theme.Teal),
            receive = new StatTile("受信", Theme.Blue), send = new StatTile("送信", Theme.Violet);
        readonly DataGridView grid = MonitorWindow.Table("アダプター", "状態", "リンク速度", "受信", "送信", "ID");
        readonly Label trendTitle = MonitorWindow.MakeLabel("転送速度の推移", 12, Theme.Ink);
        readonly Label probeResult = MonitorWindow.MakeLabel("", 9, Theme.Muted);
        readonly DetailText detail = new DetailText();
        readonly DetailViewport detailViewport;
        readonly ThemeButton probe = new ThemeButton(IconKind.Play) { Text = "ゲートウェイを測定", BackColor = Theme.Surface, Dock = DockStyle.Fill };
        readonly TransferHistory chart = new TransferHistory();
        readonly Dictionary<string, string> measurements = new Dictionary<string, string>();
        NetworkSnapshot latest;
        string selected, detailAdapter;
        bool filling, measuring;

        public NetworkView()
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            BackColor = Theme.Canvas;
            var layout = MonitorWindow.Stack(69, 10, 170, 11, -1);
            Controls.Add(layout);
            layout.Controls.Add(MonitorWindow.Tiles(connection, receive, send), 0, 0);
            grid.Columns[0].FillWeight = 210;
            grid.Columns[5].Visible = false;
            grid.SelectionChanged += (sender, e) => {
                if (filling || grid.SelectedRows.Count == 0) return;
                selected = Convert.ToString(grid.SelectedRows[0].Cells[5].Value);
                ShowSelection();
            };
            var header = Theme.Columns(100, -159);
            var adapterTitle = MonitorWindow.MakeLabel("ネットワークアダプター", 12, Theme.Ink);
            adapterTitle.Font = Theme.Heading;
            header.Controls.Add(adapterTitle, 0, 0);
            var speedTest = new ThemeButton(IconKind.Transfer) { Text = "速度テスト", BackColor = Theme.Surface,
                Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 6) };
            speedTest.Click += (sender, e) => {
                using (var dialog = new SpeedTestWindow(latest, selected)) dialog.ShowDialog(FindForm());
            };
            header.Controls.Add(speedTest, 1, 0);
            layout.Controls.Add(MonitorWindow.Section(header, new GridViewport(grid), 35), 0, 2);

            var lower = Theme.Columns(55, -12, 45);
            trendTitle.Font = Theme.Heading;
            lower.Controls.Add(MonitorWindow.Section(trendTitle, chart, 30), 0, 0);
            var details = MonitorWindow.Stack(-1, 35, 29);
            detail.Multiline = true;
            detail.ReadOnly = true;
            detail.BorderStyle = BorderStyle.None;
            detail.BackColor = Theme.Surface;
            detail.ForeColor = Theme.Ink;
            detail.Font = Theme.Small;
            detail.AccessibleName = "選択中のネットワークの接続詳細";
            detailViewport = new DetailViewport(detail);
            details.Controls.Add(detailViewport, 0, 0);
            var actions = Theme.Columns(-174, 100);
            actions.Controls.Add(probe, 0, 0);
            details.Controls.Add(actions, 0, 1);
            details.Controls.Add(probeResult, 0, 2);
            probe.Click += async (sender, e) => await ProbeGateway();
            lower.Controls.Add(MonitorWindow.Section("接続の詳細", details, 30), 2, 0);
            layout.Controls.Add(lower, 0, 4);
            probe.Enabled = false;
        }

        public void UpdateSnapshot(NetworkSnapshot snapshot)
        {
            latest = snapshot;
            chart.Record(snapshot);
            int? state = snapshot.WindowsConnectivity;
            bool internet = state.HasValue && (state.Value & (0x40 | 0x400)) != 0;
            connection.SetValue(internet ? "接続あり" : !state.HasValue ? "取得不可" : state == 0 ? "未接続" : "制限あり");
            if (!snapshot.Adapters.Any(row => row.Id == selected))
                selected = snapshot.Adapters.FirstOrDefault() == null ? null : snapshot.Adapters[0].Id;
            filling = true;
            try
            {
                MonitorWindow.Fill(grid, snapshot.Adapters.Select(row => new[] {
                    row.Name + "  ·  " + Kind(row), Status(row.Status), LinkSpeed(row),
                    MonitorWindow.Speed(row.Receive), MonitorWindow.Speed(row.Send), row.Id }), 5);
                var chosen = grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => Convert.ToString(row.Cells[5].Value) == selected);
                if (chosen != null && !chosen.Selected) chosen.Selected = true;
            }
            finally { filling = false; }
            ShowSelection();
        }

        NetworkReading Current { get { return latest == null ? null : latest.Adapters.FirstOrDefault(row => row.Id == selected); } }

        void ShowSelection()
        {
            var row = Current;
            chart.SelectAdapter(selected);
            receive.SetValue(row == null ? "—" : MonitorWindow.Speed(row.Receive));
            send.SetValue(row == null ? "—" : MonitorWindow.Speed(row.Send));
            trendTitle.Text = row == null ? "転送速度の推移" : "直近60秒   ·   " + row.Name;
            var content = row == null ? "利用可能なアダプターを取得できませんでした。" : string.Join("\r\n", new[] {
                row.Description,
                "リンク  " + Kind(row) + " / " + Status(row.Status) + " / " + LinkSpeed(row),
                "IPv4  " + ListAddresses(row.Addresses.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)),
                "IPv6  " + ListAddresses(row.Addresses.Where(ip => ip.AddressFamily == AddressFamily.InterNetworkV6)),
                "ゲートウェイ  " + ListAddresses(row.Gateways),
                "DNS  " + ListAddresses(row.Dns),
                "累積通信量  受信 " + MonitorWindow.Bytes(row.Received) + "   送信 " + MonitorWindow.Bytes(row.Sent),
                "エラーパケット  受信 " + Counter(row.ReceiveErrors) + "   送信 " + Counter(row.SendErrors)
            });
            bool changedAdapter = detailAdapter != selected;
            if (detail.Text != content && (changedAdapter || !detail.Focused))
            {
                int line = changedAdapter ? 0 : detail.FirstLine;
                detail.Text = content;
                detailViewport.RestoreLine(line);
            }
            detailAdapter = selected;
            bool available = row != null && row.Status == OperationalStatus.Up && row.SourceV4 != null && row.GatewayV4 != null;
            probe.Enabled = available && !measuring;
            string result;
            if (measuring) probeResult.Text = "IPv4ゲートウェイに応答を確認中…";
            else if (available && measurements.TryGetValue(ProbeKey(row), out result)) probeResult.Text = result;
            else probeResult.Text = available ? "選択中の接続からゲートウェイまでを測定します。" : "IPv4のアドレスとゲートウェイがある接続で測定できます。";
        }

        async Task ProbeGateway()
        {
            var row = Current;
            if (!probe.Enabled || row == null) return;
            var source = row.SourceV4;
            var gateway = row.GatewayV4;
            var key = ProbeKey(row);
            measuring = true;
            ShowSelection();
            try
            {
                const int attempts = 4;
                var readings = await Task.Run(() => Enumerable.Range(0, attempts)
                    .Select(index => GatewayCheck.Ping(source, gateway)).Where(time => time.HasValue).Select(time => time.Value).ToArray());
                measurements[key] = readings.Length == 0 ? "ゲートウェイの応答なし  0 / " + attempts + " 回"
                    : string.Format("平均 {0:0.#} ms   ·   応答 {1}/{2} 回   ·   応答なし {3:P0}", readings.Average(), readings.Length,
                        attempts, (double)(attempts - readings.Length) / attempts);
            }
            catch (Win32Exception e) { measurements[key] = "測定できませんでした（" + e.NativeErrorCode + "）。"; }
            finally { measuring = false; if (!IsDisposed) ShowSelection(); }
        }

        static string ProbeKey(NetworkReading row) { return row.Id + "|" + row.SourceV4 + "|" + row.GatewayV4; }
        static string Counter(long? value) { return value.HasValue ? value.Value.ToString("N0") : "—"; }
        static string ListAddresses(IEnumerable<System.Net.IPAddress> values)
        {
            string text = string.Join(", ", values.Select(ip => ip.ToString()));
            return text.Length == 0 ? "—" : text;
        }

        static string Kind(NetworkReading row)
        {
            if (row.Description.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0) return "Bluetooth";
            switch (row.Type)
            {
                case NetworkInterfaceType.Wireless80211: return "Wi-Fi";
                case NetworkInterfaceType.Ethernet: case NetworkInterfaceType.GigabitEthernet:
                case NetworkInterfaceType.FastEthernetFx: case NetworkInterfaceType.FastEthernetT: return "Ethernet";
                case NetworkInterfaceType.Tunnel: return "トンネル";
                case NetworkInterfaceType.Ppp: return "PPP";
                default: return row.Type.ToString();
            }
        }

        static string Status(OperationalStatus value)
        {
            switch (value)
            {
                case OperationalStatus.Up: return "接続";
                case OperationalStatus.Down: case OperationalStatus.LowerLayerDown: return "未接続";
                case OperationalStatus.Dormant: return "待機";
                case OperationalStatus.NotPresent: return "未検出";
                case OperationalStatus.Testing: return "テスト中";
                default: return "不明";
            }
        }

        static string LinkSpeed(NetworkReading row)
        {
            if (row.Status != OperationalStatus.Up || row.LinkSpeed <= 0) return "—";
            double value = row.LinkSpeed;
            string[] units = { "bps", "Kbps", "Mbps", "Gbps", "Tbps" };
            int index = 0;
            while (value >= 1000 && index < units.Length - 1) { value /= 1000; index++; }
            return value.ToString("0.##") + " " + units[index];
        }
    }

    sealed class TransferHistory : Control
    {
        sealed class Reading { public DateTime Time; public double? Receive, Send; }
        readonly Dictionary<string, List<Reading>> history = new Dictionary<string, List<Reading>>();
        string adapter;
        DateTime latest;

        public TransferHistory() { Dock = DockStyle.Fill; Margin = new Padding(0); DoubleBuffered = true; ResizeRedraw = true; }

        public void Record(NetworkSnapshot snapshot)
        {
            latest = snapshot.Time;
            foreach (var row in snapshot.Adapters)
            {
                List<Reading> values;
                if (!history.TryGetValue(row.Id, out values)) history[row.Id] = values = new List<Reading>();
                values.Add(new Reading { Time = latest, Receive = row.Receive, Send = row.Send });
            }
            foreach (string id in history.Keys.ToArray())
            {
                history[id].RemoveAll(value => (latest - value.Time).TotalSeconds > 61);
                if (history[id].Count == 0) history.Remove(id);
            }
            Invalidate();
        }

        public void SelectAdapter(string id) { if (adapter != id) { adapter = id; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var rect = Rectangle.FromLTRB(88, 38, Width - 12, Height - 27);
            if (rect.Width < 15 || rect.Height < 18) return;
            var graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            List<Reading> values;
            if (adapter == null || !history.TryGetValue(adapter, out values)) values = new List<Reading>();
            double peak = values.Select(row => Math.Max(row.Receive.GetValueOrDefault(), row.Send.GetValueOrDefault())).DefaultIfEmpty().Max();
            double limit = 1024;
            while (limit < peak) limit *= 2;
            using (var lines = new Pen(Theme.Grid))
            {
                for (int step = 0; step <= 4; step++)
                {
                    int y = rect.Top + step * rect.Height / 4;
                    graphics.DrawLine(lines, rect.Left, y, rect.Right, y);
                    Theme.Text(graphics, MonitorWindow.Speed(limit * (4 - step) / 4), Theme.Small,
                        new Rectangle(0, y - 10, 79, 20), Theme.Muted, TextFormatFlags.Right);
                }
                for (int step = 0; step <= 3; step++)
                {
                    int x = rect.Left + step * rect.Width / 3;
                    graphics.DrawLine(lines, x, rect.Top, x, rect.Bottom);
                    Theme.Text(graphics, step == 3 ? "現在" : (60 - step * 20) + "秒前", Theme.Small,
                        new Rectangle(x - 22, rect.Bottom + 7, 44, 19), Theme.Muted, TextFormatFlags.HorizontalCenter);
                }
            }
            DrawSeries(graphics, rect, values, limit, true, Theme.Blue);
            DrawSeries(graphics, rect, values, limit, false, Theme.Violet);
        }

        void DrawSeries(Graphics graphics, Rectangle bounds, List<Reading> readings, double limit, bool down, Color color)
        {
            int x = bounds.Left + (down ? 0 : 76);
            using (var marker = new SolidBrush(color)) graphics.FillEllipse(marker, x, 14, 7, 7);
            Theme.Text(graphics, down ? "受信" : "送信", Theme.Small, new Rectangle(x + 12, 5, 58, 25), Theme.Ink);
            var state = graphics.Save();
            graphics.SetClip(Rectangle.Inflate(bounds, 1, 1));
            using (var pen = new Pen(color, 2))
            using (var marker = new SolidBrush(color))
            {
                Reading previous = null;
                PointF previousPoint = PointF.Empty;
                foreach (var sample in readings)
                {
                    double? amount = down ? sample.Receive : sample.Send;
                    if (!amount.HasValue) { previous = null; continue; }
                    var point = new PointF(bounds.Right - (float)((latest - sample.Time).TotalSeconds * bounds.Width / 60),
                        bounds.Bottom - (float)(amount.Value / limit * bounds.Height));
                    if (previous != null && (sample.Time - previous.Time).TotalSeconds < 3.5) graphics.DrawLine(pen, previousPoint, point);
                    else graphics.FillEllipse(marker, point.X - 2, point.Y - 2, 4, 4);
                    previous = sample;
                    previousPoint = point;
                }
            }
            graphics.Restore(state);
        }
    }
}
