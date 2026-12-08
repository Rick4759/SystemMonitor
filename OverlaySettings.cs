using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class OverlayOptions
    {
        public bool Enabled { get; set; }
        public bool ClickThrough { get; set; }
        public string Screen { get; set; }
        public string Network { get; set; }
        public int Gpu { get; set; }
        public int Anchor { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int FontSize { get; set; }
        public int Opacity { get; set; }
        public int Columns { get; set; }
        public int Metrics { get; set; }
        public int Scale { get; set; }
        public const int MinScale = 50, MaxScale = 250;
        public const int MaxOffset = 32768;

        public OverlayOptions()
        {
            ClickThrough = true;
            Anchor = 2;
            X = -16;
            Y = 16;
            FontSize = 12;
            Opacity = 92;
            Columns = 3;
            Scale = 100;
            Gpu = -1;
            Metrics = (1 << 0) | (1 << 2) | (1 << 7);
        }

        public OverlayOptions Copy() { return (OverlayOptions)MemberwiseClone(); }

        public static string DefaultPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SystemMonitor", "overlay.json"); }
        }

        public static Screen FindScreen(string name)
        {
            return System.Windows.Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == name)
                ?? System.Windows.Forms.Screen.PrimaryScreen;
        }

        public static int Clamp(int value, int minimum, int maximum)
        {
            return Math.Min(Math.Max(value, minimum), maximum);
        }

        public static OverlayOptions Load(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var options = new JavaScriptSerializer().Deserialize<OverlayOptions>(File.ReadAllText(path));
                    if (options != null)
                    {
                        options.Anchor = Clamp(options.Anchor, 0, 8);
                        options.X = Clamp(options.X, -MaxOffset, MaxOffset);
                        options.Y = Clamp(options.Y, -MaxOffset, MaxOffset);
                        options.FontSize = Clamp(options.FontSize, 9, 24);
                        options.Opacity = Clamp(options.Opacity, 25, 100);
                        options.Columns = Clamp(options.Columns, 1, 4);
                        options.Scale = Clamp(options.Scale, MinScale, MaxScale);
                        options.Metrics &= (1 << OverlayMetrics.Labels.Length) - 1;
                        if (options.Metrics == 0) options.Metrics = new OverlayOptions().Metrics;
                        return options;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
            return new OverlayOptions();
        }

        public bool Save(string path)
        {
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(pending, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(path)) File.Replace(pending, path, null);
                else File.Move(pending, path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (SecurityException) { return false; }
            finally
            {
                try { File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (SecurityException) { }
            }
        }
    }

    sealed class OverlaySettings : Form
    {
        sealed class Choice<T>
        {
            public readonly T Value;
            readonly string label;
            public Choice(T value, string label) { Value = value; this.label = label; }
            public override string ToString() { return label; }
        }

        readonly CheckBox enabled, clickThrough;
        readonly CheckBox[] metrics;
        readonly ComboBox gpu, network;
        readonly NumericUpDown font, opacity, columns;
        readonly OverlayOptions draft;
        readonly ThemeButton apply = new ThemeButton { Text = "適用", Dock = DockStyle.Fill, Selected = true };
        readonly Label status = MonitorWindow.MakeLabel("", 9, Theme.Muted);
        public event Action<OverlayOptions> PreviewChanged;
        public OverlayOptions Settings { get; private set; }

        public OverlaySettings(OverlayOptions initial, Snapshot sample)
        {
            draft = initial.Copy();
            Text = "常時表示 HUD の設定";
            Icon = AppIcon.Window;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(668, 512);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Theme.Canvas;
            ForeColor = Theme.Ink;
            Font = Theme.Body;

            var root = MonitorWindow.Stack(37, 35, 26, 8, 192, 10, 128, -1, 38);
            root.Padding = new Padding(19, 10, 19, 13);
            Controls.Add(root);
            var title = MonitorWindow.MakeLabel("常時表示 HUD", 17, Theme.Ink);
            root.Controls.Add(title, 0, 0);
            var top = Theme.Columns(50, 50);
            enabled = Check("HUDを表示", initial.Enabled);
            clickThrough = Check("クリック透過（通常時は位置を固定）", initial.ClickThrough);
            top.Controls.Add(enabled, 0, 0);
            top.Controls.Add(clickThrough, 1, 0);
            root.Controls.Add(top, 0, 1);
            root.Controls.Add(MonitorWindow.MakeLabel("メイン画面を最小化するとHUDは表示を続け、閉じるとHUDも終了します。", 9, Theme.Muted), 0, 2);

            var data = MonitorWindow.Stack(106, 5, 34);
            var items = Theme.Columns(25, 25, 25, 25);
            items.RowStyles.Clear();
            for (int i = 0; i < 4; i++) items.RowStyles.Add(new RowStyle(SizeType.Percent, 25));
            items.RowCount = 4;
            metrics = OverlayMetrics.Labels.Select((label, index) => Check(label, (initial.Metrics & (1 << index)) != 0)).ToArray();
            for (int i = 0; i < metrics.Length; i++) items.Controls.Add(metrics[i], i % 4, i / 4);
            data.Controls.Add(items, 0, 0);
            gpu = Combo(initial.Gpu, new[] { new Choice<int>(-1, "自動（先頭の物理GPU）") }.Concat(sample == null
                ? new Choice<int>[0] : sample.Gpus.Where(item => item.Kind == GraphicsKind.Hardware && item.Number.HasValue)
                    .GroupBy(item => item.Number.Value).Select(group => new Choice<int>(group.Key, group.First().Label))).ToArray(),
                "GPU " + initial.Gpu + "（未接続）");
            network = Combo(initial.Network ?? "", new[] { new Choice<string>("", "接続中の合計") }.Concat(sample == null
                ? new Choice<string>[0] : sample.Network.Adapters.Select(item => new Choice<string>(item.Id, item.Name))).ToArray(), "未接続のアダプター");
            data.Controls.Add(Pair("表示するGPU", gpu, "通信アダプター", network), 0, 2);
            root.Controls.Add(MonitorWindow.Section("表示項目", data, 27), 0, 4);

            columns = Number(initial.Columns, 1, 4);
            font = Number(initial.FontSize, 9, 24);
            opacity = Number(initial.Opacity, 25, 100);

            var placement = MonitorWindow.Stack(22, 22, 32);
            placement.Controls.Add(MonitorWindow.MakeLabel("プレビューをドラッグして移動し、四隅をドラッグして拡大・縮小します。", 9, Theme.Muted), 0, 0);
            placement.Controls.Add(MonitorWindow.MakeLabel("クリック透過をオフにすると、通常表示中もドラッグで移動できます。", 9, Theme.Muted), 0, 1);
            var appearance = Theme.Columns(-47, 33, -78, 33, -106, 34);
            AddField(appearance, 0, "列数", columns);
            AddField(appearance, 2, "文字 (pt)", font);
            AddField(appearance, 4, "不透明度 (%)", opacity);
            placement.Controls.Add(appearance, 0, 2);
            root.Controls.Add(MonitorWindow.Section("HUDプレビューと外観", placement, 27), 0, 6);

            var footer = Theme.Columns(100, -112, -112);
            var cancel = new ThemeButton { Text = "キャンセル", Dock = DockStyle.Fill, DialogResult = DialogResult.Cancel };
            footer.Controls.Add(status, 0, 0);
            footer.Controls.Add(cancel, 1, 0);
            footer.Controls.Add(apply, 2, 0);
            root.Controls.Add(footer, 0, 8);
            CancelButton = cancel;
            AcceptButton = apply;
            apply.Click += (sender, e) => { Settings = draft; DialogResult = DialogResult.OK; };
            foreach (var check in metrics.Concat(new[] { enabled, clickThrough })) check.CheckedChanged += (sender, e) => Changed();
            foreach (var dropdown in new[] { gpu, network }) dropdown.SelectedIndexChanged += (sender, e) => Changed();
            foreach (var number in new[] { font, opacity, columns }) number.ValueChanged += (sender, e) => Changed();
            Shown += (sender, e) => Changed();
        }

        void Changed()
        {
            draft.Enabled = enabled.Checked;
            draft.ClickThrough = clickThrough.Checked;
            draft.Columns = (int)columns.Value;
            draft.FontSize = (int)font.Value;
            draft.Opacity = (int)opacity.Value;
            draft.Gpu = ((Choice<int>)gpu.SelectedItem).Value;
            draft.Network = ((Choice<string>)network.SelectedItem).Value;
            draft.Metrics = metrics.Select((item, index) => item.Checked ? 1 << index : 0).Sum();
            apply.Enabled = draft.Metrics != 0;
            status.Text = !apply.Enabled ? "表示項目を1つ以上選択してください" : "適用すると位置とサイズを保存します";
            if (PreviewChanged != null) PreviewChanged(draft);
        }

        static TableLayoutPanel Pair(string first, Control left, string second, Control right)
        {
            var panel = Theme.Columns(-124, 50, -130, 50);
            AddField(panel, 0, first, left);
            AddField(panel, 2, second, right);
            return panel;
        }

        static void AddField(TableLayoutPanel panel, int index, string title, Control input)
        {
            var label = MonitorWindow.MakeLabel(title, 9, Theme.Muted);
            if (index > 0) label.Padding = new Padding(10, 0, 0, 0);
            input.AccessibleName = title;
            input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            panel.Controls.Add(label, index, 0);
            panel.Controls.Add(input, index + 1, 0);
        }

        static NumericUpDown Number(int value, int minimum, int maximum)
        {
            return new NumericUpDown { Minimum = minimum, Maximum = maximum, Value = value, ThousandsSeparator = true,
                TextAlign = HorizontalAlignment.Right, BackColor = Theme.Elevated, ForeColor = Theme.Ink, Font = Theme.Small,
                BorderStyle = BorderStyle.FixedSingle };
        }

        static ComboBox Combo<T>(T selected, Choice<T>[] choices, string missing)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
                DrawMode = DrawMode.OwnerDrawFixed, BackColor = Theme.Elevated, ForeColor = Theme.Ink, Font = Theme.Small };
            box.Items.AddRange(choices);
            box.SelectedItem = choices.FirstOrDefault(choice => object.Equals(choice.Value, selected));
            if (box.SelectedIndex < 0) box.SelectedIndex = box.Items.Add(new Choice<T>(selected, missing));
            box.DrawItem += (sender, e) => {
                bool dropdownSelection = (e.State & (DrawItemState.Selected | DrawItemState.ComboBoxEdit)) == DrawItemState.Selected;
                using (var fill = new SolidBrush(dropdownSelection ? Theme.Selected : Theme.Elevated))
                    e.Graphics.FillRectangle(fill, e.Bounds);
                if (e.Index >= 0)
                    Theme.Text(e.Graphics, box.Items[e.Index].ToString(), box.Font,
                        new Rectangle(e.Bounds.X + 5, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 8), e.Bounds.Height), Theme.Ink);
                e.DrawFocusRectangle();
            };
            return box;
        }

        static CheckBox Check(string title, bool isChecked)
        {
            return new CheckBox { Text = title, Checked = isChecked, Dock = DockStyle.Fill,
                Font = Theme.Body, ForeColor = Theme.Ink, AutoEllipsis = true, Margin = new Padding(2, 0, 2, 0) };
        }
    }
}
