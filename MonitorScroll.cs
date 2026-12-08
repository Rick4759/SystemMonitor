using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class ScrollRail : Control
    {
        readonly bool vertical;
        int value, maximum, page, grab;
        bool hover, dragging;

        public event Action<int> Requested;

        public ScrollRail(bool vertical)
        {
            this.vertical = vertical;
            BackColor = Theme.Surface;
            ForeColor = Theme.Ink;
            AccessibleRole = AccessibleRole.ScrollBar;
            AccessibleName = vertical ? "縦スクロール" : "横スクロール";
            TabStop = true;
            SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void SetRange(int current, int max, int visible)
        {
            current = Math.Max(0, Math.Min(current, max));
            if (current == value && max == maximum && visible == page) return;
            value = current;
            maximum = max;
            page = visible;
            Invalidate();
        }

        Rectangle Track
        {
            get { return vertical ? new Rectangle((Width - 8) / 2, 3, 8, Math.Max(0, Height - 6))
                : new Rectangle(3, (Height - 8) / 2, Math.Max(0, Width - 6), 8); }
        }

        internal Rectangle Thumb
        {
            get
            {
                Rectangle track = Track;
                int extent = vertical ? track.Height : track.Width;
                int length = maximum == 0 ? extent : Math.Min(extent, Math.Max(27,
                    (int)Math.Round(extent * ((double)page / (page + maximum)))));
                int offset = maximum > 0 ? (int)Math.Round((extent - length) * ((double)value / maximum)) : 0;
                return vertical ? new Rectangle(track.X, track.Y + offset, track.Width, length)
                    : new Rectangle(track.X + offset, track.Y, length, track.Height);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Box(e.Graphics, Track, 4, Theme.Grid, null);
            Color color = dragging ? Theme.Teal : hover ? Theme.Blend(Theme.Muted, Theme.Teal, .41) :
                Theme.Blend(Theme.Border, Theme.Muted, .49);
            Rectangle thumb = Thumb;
            if (thumb.Width > 0 && thumb.Height > 0)
                Theme.Box(e.Graphics, thumb, 4, color, Focused && ShowFocusCues ? (Color?)Theme.Teal : null);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || maximum == 0) return;
            Focus();
            int point = Along(e.Location);
            Rectangle thumb = Thumb;
            int start = Start(thumb);
            if (point >= start && point < start + Length(thumb))
            {
                grab = point - start;
                dragging = true;
                Capture = true;
                Invalidate();
            }
            else MoveTo(value + (point < start ? -Math.Max(1, page) : Math.Max(1, page)));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            Rectangle track = Track;
            int travel = Length(track) - Length(Thumb);
            if (travel > 0)
                MoveTo((int)Math.Round((Along(e.Location) - grab - Start(track)) * (double)maximum / travel));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) Capture = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture) { dragging = false; Invalidate(); }
            base.OnMouseCaptureChanged(e);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Up: case Keys.Down: case Keys.Left: case Keys.Right:
                case Keys.Home: case Keys.End: case Keys.PageUp: case Keys.PageDown: return true;
                default: return base.IsInputKey(keyData);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int step = vertical ? 1 : 18;
            switch (e.KeyCode)
            {
                case Keys.Up: case Keys.Left: MoveTo(value - step); break;
                case Keys.Down: case Keys.Right: MoveTo(value + step); break;
                case Keys.PageUp: MoveTo(value - page); break;
                case Keys.PageDown: MoveTo(value + page); break;
                case Keys.Home: MoveTo(0); break;
                case Keys.End: MoveTo(maximum); break;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            MoveTo(value - e.Delta / SystemInformation.MouseWheelScrollDelta * (vertical ? 3 : 48));
            base.OnMouseWheel(e);
        }

        void MoveTo(int next)
        {
            next = Math.Max(0, Math.Min(maximum, next));
            if (next != value && Requested != null) Requested(next);
        }

        int Along(Point position) { return vertical ? position.Y : position.X; }
        int Start(Rectangle area) { return vertical ? area.Top : area.Left; }
        int Length(Rectangle area) { return vertical ? area.Height : area.Width; }
    }

    sealed class MonitorGrid : DataGridView
    {
        int wheelRemainder;
        public MonitorGrid()
        {
            DoubleBuffered = true;
            ScrollBars = ScrollBars.None;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var view = Parent as GridViewport;
            if (view == null) { base.OnMouseWheel(e); return; }
            wheelRemainder += e.Delta;
            int steps = wheelRemainder / SystemInformation.MouseWheelScrollDelta;
            wheelRemainder %= SystemInformation.MouseWheelScrollDelta;
            if (steps != 0) view.MoveByWheel(steps, (ModifierKeys & Keys.Shift) != 0);
            var handled = e as HandledMouseEventArgs;
            if (handled != null) handled.Handled = true;
        }
    }

    sealed class GridViewport : Panel
    {
        const int RailSize = 16;
        readonly DataGridView grid;
        readonly ScrollRail vertical = new ScrollRail(true), horizontal = new ScrollRail(false);
        bool updating, pending;
        int rowsPerPage, verticalMaximum, horizontalMaximum;

        public GridViewport(DataGridView grid)
        {
            this.grid = grid;
            Dock = DockStyle.Fill;
            BackColor = Theme.Surface;
            Margin = new Padding(0);
            grid.Dock = DockStyle.None;
            Controls.Add(grid);
            Controls.Add(vertical);
            Controls.Add(horizontal);
            vertical.Requested += ScrollRows;
            horizontal.Requested += ScrollColumns;
            grid.Scroll += (sender, e) => SyncPosition();
            grid.RowsAdded += (sender, e) => QueueLayout();
            grid.RowsRemoved += (sender, e) => QueueLayout();
            grid.ColumnWidthChanged += (sender, e) => QueueLayout();
            grid.ColumnStateChanged += (sender, e) => { if (e.StateChanged == DataGridViewElementStates.Visible) QueueLayout(); };
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            LayoutRails();
        }

        void QueueLayout()
        {
            if (pending || updating || !IsHandleCreated || IsDisposed) return;
            pending = true;
            BeginInvoke(new Action(() => {
                pending = false;
                if (!IsDisposed) LayoutRails();
            }));
        }

        internal void LayoutRails()
        {
            if (updating || grid == null || !Visible) return;
            updating = true;
            try
            {
                int heading = grid.ColumnHeadersVisible ? grid.ColumnHeadersHeight : 0;
                int rowHeight = Math.Max(1, grid.RowTemplate.Height);
                int columns = grid.Columns.GetColumnsWidth(DataGridViewElementStates.Visible);
                int minimumWidth = grid.Columns.CastColumnsMinWidth();
                int neededWidth = grid.AutoSizeColumnsMode == DataGridViewAutoSizeColumnsMode.Fill ? minimumWidth : columns;
                bool across = neededWidth > ClientSize.Width;
                bool down = (long)grid.RowCount * rowHeight > Math.Max(0, ClientSize.Height - heading - (across ? RailSize : 0));
                across = neededWidth > Math.Max(0, ClientSize.Width - (down ? RailSize : 0));
                down = (long)grid.RowCount * rowHeight > Math.Max(0, ClientSize.Height - heading - (across ? RailSize : 0));
                int width = Math.Max(0, ClientSize.Width - (down ? RailSize : 0));
                int height = Math.Max(0, ClientSize.Height - (across ? RailSize : 0));
                grid.SetBounds(0, 0, width, height);
                vertical.SetBounds(width, heading, RailSize, Math.Max(0, height - heading));
                horizontal.SetBounds(0, height, width, RailSize);
                rowsPerPage = Math.Max(1, (height - heading) / rowHeight);
                verticalMaximum = Math.Max(0, grid.RowCount - rowsPerPage);
                horizontalMaximum = Math.Max(0, grid.Columns.GetColumnsWidth(DataGridViewElementStates.Visible) - width);
                if (!across && grid.HorizontalScrollingOffset != 0) grid.HorizontalScrollingOffset = 0;
                vertical.Visible = down && verticalMaximum > 0;
                horizontal.Visible = across && horizontalMaximum > 0;
                SyncPosition();
            }
            finally { updating = false; }
        }

        public void MoveByWheel(int steps, bool across)
        {
            if (across && horizontalMaximum > 0)
                ScrollColumns(grid.HorizontalScrollingOffset - steps * 48);
            else
            {
                int lines = SystemInformation.MouseWheelScrollLines;
                if (lines != 0) ScrollRows(grid.FirstDisplayedScrollingRowIndex - steps * (lines < 0 ? rowsPerPage : lines));
            }
        }

        void ScrollRows(int row)
        {
            if (grid.RowCount == 0 || verticalMaximum == 0) return;
            row = Math.Max(0, Math.Min(verticalMaximum, row));
            if (row != grid.FirstDisplayedScrollingRowIndex) grid.FirstDisplayedScrollingRowIndex = row;
            SyncPosition();
        }

        void ScrollColumns(int pixel)
        {
            pixel = Math.Max(0, Math.Min(horizontalMaximum, pixel));
            if (pixel != grid.HorizontalScrollingOffset) grid.HorizontalScrollingOffset = pixel;
            SyncPosition();
        }

        void SyncPosition()
        {
            vertical.SetRange(grid.FirstDisplayedScrollingRowIndex, verticalMaximum, rowsPerPage);
            horizontal.SetRange(grid.HorizontalScrollingOffset, horizontalMaximum, grid.ClientSize.Width);
        }
    }

    static class ScrollColumnWidths
    {
        public static int CastColumnsMinWidth(this DataGridViewColumnCollection columns)
        {
            int width = 0;
            foreach (DataGridViewColumn column in columns)
            {
                if (!column.Visible) continue;
                var sizing = column.InheritedAutoSizeMode;
                width += sizing == DataGridViewAutoSizeColumnMode.Fill ? column.MinimumWidth : column.Width;
            }
            return width;
        }
    }

    sealed class DetailText : TextBox
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr first, IntPtr second);

        public int LineCount { get { return IsHandleCreated ? SendMessage(Handle, 0xBA, IntPtr.Zero, IntPtr.Zero).ToInt32() : 0; } }
        public int FirstLine { get { return IsHandleCreated ? SendMessage(Handle, 0xCE, IntPtr.Zero, IntPtr.Zero).ToInt32() : 0; } }
        public void ScrollTo(int line)
        {
            if (IsHandleCreated) SendMessage(Handle, 0xB6, IntPtr.Zero, new IntPtr(line - FirstLine));
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var viewport = Parent as DetailViewport;
            if (viewport != null)
            {
                int lines = SystemInformation.MouseWheelScrollLines;
                if (lines != 0)
                    viewport.ScrollByWheel(e.Delta / SystemInformation.MouseWheelScrollDelta, lines);
                var handled = e as HandledMouseEventArgs;
                if (handled != null) handled.Handled = true;
            }
            else base.OnMouseWheel(e);
        }
    }

    sealed class DetailViewport : Panel
    {
        readonly DetailText text;
        readonly ScrollRail rail = new ScrollRail(true);
        bool updating;
        int maximum, page;

        public DetailViewport(DetailText text)
        {
            this.text = text;
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            BackColor = Theme.Surface;
            text.Dock = DockStyle.None;
            text.ScrollBars = ScrollBars.None;
            Controls.Add(text);
            Controls.Add(rail);
            rail.Requested += ScrollTo;
            text.TextChanged += (sender, e) => Adjust();
            text.HandleCreated += (sender, e) => Adjust();
            text.KeyUp += (sender, e) => Sync();
            text.MouseUp += (sender, e) => Sync();
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            Adjust();
        }

        void Adjust()
        {
            if (updating || text == null || !Visible) return;
            updating = true;
            try
            {
                int width = ClientSize.Width;
                int height = ClientSize.Height;
                page = Math.Max(1, height / Math.Max(1, text.Font.Height));
                text.SetBounds(0, 0, width, height);
                bool overflow = text.LineCount > page;
                if (overflow) text.SetBounds(0, 0, Math.Max(0, width - 16), height);
                rail.SetBounds(Math.Max(0, width - 16), 0, 16, height);
                rail.Visible = overflow;
                maximum = Math.Max(0, text.LineCount - page);
                Sync();
            }
            finally { updating = false; }
        }

        public void ScrollByWheel(int steps, int lines)
        {
            if (steps != 0) ScrollTo(text.FirstLine - steps * (lines < 0 ? page : lines));
        }
        public void RestoreLine(int line) { ScrollTo(line); }

        void ScrollTo(int line)
        {
            text.ScrollTo(Math.Max(0, Math.Min(maximum, line)));
            Sync();
        }
        void Sync() { rail.SetRange(text.FirstLine, maximum, page); }
    }
}
