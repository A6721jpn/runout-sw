using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RunoutSw
{
    internal sealed partial class InspectionForm : Form
    {
        private static readonly Color Ink = Color.FromArgb(30, 49, 69);
        private static readonly Color Muted = Color.FromArgb(73, 96, 118);
        private static readonly Color Teal = Color.FromArgb(0, 107, 103);
        private static readonly Color Fault = Color.FromArgb(170, 43, 40);
        private static readonly Color Caution = Color.FromArgb(145, 84, 3);
        private static readonly Color Border = Color.FromArgb(209, 219, 228);

        private readonly IHost host;
        private DocumentInfo document;
        private Report report;
        private CancellationTokenSource running;
        private readonly ToolTip tips = new ToolTip { AutoPopDelay = 20000 };
        private readonly Label title = Caption("文書を読み込み中…");
        private readonly Label status = Caption("");
        private readonly TabControl tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(17, 6) };
        private readonly ComboBox backend = Choices("自動", "CPU", "GPU");
        private readonly TextBox clearance = new TextBox { Width = 72, Text = "0" };
        private readonly TextBox thickness = new TextBox { Width = 72 };
        private readonly CheckBox allDistances = new CheckBox { Text = "全組の距離", AutoSize = true };
        private readonly Button run;
        private readonly Button quick;
        private readonly TableLayoutPanel settings;
        private readonly TableLayoutPanel header;
        private readonly TabPage resultsPage;
        private readonly Font bold;

        internal bool IsRunning => running != null;

        internal InspectionForm(IHost host)
        {
            this.host = host;
            SuspendLayout();
            Text = "Runout  |  組立検証";
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            Font = new Font("Yu Gothic UI", 10f);
            bold = new Font(Font, FontStyle.Bold);
            ForeColor = Ink;
            BackColor = Color.FromArgb(243, 246, 249);
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            ShowIcon = false;
            MinimumSize = new Size(770, 490);
            ClientSize = new Size(960, 600);

            title.Font = bold;
            title.ForeColor = Color.White;
            var name = Caption("RUNOUT");
            name.Font = bold;
            name.ForeColor = Color.FromArgb(108, 227, 201);
            name.Margin = new Padding(2, 0, 16, 0);
            var refresh = ActionButton("文書を更新", RefreshDocument);
            header = Strip(title, name, title, refresh);
            header.Padding = new Padding(12, 5, 10, 5);
            header.BackColor = Ink;

            AddPage("検査対象", IncludePanel());
            AddPage("組立順", MotionPanel(steps, false));
            AddPage("指定姿勢", MotionPanel(poses, true));
            resultsPage = AddPage("検査結果", ResultPanel());

            var load = ActionButton("条件を開く", LoadSettings);
            var save = ActionButton("条件を保存", () => Save(false));
            settings = Strip(null, Caption("最小すきま mm"), clearance, Caption("肉厚の目安 mm"), thickness,
                Caption("計算"), backend, new Panel { Width = 1, Height = 1 }, load, save);
            settings.Padding = new Padding(9, 4, 9, 2);
            tips.SetToolTip(clearance, "完成位置と指定姿勢、すきまを指定しない各工程に適用します。");
            tips.SetToolTip(thickness, "サンプル点で肉厚を調べます。判定の目安を正の数で入力します。空欄なら省略します。");
            tips.SetToolTip(backend, "自動では検査内容と使用できる機器に応じて計算方法を決めます。");
            tips.SetToolTip(allDistances, "全組の最短距離を測定します。部品が多いと時間がかかります。オフでも干渉と要求すきまは検査します。");
            allDistances.CheckedChanged += DetailedSettingsChanged;
            backend.SelectedIndexChanged += (s, e) => InvalidateReport();
            clearance.TextChanged += DetailedSettingsChanged;
            thickness.TextChanged += DetailedSettingsChanged;

            quick = ActionButton("高速干渉", () => RunOrCancel(true));
            quick.MinimumSize = new Size(108, 38);
            quick.Font = bold;
            tips.SetToolTip(quick, "選んだ対象の完成位置だけを検査します。表示形状で候補を絞り、実体で確認します。微小干渉の確認と距離・体積・肉厚・経路の測定には「検査を実行」を使ってください。");
            run = ActionButton("検査を実行", () => RunOrCancel());
            run.MinimumSize = new Size(132, 38);
            run.Font = bold;
            run.BackColor = Teal;
            run.ForeColor = Color.White;
            run.FlatAppearance.BorderSize = 0;
            var footer = Strip(status, status, quick, run);
            footer.Padding = new Padding(9, 5, 10, 7);
            footer.BackColor = Color.White;
            tabs.Margin = new Padding(10, 9, 10, 2);
            Controls.Add(Stack(tabs, header, tabs, settings, footer));
            Shown += (s, e) =>
            {
                foreach (var grid in new[] { parts, steps, poses, results })
                {
                    foreach (DataGridViewColumn col in grid.Columns)
                        if (col.AutoSizeMode != DataGridViewAutoSizeColumnMode.Fill)
                            col.Width = Math.Max(col.Width * DeviceDpi / 96,
                                TextRenderer.MeasureText(col.HeaderText, Font).Width + 16);
                    grid.RowTemplate.Height = Math.Max(30, Font.Height + 8);
                }
                if (document == null) Attempt(RefreshDocument);
            };
            FormClosing += (s, e) =>
            {
                if (IsRunning && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    RunOrCancel();
                }
            };
            ResumeLayout(true);
        }

        internal void Shutdown()
        {
            running?.Cancel();
            Dispose();
        }

        private void DetailedSettingsChanged(object sender, EventArgs args)
        {
            if (report?.Plan.QuickInterference != true) InvalidateReport();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tips.Dispose();
                bold?.Dispose();
            }
            base.Dispose(disposing);
        }

        private TabPage AddPage(string caption, Control content)
        {
            var page = new TabPage(caption) { Padding = new Padding(9), BackColor = Color.White };
            page.Controls.Add(content);
            tabs.TabPages.Add(page);
            return page;
        }

        private static Label Caption(string value)
        {
            return new Label
            {
                Text = value, AutoSize = true, Anchor = AnchorStyles.Left,
                TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, ForeColor = Muted
            };
        }

        private static ComboBox Choices(params string[] entries)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 84 };
            box.Items.AddRange(entries);
            box.SelectedIndex = 0;
            return box;
        }

        private Button ActionButton(string text, Action action)
        {
            var b = new Button
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Text = text,
                FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Ink,
                Padding = new Padding(7, 2, 7, 2), Anchor = AnchorStyles.Left
            };
            b.FlatAppearance.BorderColor = Border;
            b.Click += (s, e) => Attempt(action);
            return b;
        }

        private static TableLayoutPanel Strip(Control expand, params Control[] controls)
        {
            var strip = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
                Margin = Padding.Empty, RowCount = 1, ColumnCount = controls.Length
            };
            foreach (var c in controls)
            {
                bool stretch = c == expand || (expand == null && c is Panel);
                strip.ColumnStyles.Add(stretch ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
                if (stretch)
                {
                    c.Dock = DockStyle.Fill;
                    if (c is Label label)
                    {
                        label.AutoSize = false;
                        label.AutoEllipsis = true;
                    }
                }
                else c.Anchor = AnchorStyles.Left;
                // SOLIDWORKS can reorder sibling windows when a button takes focus.
                // Keep each control in its own column, especially the status label.
                strip.Controls.Add(c, strip.Controls.Count, 0);
            }
            return strip;
        }

        private static TableLayoutPanel Stack(Control expand, params Control[] controls)
        {
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Margin = Padding.Empty, RowCount = controls.Length, ColumnCount = 1
            };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var c in controls)
            {
                panel.RowStyles.Add(c == expand ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
                panel.Controls.Add(c);
            }
            return panel;
        }

        private static DataGridView Grid(bool readOnly)
        {
            var g = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, ReadOnly = readOnly,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                EnableHeadersVisualStyles = false, BorderStyle = BorderStyle.None, GridColor = Border,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                BackgroundColor = Color.FromArgb(248, 250, 252), AutoGenerateColumns = false,
                EditMode = DataGridViewEditMode.EditOnEnter
            };
            var cells = g.DefaultCellStyle;
            cells.Padding = new Padding(3, 1, 3, 1);
            cells.SelectionBackColor = Color.FromArgb(212, 238, 236);
            cells.SelectionForeColor = Ink;
            g.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = Color.FromArgb(230, 237, 244), ForeColor = Ink,
                SelectionBackColor = Color.FromArgb(230, 237, 244),
                Padding = new Padding(3, 5, 3, 5), WrapMode = DataGridViewTriState.True
            };
            g.RowTemplate.Height = 30;
            return g;
        }

        private static DataGridViewColumn Column(string heading, int width, bool fill = false)
        {
            return new DataGridViewTextBoxColumn
            {
                HeaderText = heading, SortMode = DataGridViewColumnSortMode.NotSortable,
                AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
                Width = width, MinimumWidth = fill ? 96 : 32
            };
        }

        private void Notice(string message, bool error = false)
        {
            status.Text = message;
            status.ForeColor = error ? Fault : Muted;
            tips.SetToolTip(status, message);
        }

        private void Attempt(Action action)
        {
            try { action(); }
            catch (Exception ex) { Notice(ex.Message, true); }
        }

        private void Save(bool result)
        {
            var plan = result ? null : ReadPlan();
            using (var picker = new SaveFileDialog
            {
                Title = result ? "検査結果を保存" : "検査条件を保存", RestoreDirectory = true,
                Filter = "JSON (*.json)|*.json", FileName = result ? "runout-report.json" : "runout-plan.json",
                DefaultExt = "json", AddExtension = true, OverwritePrompt = true
            })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                if (result) host.SaveReport(picker.FileName, report);
                else host.SavePlan(picker.FileName, plan);
                Notice("保存しました　" + picker.FileName);
            }
        }

        private sealed class Updates : IProgress<string>
        {
            private readonly Action<string> post;
            internal Updates(Action<string> post) { this.post = post; }
            public void Report(string message) => post(message);
        }

        private bool Post(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return false;
            try { BeginInvoke(action); return true; }
            catch (InvalidOperationException) { return false; }
        }

        private void RunOrCancel(bool quickOnly = false, Plan request = null)
        {
            if (IsRunning)
            {
                running.Cancel();
                Notice("検査を中止しています…");
                return;
            }

            var plan = request ?? ReadPlan(quickOnly);
            CheckActiveDocument();
            InvalidateReport();
            var cts = new CancellationTokenSource();
            running = cts;
            quick.Enabled = header.Enabled = tabs.Enabled = settings.Enabled = false;
            run.Text = "検査を中止";
            run.BackColor = Fault;
            Notice(plan.AutoSequence ? "組立順を探索します。検査対象と最小すきまを使います。" :
                quickOnly ? "高速干渉　完成位置のみを検査します。距離・体積・肉厚・工程は省略します。" : "検査を開始しています…");
            var progress = new Updates(line => Post(() =>
            {
                if (running == cts && !cts.IsCancellationRequested) Notice(line);
            }));
            try
            {
                host.RunAsync(plan, progress, cts.Token, ShowConfirmed).ContinueWith(done =>
                {
                    if (!Post(() => Complete(done))) cts.Dispose();
                }, TaskScheduler.Default);
            }
            catch
            {
                RestoreControls();
                throw;
            }
        }

        private void Complete(Task<Report> task)
        {
            bool canceled = running.IsCancellationRequested;
            RestoreControls();
            try
            {
                var result = task.GetAwaiter().GetResult();
                if (canceled) throw new OperationCanceledException();
                if (result.Sequence?.Complete == true) FillSteps(result.Sequence.Steps);
                ShowReport(result);
            }
            catch (OperationCanceledException) { Notice("検査を中止しました。"); }
            catch (Exception ex) { Notice(ex.Message, true); }
        }

        private void RestoreControls()
        {
            running.Dispose();
            running = null;
            if (report == null && visible.Length != 0)
            {
                FilterResults();
                summary.Text = "未検査";
                summary.ForeColor = Muted;
            }
            quick.Enabled = header.Enabled = tabs.Enabled = settings.Enabled = true;
            run.Text = "検査を実行";
            run.BackColor = Teal;
        }
    }
}
