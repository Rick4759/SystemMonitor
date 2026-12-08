using System;
using System.Drawing;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class OverlayReading
    {
        public readonly string Label, Value;
        public readonly Color Accent;

        public OverlayReading(string label, Color accent, string value)
        {
            Label = label;
            Accent = accent;
            Value = value;
        }
    }

    static class OverlayMetrics
    {
        public static readonly string[] Labels = { "CPU使用率", "CPU周波数", "GPU使用率", "GPU温度", "GPU電力",
            "VRAM使用量", "共有GPUメモリ", "RAM使用率", "RAM使用量", "ディスク読込", "ディスク書込",
            "ネット受信", "ネット送信" };

        public static OverlayReading[] Read(Snapshot sample, OverlayOptions options)
        {
            var gpu = sample == null ? null : sample.Gpus.Where(item => item.Kind == GraphicsKind.Hardware)
                .OrderBy(item => item.Number ?? int.MaxValue)
                .FirstOrDefault(item => options.Gpu < 0 || item.Number == options.Gpu);
            var sensor = gpu == null ? null : sample.Sensors.FirstOrDefault(row =>
                row.Length > 12 && MonitorWindow.MatchSensor(new[] { gpu }, row) != null);
            var adapters = sample == null ? new NetworkReading[0] : sample.Network.Adapters
                .Where(item => item.Status == OperationalStatus.Up && (string.IsNullOrEmpty(options.Network) || item.Id == options.Network)).ToArray();
            var data = new string[Labels.Length];
            if (sample != null)
            {
                var clocks = sample.Clock.Where(entry => !entry.Key.EndsWith("_Total", StringComparison.OrdinalIgnoreCase)
                    && entry.Value > 0).Select(entry => (double?)entry.Value);
                data[0] = Number(sample.CpuTotal, " %");
                data[1] = Number(clocks.DefaultIfEmpty(null).Average() ?? MonitorData.Find(sample.Clock, "_Total"), " MHz", "0");
                data[2] = Number(gpu == null ? null : Maximum(gpu.Engines.Values.Select(value => (double?)value)) ??
                    (sensor == null ? null : MonitorData.Number(sensor[4])), " %");
                data[3] = Number(sensor == null ? null : MonitorData.Number(sensor[3]), " °C");
                data[4] = Number(sensor == null ? null : MonitorData.Number(sensor[8]), " W");
                data[5] = MonitorWindow.Bytes(gpu == null ? null : gpu.Dedicated);
                data[6] = MonitorWindow.Bytes(gpu == null ? null : gpu.Shared);
                data[7] = Number(sample.RamPercent, " %");
                if (sample.Memory.HasValue)
                {
                    var memory = sample.Memory.Value;
                    data[8] = MonitorWindow.Bytes(memory.Bytes(memory.Physical) - memory.Bytes(memory.Available));
                }
                data[9] = MonitorWindow.Speed(DiskTotal(sample.DiskRead));
                data[10] = MonitorWindow.Speed(DiskTotal(sample.DiskWrite));
                data[11] = MonitorWindow.Speed(SumAvailable(adapters.Select(item => item.Receive)));
                data[12] = MonitorWindow.Speed(SumAvailable(adapters.Select(item => item.Send)));
            }
            return Labels.Select((label, index) => new { label, index })
                .Where(item => (options.Metrics & (1 << item.index)) != 0)
                .Select(item => new OverlayReading(item.label, Accent(item.index), data[item.index] ?? "—")).ToArray();
        }

        static Color Accent(int index)
        {
            if (index < 2) return Theme.Blue;
            if (index < 7) return Theme.Violet;
            if (index < 9) return Theme.Teal;
            return index < 11 ? Theme.Amber : Theme.Blue;
        }

        static double? Maximum(System.Collections.Generic.IEnumerable<double?> values) { return values.DefaultIfEmpty(null).Max(); }

        static double? DiskTotal(System.Collections.Generic.Dictionary<string, double> values)
        {
            return MonitorData.Find(values, "_Total") ?? SumAvailable(values.Values.Select(value => (double?)value));
        }

        static double? SumAvailable(System.Collections.Generic.IEnumerable<double?> values)
        {
            var readings = values.Where(value => value.HasValue).ToArray();
            return readings.Length == 0 ? (double?)null : readings.Sum();
        }

        static string Number(double? value, string unit, string format = "0.0")
        {
            return value.HasValue ? value.Value.ToString(format) + unit : "—";
        }
    }

    sealed class MonitorOverlay : Form
    {
        const int ResizeMargin = 9;
        const int GwlExStyle = -20, TransparentStyle = 0x20, ToolWindowStyle = 0x80,
            LayeredStyle = 0x80000, NoActivateStyle = 0x08000000;
        const int MouseActivate = 0x21, DoNotActivate = 3;
        const uint LayerAlpha = 2;
        const uint NoSizeMoveOrActivate = 0x0013;
        static readonly IntPtr TopmostWindow = new IntPtr(-1);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        static extern int SetWindowLong(IntPtr window, int index, int value);
        [DllImport("user32.dll")]
        static extern bool SetLayeredWindowAttributes(IntPtr window, uint color, byte alpha, uint flags);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")]
        static extern bool EnableWindow(IntPtr window, bool enable);

        readonly Timer dragTimer = new Timer { Interval = 16 };
        OverlayOptions options = new OverlayOptions();
        OverlayReading[] readings = new OverlayReading[0];
        Font valueFont, labelFont;
        int columns, rowHeight, gutter, scale = 100, appliedFontSize;
        Size cell;
        Size baseSize;
        Rectangle lastArea;
        bool editing, shown;
        Point dragCursor, dragCorner;
        Rectangle dragOrigin;
        int dragScale;
        public event Action PositionChanged;

        public MonitorOverlay()
        {
            Text = "System Monitor HUD";
            AccessibleName = Text;
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Canvas;
            DoubleBuffered = true;
            ResizeRedraw = true;
            dragTimer.Tick += (sender, e) => DragStep(Cursor.Position, (MouseButtons & MouseButtons.Left) != 0);
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= LayeredStyle | ToolWindowStyle | NoActivateStyle;
                return parameters;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyWindowStyle();
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == MouseActivate)
            {
                message.Result = new IntPtr(DoNotActivate);
                return;
            }
            base.WndProc(ref message);
        }

        public void Configure(OverlayOptions settings, Snapshot sample, bool editMode = false)
        {
            options = settings;
            editing = editMode;
            dragTimer.Stop();
            shown = (settings.Enabled || editing) && settings.Metrics != 0;
            if (!shown)
            {
                Hide();
                return;
            }
            Cursor = CanDrag ? Cursors.SizeAll : Cursors.Default;
            lastArea = Rectangle.Empty;
            UpdateReadings(sample);
            if (!Visible) Show();
            ApplyWindowStyle();
            // WinForms disables existing windows on this thread while the settings dialog is modal.
            if (editing) EnableWindow(Handle, true);
        }

        void ApplyWindowStyle()
        {
            int style = GetWindowLong(Handle, GwlExStyle) | LayeredStyle;
            int desired = CanDrag ? style & ~TransparentStyle : style | TransparentStyle;
            SetWindowLong(Handle, GwlExStyle, desired);
            SetLayeredWindowAttributes(Handle, 0, (byte)Math.Round(255 * options.Opacity / 100d), LayerAlpha);
            SetWindowPos(Handle, TopmostWindow, 0, 0, 0, 0, NoSizeMoveOrActivate);
        }

        public void UpdateReadings(Snapshot sample)
        {
            if (!shown) return;
            readings = OverlayMetrics.Read(sample, options);
            if (!dragTimer.Enabled)
            {
                var area = OverlayOptions.FindScreen(options.Screen).WorkingArea;
                if (area != lastArea) Place(area);
            }
            Invalidate();
        }

        void Place(Rectangle area, Point? dragLocation = null)
        {
            lastArea = area;
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            using (var baseValue = new Font("Yu Gothic UI", options.FontSize, FontStyle.Bold))
            using (var baseLabel = new Font("Yu Gothic UI", Math.Max(8, options.FontSize - 2)))
            {
                rowHeight = baseValue.Height + baseLabel.Height + 10;
                gutter = (int)Math.Ceiling(rowHeight * .15);
                int widestLabel = readings.Max(item => TextRenderer.MeasureText(item.Label, baseLabel, Size.Empty, flags).Width);
                int widestValue = TextRenderer.MeasureText("999.99 MiB/s", baseValue, Size.Empty, flags).Width;
                cell = new Size(Math.Max(widestLabel, widestValue) + gutter * 4 + 4, rowHeight);
            }
            int rowsThatFit = Math.Max(1, (area.Height - gutter * 2) / rowHeight);
            int desiredColumns = Math.Min(4, Math.Max(options.Columns, (readings.Length + rowsThatFit - 1) / rowsThatFit));
            columns = Math.Min(desiredColumns, Math.Min(readings.Length, Math.Max(1, (area.Width - gutter * 2) / cell.Width)));
            baseSize = new Size(columns * cell.Width + gutter * 2,
                ((readings.Length + columns - 1) / columns) * rowHeight + gutter * 2);
            int fitted = Math.Min(options.Scale, MaximumScale(area.Size));
            var size = SizeAt(fitted);
            var location = dragLocation.HasValue ? ConstrainLocation(area, size, dragLocation.Value)
                : AnchoredLocation(area, size, options.Anchor, new Point(options.X, options.Y));
            ApplyGeometry(new Rectangle(location, size), fitted);
        }

        bool CanDrag { get { return editing || !options.ClickThrough; } }

        int MaximumScale(Size available)
        {
            return Math.Max(1, Math.Min(available.Width * 100 / baseSize.Width, available.Height * 100 / baseSize.Height));
        }

        Size SizeAt(int percent)
        {
            return new Size(Math.Max(1, baseSize.Width * percent / 100), Math.Max(1, baseSize.Height * percent / 100));
        }

        int Pixels(int value) { return (int)Math.Round(value * scale / 100d); }

        void ApplyGeometry(Rectangle bounds, int percent)
        {
            if (valueFont == null || appliedFontSize != options.FontSize || scale != percent)
            {
                if (valueFont != null) valueFont.Dispose();
                if (labelFont != null) labelFont.Dispose();
                appliedFontSize = options.FontSize;
                scale = percent;
                valueFont = new Font("Yu Gothic UI", Math.Max(3, options.FontSize * scale / 100f), FontStyle.Bold);
                labelFont = new Font("Yu Gothic UI", Math.Max(3, Math.Max(8, options.FontSize - 2) * scale / 100f));
            }
            if (Bounds != bounds) Bounds = bounds;
            Invalidate();
        }

        internal static Point AnchoredLocation(Rectangle area, Size size, int anchor, Point offset)
        {
            int x = area.Left + Math.Max(0, area.Width - size.Width) * (anchor % 3) / 2 + offset.X;
            int y = area.Top + Math.Max(0, area.Height - size.Height) * (anchor / 3) / 2 + offset.Y;
            return ConstrainLocation(area, size, new Point(x, y));
        }

        internal static Point ConstrainLocation(Rectangle area, Size size, Point desired)
        {
            return new Point(
                OverlayOptions.Clamp(desired.X, area.Left, Math.Max(area.Left, area.Right - size.Width)),
                OverlayOptions.Clamp(desired.Y, area.Top, Math.Max(area.Top, area.Bottom - size.Height)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (valueFont == null || columns == 0) return;
            using (var fill = new SolidBrush(Theme.Surface)) e.Graphics.FillRectangle(fill, ClientRectangle);
            using (var border = new Pen(editing ? Theme.Teal : Theme.Border))
                e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            using (var line = new Pen(Theme.Grid))
            {
                for (int i = 0; i < readings.Length; i++)
                {
                    var item = readings[i];
                    int x = Pixels(gutter + i % columns * cell.Width);
                    int y = Pixels(gutter + i / columns * rowHeight);
                    int textX = x + Pixels(gutter * 2 + 4);
                    int width = Pixels(cell.Width - gutter * 3 - 4);
                    int pad = Pixels(gutter);
                    if (i % columns != 0) e.Graphics.DrawLine(line, x, y + Pixels(4), x, y + Pixels(rowHeight - 4));
                    if (i >= columns) e.Graphics.DrawLine(line, x + pad, y, x + Pixels(cell.Width - gutter), y);
                    int dot = Math.Max(2, Pixels(5));
                    int textY = y + Pixels(6);
                    using (var accent = new SolidBrush(item.Accent))
                        e.Graphics.FillEllipse(accent, x + pad, textY + (labelFont.Height - dot) / 2, dot, dot);
                    Theme.Text(e.Graphics, item.Label, labelFont, new Rectangle(textX, textY, width, labelFont.Height), Theme.Muted);
                    Theme.Text(e.Graphics, item.Value, valueFont, new Rectangle(textX, textY + labelFont.Height, width, valueFont.Height), Theme.Ink);
                }
            }
            if (editing)
            {
                using (var grip = new SolidBrush(Theme.Teal))
                {
                    int inset = ResizeMargin - 3;
                    foreach (int x in new[] { inset, Width - inset - 1 })
                        foreach (int y in new[] { inset, Height - inset - 1 })
                            e.Graphics.FillRectangle(grip, x - 2, y - 2, 5, 5);
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!CanDrag || dragTimer.Enabled) return;
            var corner = CornerAt(e.Location);
            Cursor = corner.IsEmpty ? Cursors.SizeAll : corner.X == corner.Y ? Cursors.SizeNWSE : Cursors.SizeNESW;
        }

        Point CornerAt(Point point)
        {
            if (!editing) return Point.Empty;
            int x = point.X < ResizeMargin ? -1 : point.X >= Width - ResizeMargin ? 1 : 0;
            int y = point.Y < ResizeMargin ? -1 : point.Y >= Height - ResizeMargin ? 1 : 0;
            return x == 0 || y == 0 ? Point.Empty : new Point(x, y);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!CanDrag || e.Button != MouseButtons.Left) return;
            dragCursor = Cursor.Position;
            dragOrigin = Bounds;
            dragCorner = CornerAt(e.Location);
            dragScale = scale;
            dragTimer.Start();
        }

        void DragStep(Point pointer, bool held)
        {
            int dx = pointer.X - dragCursor.X, dy = pointer.Y - dragCursor.Y;
            var screen = dragCorner.IsEmpty ? Screen.FromPoint(pointer) : Screen.FromRectangle(dragOrigin);
            var area = screen.WorkingArea;
            if (dragCorner.IsEmpty)
            {
                var desired = new Point(dragOrigin.X + dx, dragOrigin.Y + dy);
                if (area != lastArea) Place(area, desired);
                else Location = ConstrainLocation(area, Size, desired);
            }
            else ResizeFromDrag(dx, dy, area);
            if (held) return;
            dragTimer.Stop();
            if (Bounds == dragOrigin) return;
            options.Screen = screen.DeviceName;
            options.Anchor = 0;
            options.X = Left - area.Left;
            options.Y = Top - area.Top;
            if (!dragCorner.IsEmpty) options.Scale = OverlayOptions.Clamp(scale, OverlayOptions.MinScale, OverlayOptions.MaxScale);
            Place(area);
            if (!editing && PositionChanged != null) PositionChanged();
        }

        void ResizeFromDrag(int dx, int dy, Rectangle area)
        {
            double horizontal = dragCorner.X * baseSize.Width, vertical = dragCorner.Y * baseSize.Height;
            double change = 100 * (dx * horizontal + dy * vertical) / (horizontal * horizontal + vertical * vertical);
            var available = new Size(
                Math.Min(area.Width, dragCorner.X < 0 ? dragOrigin.Right - area.Left : area.Right - dragOrigin.Left),
                Math.Min(area.Height, dragCorner.Y < 0 ? dragOrigin.Bottom - area.Top : area.Bottom - dragOrigin.Top));
            int max = Math.Min(OverlayOptions.MaxScale, MaximumScale(available));
            int target = OverlayOptions.Clamp(dragScale + (int)Math.Round(change), Math.Min(max, OverlayOptions.MinScale), max);
            var size = SizeAt(target);
            int left = dragCorner.X < 0 ? dragOrigin.Right - size.Width : dragOrigin.Left;
            int top = dragCorner.Y < 0 ? dragOrigin.Bottom - size.Height : dragOrigin.Top;
            ApplyGeometry(new Rectangle(ConstrainLocation(area, size, new Point(left, top)), size), target);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                dragTimer.Dispose();
                if (valueFont != null) valueFont.Dispose();
                if (labelFont != null) labelFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
