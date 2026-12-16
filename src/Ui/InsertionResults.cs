using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace RunoutSw
{
    internal sealed partial class InspectionForm
    {
        private readonly DataGridView insertionResults = Grid(true);
        private readonly TextBox insertionSummary = Readout(66);
        private readonly TextBox insertionDetail = Readout(76);
        private readonly ComboBox insertionFilter = Choices("すべて", "干渉", "要確認", "通過");
        private readonly ComboBox resultTarget = Choices("全固定側");
        private readonly ComboBox resultRegion = Choices("該当する接触領域なし");
        private Button displayContact;
        private Button clearContact;
        private Button reinspect;
        private InsertionRow[] insertionRows = Array.Empty<InsertionRow>();
        private ContactRegion[] offeredRegions = Array.Empty<ContactRegion>();
        private InsertionRow regionRow;
        private bool updatingInsertionResults;

        private static TextBox Readout(int height) => new TextBox
        {
            Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true, Height = height,
            BackColor = Color.White, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill
        };

        private Control InsertionResultPanel()
        {
            insertionSummary.Font = bold;
            resultTarget.Width = 180;
            resultTarget.DropDownWidth = 480;
            resultRegion.Width = 172;
            resultRegion.DropDownWidth = 480;
            displayContact = ActionButton("接触位置を表示", DisplayContact);
            clearContact = ActionButton("表示を解除", () =>
            {
                host.ClearContactPreview();
                Notice("接触表示を解除しました。");
            });
            reinspect = ActionButton("結果の条件で再検査", Reinspect);
            var filterTools = Strip(resultTarget, Caption("判定"), insertionFilter, Caption("固定側"), resultTarget,
                ActionButton("結果を開く", OpenReport), ActionButton("結果を保存", () => Save(true)));
            var previewTools = Strip(resultRegion, Caption("接触領域"), resultRegion, displayContact, clearContact, reinspect);
            insertionResults.Columns.AddRange(Column("判定", 103), Column("検査", 102),
                Column("固定側", 155, true), Column("移動 mm", 95), Column("残り mm", 95),
                Column("すきま mm", 106), Column("重なり mm³", 124), Column("実体確認", 88));
            for (int c = 3; c <= 6; c++)
                insertionResults.Columns[c].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            insertionResults.VirtualMode = true;
            insertionResults.CellValueNeeded += (s, e) =>
            {
                if (e.RowIndex < 0 || e.RowIndex >= insertionRows.Length) return;
                var row = insertionRows[e.RowIndex];
                switch (e.ColumnIndex)
                {
                    case 0: e.Value = InsertionVerdict(row); break;
                    case 1: e.Value = row.Kind == "Sweep" ? "連続経路" : "指定位置"; break;
                    case 2: e.Value = row.Target; break;
                    case 3: e.Value = Format(row.TravelMm); break;
                    case 4: e.Value = Format(row.RemainingMm); break;
                    case 5: e.Value = Format(row.GapMm); break;
                    case 6: e.Value = Format(row.VolumeMm3); break;
                    case 7: e.Value = row.NativeConfirmed ? "あり" : "–"; break;
                }
            };
            insertionResults.CellFormatting += (s, e) =>
            {
                if (e.ColumnIndex != 0 || e.RowIndex < 0 || e.RowIndex >= insertionRows.Length) return;
                string value = insertionRows[e.RowIndex].Status;
                e.CellStyle.ForeColor = e.CellStyle.SelectionForeColor =
                    value == "Interference" ? Fault : value == "Pass" ? Teal : Caution;
                e.CellStyle.Font = bold;
            };
            insertionResults.CurrentCellChanged += (s, e) =>
            {
                if (SelectedInsertionRow != regionRow) UpdateInsertionSelection();
            };
            insertionFilter.SelectedIndexChanged += (s, e) => FilterInsertionResults();
            resultTarget.SelectedIndexChanged += (s, e) => FilterInsertionResults();
            resultRegion.SelectedIndexChanged += (s, e) =>
            {
                if (updatingInsertionResults) return;
                ClearSelectedPreview();
                ShowInsertionDetail();
            };
            return Stack(insertionResults, insertionSummary, filterTools, insertionResults, previewTools, insertionDetail);
        }

        private static string InsertionVerdict(string value)
        {
            switch (value)
            {
                case "Interference": return "干渉";
                case "Contact": return "接触";
                case "Clearance": return "すきま不足";
                case "Candidate": return "接触候補";
                case "Pass": return "通過";
                default: return "判定不能";
            }
        }

        private static string InsertionVerdict(InsertionRow row) =>
            row.Status == "Pass" && row.Unresolved?.Length > 0 ? "一部通過" : InsertionVerdict(row.Status);

        private void ShowInsertionReport(bool saved)
        {
            var result = report.Insertion;
            insertionSummary.Text = $"{report.Document} ／ {report.Configuration}" +
                (report.MeshToleranceMm.HasValue ? $"　メッシュ許容差 {Format(report.MeshToleranceMm)} mm" : "") +
                Environment.NewLine + result.Summary;
            updatingInsertionResults = true;
            try
            {
                resultTarget.Items.Clear();
                resultTarget.Items.Add("全固定側");
                resultTarget.Items.AddRange((result.Rows ?? Array.Empty<InsertionRow>()).Select(row => row.Target)
                    .Where(target => !string.IsNullOrEmpty(target)).Distinct().Cast<object>().ToArray());
                resultTarget.SelectedIndex = 0;
                insertionFilter.SelectedIndex = 0;
            }
            finally { updatingInsertionResults = false; }
            FilterInsertionResults();
            clearContact.Enabled = true;
            reinspect.Enabled = true;
            Notice(saved ? "保存した結果を表示しています。接触位置を見るには「結果の条件で再検査」を押してください。" :
                $"差し込み検査完了　所要時間 {report.ElapsedMs / 1000.0:0.###} 秒");
        }

        private void FilterInsertionResults()
        {
            if (updatingInsertionResults) return;
            updatingInsertionResults = true;
            try
            {
                insertionResults.RowCount = 0;
                var rows = report?.Insertion?.Rows ?? Array.Empty<InsertionRow>();
                var target = SelectedTarget;
                insertionRows = rows.Where(row => (target == null || row.Target == target) &&
                    (insertionFilter.SelectedIndex == 0 ||
                     (insertionFilter.SelectedIndex == 1 && row.Status == "Interference") ||
                     (insertionFilter.SelectedIndex == 2 && row.Status != "Interference" &&
                        (row.Status != "Pass" || row.Unresolved?.Length > 0)) ||
                     (insertionFilter.SelectedIndex == 3 && row.Status == "Pass" && !(row.Unresolved?.Length > 0)))).ToArray();
                insertionResults.RowCount = insertionRows.Length;
                if (insertionRows.Length > 0) insertionResults.CurrentCell = insertionResults.Rows[0].Cells[0];
            }
            finally { updatingInsertionResults = false; }
            UpdateInsertionSelection();
        }

        private string SelectedTarget => resultTarget.SelectedIndex > 0 ? (string)resultTarget.SelectedItem : null;

        private InsertionRow SelectedInsertionRow
        {
            get
            {
                int at = insertionResults.CurrentCell?.RowIndex ?? -1;
                return at >= 0 && at < insertionRows.Length ? insertionRows[at] : null;
            }
        }

        private ContactRegion SelectedRegion => resultRegion.SelectedIndex > 0 && resultRegion.SelectedIndex <= offeredRegions.Length
            ? offeredRegions[resultRegion.SelectedIndex - 1] : null;

        private void ClearSelectedPreview()
        {
            if (host.ClearContactPreview()) Notice("接触表示を解除しました。");
        }

        private void UpdateInsertionSelection()
        {
            var result = report?.Insertion;
            if (updatingInsertionResults || result == null) return;
            ClearSelectedPreview();
            var previous = SelectedRegion;
            var row = regionRow = SelectedInsertionRow;
            var target = SelectedTarget;
            bool hasScope = row != null || insertionFilter.SelectedIndex == 0;
            offeredRegions = hasScope ? InspectionHost.PreviewRegions(result, target, row) : Array.Empty<ContactRegion>();
            bool hasPose = hasScope && InspectionHost.PreviewTravel(result, target, row).HasValue;
            updatingInsertionResults = true;
            try
            {
                resultRegion.Items.Clear();
                if (offeredRegions.Length > 0)
                {
                    var earliest = offeredRegions.Min(region => region.TravelMm);
                    int count = offeredRegions.Count(region => region.TravelMm == earliest);
                    resultRegion.Items.Add($"最も早い確認位置（{count}/{offeredRegions.Length} 件）");
                    foreach (var region in offeredRegions)
                        resultRegion.Items.Add($"{region.Id}　{region.Target}");
                }
                else resultRegion.Items.Add(hasPose ? "選択範囲の接触候補の姿勢" : "該当する接触領域なし");
                resultRegion.SelectedIndex = Array.IndexOf(offeredRegions, previous) + 1;
            }
            finally { updatingInsertionResults = false; }
            resultRegion.Enabled = offeredRegions.Length > 0;
            displayContact.Enabled = !savedReport && (offeredRegions.Length > 0 || hasPose);
            ShowInsertionDetail();
        }

        private void ShowInsertionDetail()
        {
            var row = SelectedInsertionRow;
            var region = SelectedRegion;
            var rowText = row == null ? "" : $"{row.Target}　{InsertionVerdict(row)}" + Environment.NewLine + row.Detail;
            foreach (var interval in row?.Unresolved ?? Array.Empty<InsertionInterval>())
                if (interval != null)
                    rowText += $"{Environment.NewLine}未確定 {Format(interval.FromMm)} ～ {Format(interval.ToMm)} mm　{interval.Reason}";
            if (row?.NativeClearMm != null && row.NativeInterferenceMm.HasValue)
                rowText += $"{Environment.NewLine}実体確認　非干渉 {Format(row.NativeClearMm)} mm ／ 干渉 {Format(row.NativeInterferenceMm)} mm";
            if (region == null) { insertionDetail.Text = rowText; return; }
            string method = region.Method == "NativeIntersectionBounds" ?
                (region.ExtraMm > 0 ? "接触直後の推定領域（実体の重なり範囲）" : "実体の重なり範囲") : region.Method;
            insertionDetail.Text = $"{region.Id}　{region.Target}　{method}{Environment.NewLine}" +
                $"代表位置 ({Coordinates(region.CenterMm)}) mm　範囲 ({Coordinates(region.MinMm)}) ～ ({Coordinates(region.MaxMm)}) mm" +
                $"{Environment.NewLine}表示姿勢の移動 {Format(region.TravelMm)} mm　候補からの追加移動 {Format(region.ExtraMm)} mm" +
                Environment.NewLine + rowText;
        }

        private static string Coordinates(double[] values) =>
            values?.Length == 3 ? string.Join(", ", values.Select(v => Format(v))) : "–";

        private void DisplayContact()
        {
            string message = host.ShowContactPreview(report, SelectedRegion?.Id, SelectedTarget, SelectedInsertionRow);
            Notice(message);
            WindowState = FormWindowState.Minimized;
        }

        private void Reinspect()
        {
            var plan = report.Plan;
            host.ClearContactPreview();
            LoadSettings(plan);
            RunOrCancel(request: plan, refreshGeometry: true);
        }

        private void OpenReport()
        {
            using (var picker = new OpenFileDialog { Title = "検査結果を開く", Filter = "JSON (*.json)|*.json", RestoreDirectory = true })
            {
                if (picker.ShowDialog(this) == DialogResult.OK) ShowSavedReport(host.LoadReport(picker.FileName));
            }
        }

        internal void ShowSavedReport(Report saved)
        {
            host.ClearContactPreview();
            ShowReport(saved, saved: true);
        }
    }
}
