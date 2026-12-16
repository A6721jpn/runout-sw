using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace RunoutSw
{
    internal sealed partial class InspectionForm
    {
        private readonly DataGridView parts = Grid(false);
        private readonly DataGridView steps = Grid(false);
        private readonly DataGridView poses = Grid(false);
        private readonly ComboBox sequenceBase = Choices("自動で選択");
        private readonly CheckBox diagonals = new CheckBox { Text = "斜めも探索（26方向）", AutoSize = true };
        private readonly CheckBox tryContact = new CheckBox { Text = "始点の接触を許可", AutoSize = true };
        private readonly Label count = Caption("");
        private readonly TextBox search = new TextBox { Width = 135 };
        private static readonly string[] Modes = { "auto", "cpu", "gpu" };
        private bool filling;

        private Control IncludePanel()
        {
            parts.Columns.AddRange(
                new DataGridViewCheckBoxColumn { HeaderText = "対象", Width = 70 },
                Column("構成品 / ボディ", 320, true), Column("参照構成", 130), Column("状態", 185));
            for (int i = 1; i < parts.Columns.Count; i++) parts.Columns[i].ReadOnly = true;
            parts.CurrentCellDirtyStateChanged += (s, e) =>
            {
                if (parts.IsCurrentCellDirty) parts.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            parts.CellValueChanged += (s, e) =>
            {
                if (filling || e.RowIndex < 0) return;
                CountItems();
                InvalidateReport();
            };
            search.TextChanged += (s, e) =>
            {
                var query = search.Text.Trim();
                foreach (DataGridViewRow row in parts.Rows)
                    row.Visible = Value(row, 1).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            };
            var tools = Strip(count, count, allDistances, Caption("検索"), search,
                ActionButton("全件", () => CheckParts(null)), ActionButton("全解除", () => CheckParts(new string[0])),
                ActionButton("SW の選択のみ", UseSelection));
            var hint = Caption("チェックした対象の完成位置を検査します。工程や姿勢の指定は任意です。");
            var bottom = Strip(hint, hint,
                ActionButton("選択行を工程に追加", () => AddMotion(steps, SelectedPart())));
            return Stack(parts, tools, parts, bottom);
        }

        private string SelectedPart()
        {
            if (parts.CurrentRow == null || !parts.CurrentRow.Visible)
                throw new InvalidOperationException("工程に追加する行を選んでください。");
            parts.CurrentRow.Cells[0].Value = true;
            return Value(parts.CurrentRow, 1);
        }

        private void CheckParts(IEnumerable<string> ids)
        {
            var keep = ids == null ? null : new HashSet<string>(ids);
            filling = true;
            try
            {
                foreach (DataGridViewRow row in parts.Rows)
                    row.Cells[0].Value = keep == null || keep.Contains(Value(row, 1));
            }
            finally { filling = false; }
            CountItems();
            InvalidateReport();
        }

        private void UseSelection()
        {
            var chosen = CheckActiveDocument().Items.Where(item => item.Selected).Select(item => item.Id).ToArray();
            if (chosen.Length == 0) throw new InvalidOperationException("SOLIDWORKS で対象の構成品かボディを選んでください。");
            CheckParts(chosen);
            Notice("SOLIDWORKS で選択した対象を反映しました。");
        }

        private void CountItems()
        {
            count.Text = $"対象 {Included().Count()} / {parts.Rows.Count}　抑制中 {document?.Suppressed?.Count ?? 0}";
            tips.SetToolTip(count, document?.Suppressed == null ? "" : string.Join(Environment.NewLine, document.Suppressed));
        }

        private IEnumerable<string> Included()
        {
            return parts.Rows.Cast<DataGridViewRow>().Where(row => true.Equals(row.Cells[0].Value)).Select(row => Value(row, 1));
        }

        private bool SameDocument(DocumentInfo fresh)
        {
            return document != null && document.Document == fresh.Document && document.Configuration == fresh.Configuration
                && document.IsAssembly == fresh.IsAssembly && document.Items.Count == fresh.Items.Count
                && !document.Items.Select(i => new { i.Id, i.Configuration })
                    .Except(fresh.Items.Select(i => new { i.Id, i.Configuration })).Any();
        }

        private DocumentInfo CheckActiveDocument()
        {
            var active = host.ReadDocument();
            ValidateDocument(active);
            return active;
        }

        private void ValidateDocument(DocumentInfo active)
        {
            if (!SameDocument(active)) throw new InvalidOperationException("文書・構成・検査対象が変わりました。「文書を更新」を押してください。");
        }

        private void RefreshDocument()
        {
            var fresh = host.ReadDocument(true);
            bool keep = SameDocument(fresh);
            if (document != null && !keep && (steps.RowCount > 0 || poses.RowCount > 0 || insertionEnabled.Checked) &&
                MessageBox.Show(this, "別の文書または構成を読み込むと、現在の工程、姿勢、差し込み条件をリセットします。続けますか？",
                    "文書を更新", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            var include = keep ? new HashSet<string>(Included()) : null;
            document = fresh;
            title.Text = document.Document + "   /   " + document.Configuration;
            tips.SetToolTip(title, title.Text);
            InvalidateReport();
            search.Clear();
            filling = true;
            try
            {
                parts.Rows.Clear();
                foreach (var item in fresh.Items)
                {
                    var i = parts.Rows.Add(include == null || include.Contains(item.Id), item.Id,
                        item.Configuration, string.IsNullOrEmpty(item.Problem) ? "" : item.Problem);
                    if (!string.IsNullOrEmpty(item.Problem)) parts.Rows[i].Cells[3].Style.ForeColor = Caution;
                }
                if (!keep)
                {
                    SetInsertionComponents(fresh);
                    steps.Rows.Clear();
                    poses.Rows.Clear();
                    var names = fresh.Items.Select(item => item.Id).Cast<object>().ToArray();
                    sequenceBase.Items.Clear();
                    sequenceBase.Items.Add("自動で選択");
                    sequenceBase.Items.AddRange(names);
                    sequenceBase.SelectedIndex = 0;
                    diagonals.Checked = false;
                    tryContact.Checked = false;
                    foreach (var grid in new[] { steps, poses })
                    foreach (var col in grid.Columns.OfType<DataGridViewComboBoxColumn>())
                    {
                        col.Items.Clear();
                        if (col.Index != 1) col.Items.Add("");
                        col.Items.AddRange(names);
                    }
                    clearance.Text = "0";
                    allDistances.Checked = fresh.Items.Count <= 10;
                    thickness.Text = fresh.IsAssembly ? "" : "1";
                    tabs.SelectedIndex = 0;
                }
            }
            finally { filling = false; }
            CountItems();
            var problems = fresh.Items.Count(item => !string.IsNullOrEmpty(item.Problem));
            if (problems > 0) Notice($"状態を確認してください。取得に問題のある対象が {problems} 件あります。", true);
            else if (parts.RowCount == 0) Notice("検査できる対象がありません。", true);
            else if (!fresh.IsAssembly) Notice("肉厚はサンプル点での参考値です。目安を変更するか、空欄で省略できます。");
            else Notice("条件を確認して検査を実行してください。");
        }

        private static DataGridViewComboBoxColumn ComponentColumn(string heading)
        {
            return new DataGridViewComboBoxColumn
            {
                HeaderText = heading, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                DropDownWidth = 480, MinimumWidth = 138, FlatStyle = FlatStyle.Flat,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton
            };
        }

        private Control MotionPanel(DataGridView grid, bool pose)
        {
            grid.Columns.AddRange(Column(pose ? "姿勢 ID" : "工程 ID", 112), ComponentColumn("移動する対象"));
            if (pose)
            {
                foreach (string label in new[] { "X mm", "Y mm", "Z mm", "回転 X °", "回転 Y °", "回転 Z °" })
                    grid.Columns.Add(Column(label, 78));
            }
            else
            {
                grid.Columns.AddRange(Column("X", 50), Column("Y", 50), Column("Z", 50),
                    Column("移動 mm", 81), Column("すきま mm", 90), ComponentColumn("始点で接触可"));
                grid.Columns[7].ToolTipText = "固定側か先に取り付ける対象を選びます。工程のすきまは 0 mm にします。";
            }
            grid.CellValueChanged += (s, e) => { if (!filling) InvalidateReport(); };
            grid.DataError += (s, e) => { e.ThrowException = false; Notice("対象をリストから選び直してください。", true); };
            grid.CellClick += (s, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex >= 0 && grid.Columns[e.ColumnIndex] is DataGridViewComboBoxColumn)
                {
                    grid.BeginEdit(true);
                    if (grid.EditingControl is ComboBox combo) combo.DroppedDown = true;
                }
            };
            var heading = Caption(pose ? "各姿勢を個別に検査します。姿勢間の移動は検査しません。"
                : "上から組み付けます。工程のない対象は最初から固定します。");
            var tools = Strip(heading, heading,
                ActionButton(pose ? "姿勢を追加" : "工程を追加", () => AddMotion(grid)),
                ActionButton("上へ", () => MoveMotion(grid, -1)),
                ActionButton("下へ", () => MoveMotion(grid, 1)),
                ActionButton("削除", () => MoveMotion(grid, 0)));
            var help = Caption(pose
                ? "組立原点のまわりに X・Y・Z の順に回転した後、指定した距離だけ平行移動します。"
                : "X・Y・Z に完成位置から引き抜く方向を指定します。すきまが空欄の工程には下の最小すきまを使います。");
            if (pose) return Stack(grid, tools, grid, help);
            var find = ActionButton("組立順を自動探索", FindOrder);
            find.BackColor = Teal;
            find.ForeColor = Color.White;
            find.Font = bold;
            sequenceBase.DropDownWidth = 480;
            sequenceBase.SelectedIndexChanged += (s, e) => { if (report?.Sequence != null) InvalidateReport(); };
            diagonals.CheckedChanged += (s, e) => { if (report?.Sequence != null) InvalidateReport(); };
            tryContact.CheckedChanged += (s, e) => { if (report?.Sequence != null) InvalidateReport(); };
            tips.SetToolTip(find, "検査対象と最小すきまで、上下・左右・前後の 6 方向を探索します。");
            tips.SetToolTip(tryContact, "最小すきまが 0 mm のとき、工程ごとに 1 点だけ離れる接触を許可し、相手を工程表に記録します。重なりは許可しません。");
            tips.SetToolTip(sequenceBase, "最初に置く 1 点です。土台は工程表に含めません。SOLIDWORKS の固定や合致は変更しません。");
            var options = Strip(sequenceBase, Caption("土台"), sequenceBase, tryContact, diagonals, find);
            return Stack(grid, options, tools, grid, help);
        }

        private void FindOrder()
        {
            if (document == null) throw new InvalidOperationException("検査対象を読み込んでください。");
            if (!steps.EndEdit() || !poses.EndEdit()) throw new InvalidOperationException("入力中の工程または姿勢を確認してください。");
            var request = new Plan
            {
                AutoSequence = true, Document = document.Document, Configuration = document.Configuration,
                Include = Included().ToList(), ClearanceMm = Number(clearance.Text, "最小すきま"),
                BaseId = sequenceBase.SelectedIndex > 0 ? (string)sequenceBase.SelectedItem : null,
                Diagonals = diagonals.Checked, TryStartContact = tryContact.Checked, Backend = Modes[backend.SelectedIndex]
            };
            if (request.Include.Count < 2) throw new InvalidOperationException("検査対象を 2 点以上選んでください。");
            Plans.Validate(request, document);
            if (steps.RowCount > 0 && MessageBox.Show(this,
                "探索に成功した場合、現在の工程表を提案した順序で置き換えます。探索しますか？",
                "組立順を自動探索", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            RunOrCancel(request: request);
        }

        private void FillSteps(IEnumerable<Step> order)
        {
            steps.Rows.Clear();
            foreach (var s in order)
                steps.Rows.Add(s.Id, s.Moving, s.X.ToString("R"), s.Y.ToString("R"), s.Z.ToString("R"),
                    s.TravelMm.ToString("R"), s.ClearanceMm?.ToString("R") ?? "", s.AllowStartContactWith ?? "");
        }

        private void AddMotion(DataGridView grid, string target = null)
        {
            grid.EndEdit();
            bool pose = grid == poses;
            var rows = grid.Rows.Cast<DataGridViewRow>().ToList();
            if (target == null)
                target = Included().FirstOrDefault(name => pose || !rows.Any(r => Value(r, 1) == name));
            if (target == null) throw new InvalidOperationException("追加できる検査対象がありません。対象のチェックを確認してください。");
            if (!pose && rows.Any(r => Value(r, 1) == target))
                throw new InvalidOperationException("この構成品はすでに工程に含まれています。");
            int id = 1;
            string prefix = pose ? "P" : "S";
            while (rows.Any(r => Value(r, 0) == prefix + id)) id++;
            var row = pose ? grid.Rows.Add(prefix + id, target, 0, 0, 0, 0, 0, 0)
                : grid.Rows.Add(prefix + id, target, 0, 0, 1, 10, "", "");
            tabs.SelectedIndex = pose ? 2 : 1;
            grid.CurrentCell = grid.Rows[row].Cells[1];
            InvalidateReport();
        }

        private void MoveMotion(DataGridView grid, int shift)
        {
            if (grid.CurrentRow == null) return;
            grid.EndEdit();
            var row = grid.CurrentRow;
            int to = row.Index + shift;
            if (to < 0 || to >= grid.RowCount) return;
            grid.Rows.Remove(row);
            if (shift != 0)
            {
                grid.Rows.Insert(to, row);
                grid.CurrentCell = row.Cells[0];
            }
            InvalidateReport();
        }

        private static string Value(DataGridViewRow row, int c) => Convert.ToString(row.Cells[c].Value) ?? "";

        private static double Number(string input, string name)
        {
            if ((!double.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
                && !double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                || double.IsNaN(value) || double.IsInfinity(value))
                throw new InvalidOperationException(name + "に数値を入力してください。");
            return value;
        }

        private static double? Optional(string input, string name) =>
            string.IsNullOrWhiteSpace(input) ? (double?)null : Number(input, name);

        private static double Number(DataGridViewRow row, int c) =>
            Number(Value(row, c), $"{row.Index + 1} 行目の {row.DataGridView.Columns[c].HeaderText} ");

        private Plan ReadPlan(bool quickOnly = false)
        {
            if (document == null) throw new InvalidOperationException("文書を開き、「文書を更新」を押してください。");
            if (!quickOnly && insertionEnabled.Checked) return ReadInsertionPlan();
            if (!quickOnly && (!steps.EndEdit() || !poses.EndEdit()))
                throw new InvalidOperationException("入力中の工程または姿勢を確認してください。");
            var plan = new Plan
            {
                Document = document.Document, Configuration = document.Configuration, Backend = Modes[backend.SelectedIndex],
                Include = Included().ToList(), QuickInterference = quickOnly
            };
            if (plan.Include.Count == 0) throw new InvalidOperationException("検査対象を少なくとも 1 件選んでください。");
            if (quickOnly)
            {
                Plans.Validate(plan, document);
                return plan;
            }
            plan.MeasureAllDistances = allDistances.Checked;
            plan.ClearanceMm = Number(clearance.Text, "最小すきま");
            plan.ThicknessMm = Optional(thickness.Text, "最小肉厚");
            foreach (DataGridViewRow row in steps.Rows)
                plan.Steps.Add(new Step
                {
                    Id = Value(row, 0).Trim(), Moving = Value(row, 1), X = Number(row, 2), Y = Number(row, 3),
                    Z = Number(row, 4), TravelMm = Number(row, 5), ClearanceMm = Optional(Value(row, 6), "工程のすきま"),
                    AllowStartContactWith = Value(row, 7) == "" ? null : Value(row, 7)
                });
            foreach (DataGridViewRow row in poses.Rows)
                plan.Poses.Add(new Pose
                {
                    Id = Value(row, 0).Trim(), Moving = Value(row, 1), Xmm = Number(row, 2), Ymm = Number(row, 3),
                    Zmm = Number(row, 4), RxDeg = Number(row, 5), RyDeg = Number(row, 6), RzDeg = Number(row, 7)
                });
            Plans.Validate(plan, document);
            return plan;
        }

        private void LoadSettings()
        {
            CheckActiveDocument();
            using (var picker = new OpenFileDialog { Title = "検査条件を開く", Filter = "JSON (*.json)|*.json", RestoreDirectory = true })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                LoadSettings(host.LoadPlan(picker.FileName));
            }
        }

        internal void LoadSettings(Plan plan)
        {
            if (document == null || !SameDocument(host.ReadDocument())) RefreshDocument();
            CheckActiveDocument();
            Plans.Validate(plan, document);
            CheckParts(plan.Include.Count == 0 ? null : plan.Include);
            backend.SelectedIndex = Array.IndexOf(Modes, plan.Backend);
            clearance.Text = plan.ClearanceMm.ToString("R");
            allDistances.Checked = plan.MeasureAllDistances;
            thickness.Text = plan.ThicknessMm?.ToString("R") ?? "";
            sequenceBase.SelectedIndex = plan.BaseId == null ? 0 : sequenceBase.Items.IndexOf(plan.BaseId);
            diagonals.Checked = plan.Diagonals;
            tryContact.Checked = plan.TryStartContact;
            FillSteps(plan.Steps);
            poses.Rows.Clear();
            foreach (var p in plan.Poses)
                poses.Rows.Add(p.Id, p.Moving, p.Xmm.ToString("R"), p.Ymm.ToString("R"), p.Zmm.ToString("R"),
                    p.RxDeg.ToString("R"), p.RyDeg.ToString("R"), p.RzDeg.ToString("R"));
            SetInsertionOptions(plan.Insertion);
            if (plan.Insertion != null) tabs.SelectedTab = insertionPage;
            else tabs.SelectedIndex = plan.AutoSequence || steps.RowCount > 0 ? 1 : poses.RowCount > 0 ? 2 : 0;
            if (plan.AutoSequence) { Notice("探索条件を読み込みました。「組立順を自動探索」で開始します。"); return; }
            Notice(plan.QuickInterference ? "高速干渉の対象を読み込みました。右下の「高速干渉」で開始します。" : "検査条件を読み込みました。");
        }
    }
}
