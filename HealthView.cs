using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SystemMonitor
{
    sealed class HealthView : UserControl
    {
        readonly ThemeButton selection = new ThemeButton(), start = new ThemeButton(IconKind.Play),
            stop = new ThemeButton(IconKind.Stop), choose = new ThemeButton(IconKind.Folder);
        readonly ContextMenuStrip checkMenu = new ContextMenuStrip();
        readonly Label folderLabel = MonitorWindow.MakeLabel("", 9, MonitorWindow.Muted);
        readonly Label status = MonitorWindow.MakeLabel("実行するテストを選べます。", 10, Theme.Muted);
        readonly Label empty = MonitorWindow.MakeLabel("テストを実行すると、部品ごとの結果がここに表示されます。", 10, Theme.Muted);
        readonly Label detailTitle = MonitorWindow.MakeLabel("結果の詳細", 12, Theme.Ink);
        readonly ProgressTrack progress = new ProgressTrack();
        readonly StatTile passed = new StatTile("合格", Theme.Teal), failed = new StatTile("異常検出", Theme.Red),
            flagged = new StatTile("要確認", Theme.Amber), unavailable = new StatTile("判定不能", Theme.Blue);
        readonly DataGridView resultGrid = MonitorWindow.Table("テスト対象", "判定", "結果");
        readonly DetailText detail = new DetailText();
        readonly List<CheckResult> output = new List<CheckResult>();
        readonly GridViewport resultsViewport;
        string folder = Path.GetTempPath();
        CancellationTokenSource active;
        int selectedIndex;
        public event EventHandler Finished;
        public bool IsRunning { get { return active != null; } }

        public HealthView()
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            BackColor = MonitorWindow.Background;
            var layout = MonitorWindow.Stack(148, 12, 65, 12, -1, 12, 111, 25);
            Controls.Add(layout);

            var testLayout = MonitorWindow.Stack(43, 39, 23, 6);
            testLayout.BackColor = Theme.Surface;
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = new Padding(0), WrapContents = false };
            StyleButton(selection, "すべてのテスト", 223);
            selection.Name = "CheckSelection";
            selection.Dropdown = true;
            checkMenu.Font = Theme.Body;
            var names = new[] { "すべてのテスト" }.Concat(HardwareCheck.Available.Select(check => check.Name)).ToArray();
            for (int index = 0; index < names.Length; index++)
            {
                int choice = index;
                var item = new ToolStripMenuItem(names[index]) { Checked = index == 0 };
                item.Click += (sender, e) => {
                    selectedIndex = choice;
                    foreach (ToolStripMenuItem option in checkMenu.Items) option.Checked = option == item;
                    selection.Text = item.Text;
                    UpdateSettings();
                };
                checkMenu.Items.Add(item);
            }
            selection.ContextMenuStrip = checkMenu;
            selection.Click += (sender, e) => checkMenu.Show(selection, new Point(0, selection.Height));
            StyleButton(start, "開始", 101);
            start.Primary = true;
            StyleButton(stop, "中止", 101);
            start.Click += async (sender, e) => await RunSelectedAsync();
            stop.Click += (sender, e) => Stop();
            actions.Controls.AddRange(new Control[] { selection, start, stop });
            testLayout.Controls.Add(actions, 0, 0);

            var pathRow = Theme.Columns(-155, 100);
            StyleButton(choose, "テスト先を選ぶ", 147);
            choose.Click += (sender, e) => ChooseFolder();
            pathRow.Controls.Add(choose, 0, 0);
            pathRow.Controls.Add(folderLabel, 1, 0);
            testLayout.Controls.Add(pathRow, 0, 1);
            testLayout.Controls.Add(status, 0, 2);
            testLayout.Controls.Add(progress, 0, 3);
            var testPanel = new SurfacePanel(Theme.Surface, 14);
            testPanel.Controls.Add(testLayout);
            layout.Controls.Add(testPanel, 0, 0);
            layout.Controls.Add(MonitorWindow.Tiles(passed, failed, flagged, unavailable), 0, 2);

            resultGrid.Columns[0].FillWeight = 120;
            resultGrid.Columns[1].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            resultGrid.Columns[1].Width = 103;
            resultGrid.Columns[2].FillWeight = 230;
            resultGrid.SelectionChanged += (sender, e) => {
                var item = resultGrid.SelectedRows.Count == 0 ? null : resultGrid.SelectedRows[0].Tag as CheckResult;
                ShowDetail(item);
            };
            var resultBody = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0), BackColor = Theme.Surface };
            empty.TextAlign = ContentAlignment.MiddleCenter;
            resultsViewport = new GridViewport(resultGrid) { Visible = false };
            resultBody.Controls.Add(resultsViewport);
            resultBody.Controls.Add(empty);
            empty.BringToFront();
            layout.Controls.Add(MonitorWindow.Section("診断結果", resultBody), 0, 4);
            detail.Dock = DockStyle.Fill;
            detail.BackColor = Theme.Surface;
            detail.ForeColor = Theme.Muted;
            detail.ReadOnly = true;
            detail.Multiline = true;
            detail.Margin = new Padding(0);
            detail.BorderStyle = BorderStyle.None;
            detail.ScrollBars = ScrollBars.None;
            detail.AccessibleName = "選択したテストの詳細";
            detailTitle.Font = Theme.Heading;
            layout.Controls.Add(MonitorWindow.Section(detailTitle, new DetailViewport(detail), 27), 0, 6);
            layout.Controls.Add(MonitorWindow.MakeLabel("合格は、テストした範囲で異常が見つからなかったことを示します。", 9, Theme.Muted), 0, 7);
            UpdateSettings();
        }

        static void StyleButton(ThemeButton button, string text, int width)
        {
            button.Text = text;
            button.Width = width;
            button.Height = 35;
            button.Margin = new Padding(0, 1, 7, 0);
            button.BackColor = Theme.Surface;
        }

        void ChooseFolder()
        {
            using (var dialog = new FolderBrowserDialog { SelectedPath = folder, ShowNewFolderButton = false,
                Description = "ストレージ読み書き診断用の一時ファイルを置くフォルダーを選択してください。" })
            {
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                folder = dialog.SelectedPath;
                UpdateSettings();
            }
        }

        void UpdateSettings()
        {
            bool storage = selectedIndex == 0 || selectedIndex == 4;
            choose.Enabled = storage && !IsRunning;
            choose.Visible = storage;
            selection.Enabled = !IsRunning;
            start.Enabled = !IsRunning;
            stop.Enabled = IsRunning;
            folderLabel.Text = storage ? "読み書きテスト先  ·  " + folder + "  (一時ファイル64 MiB)" : "";
        }

        public void Stop()
        {
            if (active == null || active.IsCancellationRequested) return;
            active.Cancel();
            stop.Enabled = false;
            status.Text = "中止しています。実行中の処理が戻り次第、停止します。";
        }

        async Task RunSelectedAsync()
        {
            if (IsRunning) return;
            active = new CancellationTokenSource();
            CancellationToken token = active.Token;
            output.Clear();
            resultGrid.Rows.Clear();
            ShowDetail(null);
            empty.Text = "診断を実行しています。完了したテストから結果を表示します。";
            resultsViewport.Hide();
            empty.Show();
            var checks = selectedIndex == 0 ? HardwareCheck.Available : new[] { HardwareCheck.Available[selectedIndex - 1] };
            progress.SetProgress(0, checks.Length);
            UpdateCounts();
            UpdateSettings();
            try
            {
                for (int i = 0; i < checks.Length && !token.IsCancellationRequested; i++)
                {
                    HardwareCheck check = checks[i];
                    status.Text = string.Format("実行中  {0} / {1}   ·   {2}", i + 1, checks.Length, check.Name);
                    string targetFolder = folder;
                    var results = new List<CheckResult>();
                    await Task.Run(() => check.Run(targetFolder, token, results.Add));
                    foreach (CheckResult result in results) Display(result);
                    if (!token.IsCancellationRequested) progress.SetProgress(i + 1, checks.Length);
                }
                status.Text = token.IsCancellationRequested ? "診断を中止しました。" : "診断が完了しました。結果の行を選ぶと詳細を確認できます。";
                if (output.Count == 0) empty.Text = "表示できる診断結果がありません。";
            }
            finally
            {
                active.Dispose();
                active = null;
                UpdateSettings();
                var finished = Finished;
                if (finished != null) finished(this, EventArgs.Empty);
            }
        }

        void Display(CheckResult item)
        {
            output.Add(item);
            empty.Hide();
            resultsViewport.Show();
            string line = item.Detail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            int index = resultGrid.Rows.Add(item.Target, StatusText(item.State), line);
            DataGridViewRow row = resultGrid.Rows[index];
            row.Tag = item;
            row.Height = resultGrid.RowTemplate.Height;
            row.Cells[1].Style.ForeColor = item.State == CheckState.Passed ? Theme.Teal :
                item.State == CheckState.Failed ? Theme.Red : item.State == CheckState.Attention ? Theme.Amber : Theme.Muted;
            if (index == 0)
            {
                row.Selected = true;
                ShowDetail(item);
            }
            UpdateCounts();
        }

        void UpdateCounts()
        {
            passed.SetValue(output.Count(row => row.State == CheckState.Passed).ToString());
            failed.SetValue(output.Count(row => row.State == CheckState.Failed).ToString());
            flagged.SetValue(output.Count(row => row.State == CheckState.Attention).ToString());
            unavailable.SetValue(output.Count(row => row.State == CheckState.Unavailable).ToString());
        }

        void ShowDetail(CheckResult item)
        {
            detailTitle.Text = item == null ? "結果の詳細" : item.Target + "   ·   " + StatusText(item.State);
            detail.Text = item == null ? "" : item.Detail;
        }

        static string StatusText(CheckState state)
        {
            switch (state)
            {
                case CheckState.Passed: return "合格";
                case CheckState.Failed: return "異常検出";
                case CheckState.Attention: return "要確認";
                case CheckState.Cancelled: return "中止";
                default: return "判定不能";
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) checkMenu.Dispose();
            base.Dispose(disposing);
        }
    }
}
