using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

namespace SystemMonitor
{
    static class AppIcon
    {
        public static readonly Icon Window = Read(32);
        public static readonly Icon Brand = Read(48);

        static Icon Read(int size)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SystemMonitor.Icon"))
                return stream == null ? SystemIcons.Application : new Icon(stream, size, size);
        }
    }

    enum IconKind { None, Overview, Cpu, Gpu, Memory, Process, Disk, Transfer, Health, Line, Arrow, Play, Stop, Folder, Down }

    static class Theme
    {
        public static readonly Color Canvas = Color.FromArgb(13, 21, 31);
        public static readonly Color Rail = Color.FromArgb(16, 26, 38);
        public static readonly Color Surface = Color.FromArgb(19, 31, 44);
        public static readonly Color Elevated = Color.FromArgb(25, 41, 56);
        public static readonly Color Border = Color.FromArgb(40, 59, 75);
        public static readonly Color Grid = Color.FromArgb(36, 53, 69);
        public static readonly Color Ink = Color.FromArgb(235, 244, 249);
        public static readonly Color Muted = Color.FromArgb(153, 175, 191);
        public static readonly Color Teal = Color.FromArgb(104, 229, 191);
        public static readonly Color Blue = Color.FromArgb(108, 190, 255);
        public static readonly Color Violet = Color.FromArgb(189, 163, 255);
        public static readonly Color Amber = Color.FromArgb(255, 202, 130);
        public static readonly Color Red = Color.FromArgb(255, 143, 157);
        public static readonly Color Selected = Color.FromArgb(22, 56, 58);
        public static readonly Font Title = new Font("Yu Gothic UI", 26, FontStyle.Bold);
        public static readonly Font Heading = new Font("Yu Gothic UI", 12, FontStyle.Bold);
        public static readonly Font Body = new Font("Yu Gothic UI", 10);
        public static readonly Font Small = new Font("Yu Gothic UI", 9);
        public static readonly Font Numeric = new Font("Segoe UI", 26, FontStyle.Bold);
        public static readonly Font MediumNumeric = new Font("Segoe UI", 16, FontStyle.Bold);

        public static Color Blend(Color start, Color end, double amount)
        {
            return Color.FromArgb((int)(start.R + (end.R - start.R) * amount),
                (int)(start.G + (end.G - start.G) * amount), (int)(start.B + (end.B - start.B) * amount));
        }

        public static GraphicsPath Rounded(RectangleF bounds, float radius)
        {
            var path = new GraphicsPath();
            float size = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            if (size <= 1) { path.AddRectangle(bounds); return path; }
            path.AddArc(bounds.Left, bounds.Top, size, size, 180, 90);
            path.AddArc(bounds.Right - size, bounds.Top, size, size, 270, 90);
            path.AddArc(bounds.Right - size, bounds.Bottom - size, size, size, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - size, size, size, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void Box(Graphics graphics, RectangleF rect, int radius, Color fill, Color? border)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            using (var path = Rounded(rect, radius))
            using (var brush = new SolidBrush(fill))
            {
                graphics.FillPath(brush, path);
                if (border.HasValue) using (var pen = new Pen(border.Value)) graphics.DrawPath(pen, path);
            }
        }

        public static void Text(Graphics graphics, string value, Font font, Rectangle rect, Color color,
            TextFormatFlags align = TextFormatFlags.Left)
        {
            TextRenderer.DrawText(graphics, value, font, rect, color, align | TextFormatFlags.NoPrefix |
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        public static void Icon(Graphics graphics, IconKind kind, Rectangle bounds, Color color)
        {
            if (kind == IconKind.None) return;
            var state = graphics.Save();
            graphics.TranslateTransform(bounds.Left, bounds.Top);
            graphics.ScaleTransform(bounds.Width / 24f, bounds.Height / 24f);
            using (var pen = new Pen(color, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                switch (kind)
                {
                    case IconKind.Overview:
                        foreach (int x in new[] { 4, 13 })
                            foreach (int y in new[] { 4, 13 }) graphics.DrawRectangle(pen, x, y, 7, 7);
                        break;
                    case IconKind.Cpu:
                        graphics.DrawRectangle(pen, 6, 6, 12, 12);
                        graphics.DrawRectangle(pen, 9, 9, 6, 6);
                        foreach (int i in new[] { 8, 12, 16 })
                        {
                            graphics.DrawLine(pen, i, 3, i, 6); graphics.DrawLine(pen, i, 18, i, 21);
                            graphics.DrawLine(pen, 3, i, 6, i); graphics.DrawLine(pen, 18, i, 21, i);
                        }
                        break;
                    case IconKind.Gpu:
                        graphics.DrawRectangle(pen, 3, 6, 18, 12);
                        graphics.DrawEllipse(pen, 6, 9, 6, 6);
                        graphics.DrawLine(pen, 15, 10, 18, 10); graphics.DrawLine(pen, 15, 14, 18, 14);
                        graphics.DrawLine(pen, 6, 18, 6, 21);
                        break;
                    case IconKind.Memory:
                        graphics.DrawRectangle(pen, 3, 7, 18, 10);
                        foreach (int x in new[] { 7, 11, 15, 19 }) graphics.DrawLine(pen, x, 17, x, 20);
                        graphics.DrawLine(pen, 7, 11, 17, 11); graphics.DrawLine(pen, 7, 14, 14, 14);
                        break;
                    case IconKind.Process:
                        for (int y = 6; y <= 18; y += 6) { graphics.DrawLine(pen, 4, y, 5, y); graphics.DrawLine(pen, 9, y, 20, y); }
                        break;
                    case IconKind.Transfer:
                        Line(graphics, pen, 4, 8, 20, 8, 16, 4); Line(graphics, pen, 20, 16, 4, 16, 8, 20);
                        break;
                    case IconKind.Disk:
                        graphics.DrawRectangle(pen, 4, 5, 16, 14);
                        graphics.DrawLine(pen, 4, 14, 20, 14);
                        graphics.DrawLine(pen, 15, 16.5f, 17, 16.5f);
                        break;
                    case IconKind.Health:
                        Line(graphics, pen, 12, 3, 20, 6, 20, 12, 17, 17, 12, 21, 7, 17, 4, 12, 4, 6, 12, 3);
                        Line(graphics, pen, 8, 12, 11, 15, 16, 9);
                        break;
                    case IconKind.Line:
                        Line(graphics, pen, 3, 13, 7, 13, 10, 6, 14, 18, 17, 11, 21, 11);
                        break;
                    case IconKind.Arrow:
                        Line(graphics, pen, 9, 6, 15, 12, 9, 18);
                        break;
                    case IconKind.Play:
                        Line(graphics, pen, 8, 5, 19, 12, 8, 19, 8, 5);
                        break;
                    case IconKind.Stop: graphics.DrawRectangle(pen, 6, 6, 12, 12); break;
                    case IconKind.Folder:
                        Line(graphics, pen, 3, 6, 10, 6, 13, 9, 21, 9, 21, 19, 3, 19, 3, 6);
                        break;
                    case IconKind.Down: Line(graphics, pen, 6, 9, 12, 15, 18, 9); break;
                }
            }
            graphics.Restore(state);
        }

        static void Line(Graphics graphics, Pen pen, params int[] coords)
        {
            var points = new Point[coords.Length / 2];
            for (int i = 0; i < points.Length; i++) points[i] = new Point(coords[i * 2], coords[i * 2 + 1]);
            graphics.DrawLines(pen, points);
        }

        public static TableLayoutPanel Columns(params float[] widths)
        {
            var panel = new TableLayoutPanel { ColumnCount = widths.Length, RowCount = 1,
                Dock = DockStyle.Fill, Margin = new Padding(0) };
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            foreach (float width in widths) panel.ColumnStyles.Add(width < 0 ?
                new ColumnStyle(SizeType.Absolute, -width) : new ColumnStyle(SizeType.Percent, width));
            return panel;
        }
    }

    sealed class SurfacePanel : Panel
    {
        readonly Color fill;
        public SurfacePanel(Color color, int padding = 12)
        {
            fill = color;
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            Padding = new Padding(padding);
            BackColor = Theme.Canvas;
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Box(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 12, fill, Theme.Border);
        }
    }

    sealed class ThemeButton : Button
    {
        readonly IconKind icon;
        bool hovered, pressed, selected;
        public bool Navigation, Primary, Dropdown;
        public Color Accent = Theme.Teal;
        public bool Selected { get { return selected; } set { selected = value; Invalidate(); } }

        public ThemeButton(IconKind icon = IconKind.None)
        {
            this.icon = icon;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw, true);
            Font = Theme.Body;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Margin = new Padding(0);
            EnabledChanged += (sender, e) => Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = e.Button == MouseButtons.Left; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var box = new RectangleF(1, 1, Width - 3, Height - 3);
            Color bg = Navigation ? BackColor : Theme.Elevated;
            Color text = Navigation ? Theme.Muted : Theme.Ink;
            Color? border = Navigation ? (Color?)null : Theme.Border;
            if (Enabled && Primary) { bg = Accent; text = Theme.Canvas; border = null; }
            if (Enabled && selected) { bg = Theme.Blend(Theme.Elevated, Accent, 0.14); text = Accent; border = Navigation ? null : (Color?)Theme.Blend(Theme.Border, Accent, 0.4); }
            if (Enabled && (hovered || pressed)) bg = Theme.Blend(bg, text, pressed ? 0.18 : 0.09);
            if (!Enabled) text = Theme.Blend(Theme.Elevated, Theme.Muted, 0.6);
            if (Focused && ShowFocusCues) border = Accent;
            Theme.Box(e.Graphics, box, 8, bg, border);
            if (Navigation && selected)
                Theme.Box(e.Graphics, new RectangleF(1, 10, 3, Height - 20), 2, Accent, null);
            int left = Navigation ? 13 : 11;
            if (icon != IconKind.None)
            {
                Theme.Icon(e.Graphics, icon, new Rectangle(left, (Height - 19) / 2, 19, 19), text);
                left += 28;
            }
            int end = Dropdown ? 26 : 10;
            if (Dropdown) Theme.Icon(e.Graphics, IconKind.Down, new Rectangle(Width - 23, (Height - 14) / 2, 14, 14), text);
            Theme.Text(e.Graphics, Text, Font, new Rectangle(left, 0, Width - left - end, Height), text,
                icon == IconKind.None && !Dropdown ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left);
        }
    }

    sealed class BrandMark : Control
    {
        public BrandMark() { DoubleBuffered = true; Dock = DockStyle.Fill; Margin = new Padding(0); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawIcon(AppIcon.Brand, new Rectangle(1, 14, 38, 38));
            Theme.Text(e.Graphics, "System", Theme.Heading, new Rectangle(48, 12, Width - 48, 22), Theme.Ink);
            Theme.Text(e.Graphics, "Monitor", Theme.Body, new Rectangle(48, 32, Width - 48, 21), Theme.Muted);
        }
    }

    sealed class LiveBadge : Control
    {
        string label = "計測を準備中";
        Color accent = Theme.Amber;
        public LiveBadge() { DoubleBuffered = true; Dock = DockStyle.Fill; Margin = new Padding(0); }
        public void SetState(string text, Color color) { label = text; accent = color; AccessibleName = text; Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int left = Math.Max(2, Width - 122), top = (Height - 32) / 2;
            Theme.Box(e.Graphics, new RectangleF(left, top, Width - left - 1, 32), 8,
                Theme.Blend(Theme.Surface, accent, 0.08), Theme.Blend(Theme.Border, accent, .2));
            using (var brush = new SolidBrush(accent)) e.Graphics.FillEllipse(brush, left + 11, top + 12, 8, 8);
            Theme.Text(e.Graphics, label, Theme.Small, new Rectangle(left + 25, top, Width - left - 31, 32), accent);
        }
    }

    sealed class StatTile : Control
    {
        readonly string name;
        readonly Color accent;
        string value = "—", caption;
        public StatTile(string name, Color accent)
        {
            this.name = name;
            this.accent = accent;
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            DoubleBuffered = true;
            ResizeRedraw = true;
        }
        public void SetValue(string value, string caption = null)
        {
            this.value = value;
            this.caption = caption;
            AccessibleName = name + " " + value;
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Box(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 9, Theme.Surface, Theme.Border);
            Theme.Box(e.Graphics, new RectangleF(13, 14, 5, 5), 2, accent, null);
            Theme.Text(e.Graphics, name, Theme.Small, new Rectangle(25, 4, Width - 32, 26), Theme.Muted);
            Theme.Text(e.Graphics, value, Theme.MediumNumeric, new Rectangle(13, 28, Width - 26, 30), Theme.Ink);
            if (caption != null) Theme.Text(e.Graphics, caption, Theme.Small, new Rectangle(13, 61, Width - 24, 22), Theme.Muted);
        }
    }

    sealed class CoreMap : Control
    {
        KeyValuePair<string, double?>[] readings = new KeyValuePair<string, double?>[0];
        public CoreMap() { Dock = DockStyle.Fill; DoubleBuffered = true; ResizeRedraw = true; Margin = new Padding(0); }
        public void SetReadings(IEnumerable<KeyValuePair<string, double?>> values) { readings = values.ToArray(); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int columns = Math.Max(1, Width / 65);
            int rows = Math.Max(1, Height / 33);
            int tileWidth = Math.Max(1, Width / columns - 5);
            int limit = columns * rows;
            for (int i = 0; i < Math.Min(readings.Length, limit); i++)
            {
                int x = i % columns * (tileWidth + 5), y = i / columns * 33;
                var entry = readings[i];
                if (i == limit - 1 && readings.Length > limit)
                {
                    Theme.Text(e.Graphics, "+" + (readings.Length - limit + 1), Theme.Small, new Rectangle(x, y, tileWidth, 29), Theme.Muted,
                        TextFormatFlags.HorizontalCenter);
                    break;
                }
                double amount = MonitorData.Clamp(entry.Value.GetValueOrDefault()) / 100;
                Theme.Box(e.Graphics, new RectangleF(x + 0.5f, y + 0.5f, tileWidth - 1, 28),
                    5, Theme.Blend(Theme.Elevated, Theme.Blue, amount * .32), Theme.Border);
                string value = entry.Value.HasValue ? (amount * 100).ToString("0") + "%" : "—";
                string processor = entry.Key.StartsWith("0,", StringComparison.Ordinal) ? entry.Key.Substring(2) : entry.Key;
                Theme.Text(e.Graphics, processor, Theme.Small, new Rectangle(x + 6, y, tileWidth / 2 - 4, 25), Theme.Muted);
                Theme.Text(e.Graphics, value, Theme.Small, new Rectangle(x + 22, y, tileWidth - 28, 25), Theme.Ink, TextFormatFlags.Right);
                if (amount > 0) using (var brush = new SolidBrush(Theme.Blue))
                    e.Graphics.FillRectangle(brush, x + 5, y + 23, (float)Math.Max(1, (tileWidth - 10) * amount), 2);
            }
        }
    }

    sealed class ProgressTrack : Control
    {
        double position;
        public ProgressTrack() { Dock = DockStyle.Fill; DoubleBuffered = true; Margin = new Padding(0); }
        public void SetProgress(int completed, int total)
        {
            position = total > 0 ? Math.Min(1, (double)completed / total) : 0;
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Box(e.Graphics, new RectangleF(0, 1, Width, 4), 2, Theme.Border, null);
            if (position > 0) Theme.Box(e.Graphics, new RectangleF(0, 1, (float)(Width * position), 4), 2, Theme.Teal, null);
        }
    }
}
