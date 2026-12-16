using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace RunoutSw
{
    internal sealed partial class InspectionForm
    {
        private readonly DataGridView results = Grid(true);
        private readonly Label summary = Caption("未検査");
        private readonly ComboBox filter = Choices("すべて", "不合格", "判定不能", "合格", "候補なし");
        private readonly TextBox detail = new TextBox
        {
            Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true,
            BorderStyle = BorderStyle.None, BackColor = Color.White, Dock = DockStyle.Fill, Height = 62
        };
        private Button export;
        private Button locate;
        private Button measure;
        private Button useSavedPlan;
        private Finding[] visible = new Finding[0];
        private Control ordinaryResultPanel;
        private Control insertionResultPanel;
        private bool savedReport;

        private Control ResultPanel()
        {
            ordinaryResultPanel = OrdinaryResultPanel();
            insertionResultPanel = InsertionResultPanel();
            insertionResultPanel.Visible = false;
            var container = new Panel { Dock = DockStyle.Fill };
            container.Controls.Add(ordinaryResultPanel);
            container.Controls.Add(insertionResultPanel);
            return container;
        }

        private Control OrdinaryResultPanel()
        {
            summary.Font = bold;
            filter.SelectedIndexChanged += (s, e) => FilterResults();
            export = ActionButton("結果を保存", () => Save(true));
            locate = ActionButton("SW で選択", LocateResult);
            measure = ActionButton("体積を測定", MeasureOverlap);
            measure.Visible = false;
            tips.SetToolTip(measure, "選択した 1 組の重なり体積を測定し、結果に追加します。");
            export.Enabled = locate.Enabled = false;
            var tools = Strip(summary, summary, filter, locate, ActionButton("結果を開く", OpenReport), export);
            useSavedPlan = ActionButton("結果の条件を開く", () => LoadSettings(report.Plan));
            useSavedPlan.Visible = false;
            results.Columns.AddRange(Column("判定", 98), Column("検査", 96), Column("工程・姿勢", 112),
                Column("対象", 145, true), Column("相手", 145, true), Column("距離 mm", 110),
                Column("重なり mm³", 132), Column("移動 mm", 110));
            for (var c = 5; c <= 7; c++) results.Columns[c].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            results.VirtualMode = true;
            results.CellValueNeeded += (s, e) =>
            {
                if (e.RowIndex < 0 || e.RowIndex >= visible.Length) return;
                var f = visible[e.RowIndex];
                switch (e.ColumnIndex)
                {
                    case 0: e.Value = Verdict(f.Verdict); break;
                    case 1: e.Value = Kind(f.Kind); break;
                    case 2: e.Value = f.Stage; break;
                    case 3: e.Value = f.First; break;
                    case 4: e.Value = f.Second; break;
                    case 5: e.Value = f.DistanceMm == null && f.DistanceLowerBoundMm > 0
                        ? "≥ " + (Math.Floor(f.DistanceLowerBoundMm.Value * 1000) / 1000).ToString("0.###")
                        : Format(f.DistanceMm); break;
                    case 6:
                        var omitted = report?.Sequence != null ||
                            (report?.Plan.QuickInterference != false && !f.VolumeMeasurementMs.HasValue);
                        e.Value = f.Interference == true && !f.VolumeMm3.HasValue
                            ? (omitted ? "省略" : "未確定") : Format(f.VolumeMm3);
                        break;
                    case 7: e.Value = Format(f.AtMm); break;
                }
            };
            results.CellFormatting += (s, e) =>
            {
                if (e.ColumnIndex != 0 || e.RowIndex < 0 || e.RowIndex >= visible.Length) return;
                e.CellStyle.ForeColor = e.CellStyle.SelectionForeColor = Tone(visible[e.RowIndex].Verdict);
                e.CellStyle.Font = bold;
            };
            results.CurrentCellChanged += (s, e) => ShowDetail();
            results.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) Attempt(LocateResult); };
            return Stack(results, tools, results, Strip(detail, detail, measure, useSavedPlan));
        }

        private static string Kind(string kind)
        {
            switch (kind)
            {
                case "Static": return "完成位置";
                case "Sweep": return "直線経路";
                case "Pose": return "指定姿勢";
                case "Thickness": return "肉厚";
                case "Input": return "入力";
                default: return kind;
            }
        }

        private static string Format(double? mm) => mm?.ToString("G7") ?? "–";
        private static string Verdict(string value) => value == "Fail" ? "不合格" :
            value == "Pass" ? "合格" : value == "Screened" ? "候補なし" : "判定不能";
        private static Color Tone(string value) => value == "Fail" ? Fault : value == "Pass" ? Teal : Caution;

        private Finding CurrentFinding
        {
            get
            {
                int index = results.CurrentCell?.RowIndex ?? -1;
                return index < 0 || index >= visible.Length ? null : visible[index];
            }
        }

        private void LocateResult()
        {
            if (savedReport) return;
            var f = CurrentFinding;
            if (f == null || string.IsNullOrEmpty(f.First)) return;
            CheckActiveDocument();
            host.Select(f.First, f.Second);
            Notice("SOLIDWORKS で選択しました。");
        }

        private void MeasureOverlap()
        {
            var f = CurrentFinding;
            if (f?.Interference != true || f.VolumeMeasurementMs.HasValue) return;
            // Disabling a focused button otherwise moves typing into the clearance box.
            results.Focus();
            measure.Enabled = false;
            Notice("選択した組の重なり体積を測定しています…");
            status.Refresh();
            try
            {
                UseWaitCursor = true;
                host.MeasureOverlap(f);
                results.Invalidate();
                Notice($"体積の測定に {f.VolumeMeasurementMs / 1000.0:0.###} 秒かかりました。");
            }
            finally
            {
                UseWaitCursor = false;
                ShowDetail();
            }
        }

        private void ShowDetail()
        {
            var f = CurrentFinding;
            locate.Enabled = !savedReport && report != null && !string.IsNullOrEmpty(f?.First);
            measure.Visible = !savedReport && report?.Plan.QuickInterference == true && f?.Interference == true;
            measure.Enabled = f != null && !f.VolumeMeasurementMs.HasValue;
            if (f == null) { detail.Clear(); return; }
            var values = new[]
            {
                f.DistanceMm.HasValue ? (f.Kind == "Thickness" ? "肉厚 " : "距離 ") + f.DistanceMm.Value.ToString("G10") + " mm" : null,
                f.VolumeMm3 > 0 ? "重なり " + f.VolumeMm3.Value.ToString("G10") + " mm³" : null,
                f.AtMm.HasValue ? "完成位置から " + f.AtMm.Value.ToString("G10") + " mm" : null
            };
            detail.Text = string.Join("　/　", new[] { f.Stage, f.First, f.Second }.Where(v => !string.IsNullOrEmpty(v))) +
                Environment.NewLine + f.Detail + Environment.NewLine + string.Join("　", values.Where(v => v != null));
        }

        private void FilterResults()
        {
            results.RowCount = 0;
            visible = report == null ? new Finding[0] : report.Findings
                .Where(f => filter.SelectedIndex == 0 || Verdict(f.Verdict) == filter.Text)
                .OrderBy(f => f.Verdict == "Fail" ? 0 : f.Verdict == "Unknown" ? 1 : 2).ToArray();
            results.RowCount = visible.Length;
            if (visible.Length > 0) results.CurrentCell = results.Rows[0].Cells[0];
            ShowDetail();
        }

        private void ShowReport(Report result, bool saved = false)
        {
            report = result;
            savedReport = saved;
            bool insertion = result.Insertion != null;
            ordinaryResultPanel.Visible = !insertion;
            insertionResultPanel.Visible = insertion;
            if (insertion)
            {
                ShowInsertionReport(saved);
                tabs.SelectedTab = resultsPage;
                return;
            }
            int failed = result.Findings.Count(f => f.Verdict == "Fail");
            int passed = result.Findings.Count(f => f.Verdict == "Pass");
            int unknown = result.Findings.Count(f => f.Verdict == "Unknown");
            summary.Text = result.Plan.QuickInterference
                ? $"高速干渉　干渉 {failed}/{result.Findings.Count(f => f.Kind == "Static")} 組　候補なし {result.ScreenedPairs}　判定不能 {unknown}"
                : $"総合 {Verdict(result.Verdict)}　　合格 {passed}　不合格 {failed}　判定不能 {unknown}";
            var sequence = result.Sequence;
            if (sequence?.Steps != null && sequence.Remaining != null)
                summary.Text = sequence.Complete
                    ? $"組立順　{sequence.Steps.Count} 工程　通過 {passed} 組"
                    : $"探索未完了　残り {sequence.Remaining.Count} 点　不合格 {failed}　判定不能 {unknown}";
            summary.ForeColor = Tone(result.Verdict);
            export.Enabled = true;
            useSavedPlan.Visible = saved;
            if (filter.SelectedIndex == 0) FilterResults();
            else filter.SelectedIndex = 0;
            tabs.SelectedTab = resultsPage;
            if (saved) { Notice("保存した検査結果を開きました。対象を表示するには再検査してください。"); return; }
            if (sequence != null)
            {
                string warning = sequence.NeedsRebuild ? "要再構築。更新後に再確認してください。　" : "";
                if (sequence.Complete)
                {
                    tabs.SelectedIndex = 1;
                    Notice($"探索完了　{sequence.Steps.Count} 工程　土台 {sequence.BaseId}　" +
                        (sequence.NeedsRebuild ? warning : "「条件を保存」で工程表を保存できます。"), sequence.NeedsRebuild);
                }
                else Notice($"取り外し可能 {sequence.Steps.Count} 点。工程表は変更していません。" +
                    (sequence.NeedsRebuild ? warning : "方向と相手を確認してください。"), true);
                return;
            }
            var reused = result.ReusedItems == 0 ? "" : $"　再利用 {result.ReusedItems} 点・{result.ReusedPairs} 組";
            var gpu = result.GpuPairs > 0 ? $"　GPU 計算 {result.GpuPairs:N0} 組" : "";
            var method = result.GpuPairs > 0 ? "GPU" : result.IntersectionQueries > 0 ? "CPU" : "";
            Notice(result.Plan.QuickInterference
                ? $"高速干渉 {result.ElapsedMs / 1000.0:0.###} 秒　{method}{reused}　微小干渉の確認は「検査を実行」へ"
                : $"{result.Backend}{gpu}{reused}　所要時間 {result.ElapsedMs:N0} ms");
        }

        private void InvalidateReport()
        {
            if (report == null) return;
            if (report.Insertion != null) host.ClearContactPreview();
            report = null;
            insertionResultPanel.Visible = false;
            ordinaryResultPanel.Visible = true;
            FilterResults();
            export.Enabled = false;
            useSavedPlan.Visible = false;
            summary.Text = "未検査";
            summary.ForeColor = Muted;
            Notice("条件を変更しました。再度検査を実行してください。");
        }
    }
}
