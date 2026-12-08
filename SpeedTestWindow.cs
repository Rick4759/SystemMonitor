using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class SpeedTestWindow : Form
    {
        readonly ThemeButton[] modes;
        readonly Control[] views;
        readonly InternetSpeedView mlab, libre;
        readonly LanSpeedView local;
        readonly Label hint = MonitorWindow.MakeLabel("", 10, Theme.Muted);
        readonly string[] descriptions = {
            "インターネット回線を測定  ·  M-Labが測定先を選択",
            "インターネット回線を測定  ·  公開サーバーを一覧から選択",
            "同じLAN内の2台で測定  ·  Wi-Fiや有線区間の速度・パケットロス"
        };

        public SpeedTestWindow(NetworkSnapshot network, string preferred)
        {
            Text = "速度テスト";
            Icon = AppIcon.Window;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1040, 790);
            MinimumSize = new Size(865, 685);
            BackColor = Theme.Canvas;
            ForeColor = Theme.Ink;
            Font = Theme.Body;
            var root = MonitorWindow.Stack(52, 42, 32, -1);
            root.Padding = new Padding(18, 5, 18, 13);
            Controls.Add(root);
            var title = MonitorWindow.MakeLabel(Text, 26, Theme.Ink);
            title.Font = Theme.Title;
            root.Controls.Add(title, 0, 0);
            var navigation = Theme.Columns(34, 33, 33);
            modes = new[] { "インターネット · M-Lab", "インターネット · LibreSpeed", "LAN · Wi-Fi／有線" }
                .Select((name, index) => {
                    var button = new ThemeButton(IconKind.Transfer) { Text = name, Dock = DockStyle.Fill,
                        BackColor = Theme.Canvas, Margin = new Padding(0, 0, index == 2 ? 0 : 7, 0) };
                    button.Click += (sender, e) => Select(index);
                    navigation.Controls.Add(button, index, 0);
                    return button;
                }).ToArray();
            root.Controls.Add(navigation, 0, 1);
            root.Controls.Add(hint, 0, 2);
            var content = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
            root.Controls.Add(content, 0, 3);
            mlab = new InternetSpeedView(false);
            libre = new InternetSpeedView(true);
            local = new LanSpeedView(network, preferred);
            views = new Control[] { mlab, libre, local };
            content.Controls.AddRange(views);
            foreach (var provider in new[] { mlab, libre }) provider.BusyChanged += (sender, e) => ToggleNavigation();
            local.BusyChanged += (sender, e) => ToggleNavigation();
            Select(0);
        }

        void Select(int selected)
        {
            for (int i = 0; i < views.Length; i++)
            {
                modes[i].Selected = i == selected;
                views[i].Visible = i == selected;
            }
            hint.Text = descriptions[selected];
        }

        void ToggleNavigation()
        {
            bool active = mlab.IsBusy || libre.IsBusy || local.IsBusy;
            foreach (var button in modes) button.Enabled = !active || button.Selected;
        }
    }
}
