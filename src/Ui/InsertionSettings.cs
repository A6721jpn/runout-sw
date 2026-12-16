using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace RunoutSw
{
    internal sealed partial class InspectionForm
    {
        private TabPage insertionPage;
        private Control insertionOptions;
        private readonly CheckBox insertionEnabled = new CheckBox { Text = "差し込み検査を使う", AutoSize = true };
        private readonly ComboBox insertionMoving = Choices("選択してください");
        private readonly ComboBox insertionOrigin = Choices("現在位置が開始", "現在位置が着座");
        private readonly ComboBox insertionExpectation = Choices("指定なし", "通過", "途中で停止");
        private readonly ComboBox targetSource = Choices("検査対象のチェックを使う", "一覧から個別に選択");
        private readonly ComboBox positionSource = Choices("開始と着座", "任意の位置", "等間隔");
        private readonly CheckedListBox insertionTargets = new CheckedListBox
        {
            CheckOnClick = true, Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false
        };
        private readonly TextBox insertionX = Input("0", 40);
        private readonly TextBox insertionY = Input("0", 40);
        private readonly TextBox insertionZ = Input("-1", 40);
        private readonly TextBox insertionLength = Input("30");
        private readonly TextBox sweepLength = Input("");
        private readonly TextBox insertionClearance = Input("");
        private readonly TextBox insertionPositions = Input("", 260);
        private readonly TextBox insertionStart = Input("0");
        private readonly TextBox insertionEnd = Input("30");
        private readonly TextBox insertionPitch = Input("5");
        private static readonly string[] Expectations = { "Any", "Pass", "Stop" };

        private static TextBox Input(string text, int width = 66) => new TextBox { Text = text, Width = width };

        private Control InsertionPanel()
        {
            insertionMoving.DropDownWidth = 480;
            insertionOrigin.Width = 132;
            insertionExpectation.Width = 105;
            targetSource.Width = 190;
            positionSource.Width = 105;
            var source = ActionButton("SW の選択を移動側に", PickMoving);
            var selectFixed = ActionButton("SW の選択を固定側に", PickTargets);
            var positions = Strip(insertionPositions, insertionPositions);
            var range = Strip(null, Caption("開始"), insertionStart, Caption("終了"), insertionEnd,
                Caption("ピッチ"), insertionPitch);
            void UpdateControls()
            {
                insertionOptions.Enabled = insertionEnabled.Checked;
                insertionTargets.Enabled = targetSource.SelectedIndex == 1;
                positions.Visible = positionSource.SelectedIndex == 1;
                range.Visible = positionSource.SelectedIndex == 2;
                if (!filling) InvalidateReport();
            }
            var moving = Strip(insertionMoving, Caption("移動側"), insertionMoving, source);
            var fixedSide = Strip(null, Caption("固定側"), targetSource, selectFixed);
            var coordinate = Strip(null, Caption("基準"), insertionOrigin, Caption("期待結果"), insertionExpectation);
            var direction = Strip(null, Caption("アセンブリ座標の差し込み方向"),
                Caption("X"), insertionX, Caption("Y"), insertionY, Caption("Z"), insertionZ);
            var length = Strip(null, Caption("着座までの総移動 mm"), insertionLength,
                Caption("経路検査の終了 mm"), sweepLength, Caption("差し込みのすきま mm"), insertionClearance);
            insertionOptions = Stack(insertionTargets, moving, coordinate, direction, length,
                Strip(null, Caption("確認位置（開始からの移動 mm）"), positionSource),
                positions, range, fixedSide, insertionTargets);
            tips.SetToolTip(insertionMoving, "アセンブリ内のインスタンスを1つ選びます。");
            tips.SetToolTip(sweepLength, "空欄なら着座までの経路を検査します。途中までを連続検査する場合は開始からの距離を指定します。");
            tips.SetToolTip(insertionClearance, "空欄なら画面下の最小すきまを使います。");
            tips.SetToolTip(insertionPositions, "移動量を半角スペース、カンマ、または読点で区切って入力します。例 0, 5, 29.985, 30");
            foreach (var box in new[] { insertionMoving, insertionOrigin, insertionExpectation, targetSource, positionSource })
                box.SelectedIndexChanged += (s, e) =>
                {
                    if (box == insertionMoving && insertionMoving.SelectedIndex > 0)
                    {
                        int index = insertionTargets.Items.IndexOf(insertionMoving.SelectedItem);
                        if (index >= 0) insertionTargets.SetItemChecked(index, false);
                    }
                    UpdateControls();
                };
            foreach (var field in new[] { insertionX, insertionY, insertionZ, insertionLength, sweepLength, insertionClearance,
                insertionPositions, insertionStart, insertionEnd, insertionPitch })
                field.TextChanged += (s, e) => { if (!filling) InvalidateReport(); };
            insertionTargets.ItemCheck += (s, e) =>
            {
                if (Equals(insertionTargets.Items[e.Index], insertionMoving.SelectedItem))
                    e.NewValue = CheckState.Unchecked;
                if (!filling) InvalidateReport();
            };
            insertionEnabled.CheckedChanged += (s, e) => UpdateControls();
            var import = ActionButton("着座基準の工程から設定", ImportSeatedStep);
            tips.SetToolTip(import, "組立順で選んだ工程の引き抜き方向を反転し、着座を基準に差し込み条件へ転記します。");
            UpdateControls();
            return Stack(insertionOptions, Strip(null, insertionEnabled, import), insertionOptions);
        }

        private void SetInsertionComponents(DocumentInfo fresh)
        {
            insertionEnabled.Enabled = fresh.IsAssembly;
            insertionMoving.Items.Clear();
            insertionMoving.Items.Add("選択してください");
            insertionTargets.Items.Clear();
            if (fresh.IsAssembly)
            {
                var names = fresh.Items.Select(item => item.Id).Cast<object>().ToArray();
                insertionMoving.Items.AddRange(names);
                insertionTargets.Items.AddRange(names);
            }
            SetInsertionOptions(null);
        }

        private void PickMoving()
        {
            var selected = CheckActiveDocument().Items.Where(i => i.Selected).ToArray();
            if (selected.Length != 1) throw new InvalidOperationException("SOLIDWORKS で移動側の部品を1つ選んでください。");
            insertionMoving.SelectedItem = selected[0].Id;
        }

        private void PickTargets()
        {
            var names = CheckActiveDocument().Items.Where(i => i.Selected && i.Id != (string)insertionMoving.SelectedItem)
                .Select(i => i.Id).ToArray();
            if (names.Length == 0) throw new InvalidOperationException("SOLIDWORKS で固定側の部品を選んでください。");
            targetSource.SelectedIndex = 1;
            CheckInsertionTargets(names);
        }

        private void ImportSeatedStep()
        {
            if (document?.IsAssembly != true || !steps.EndEdit() || steps.CurrentRow == null)
                throw new InvalidOperationException("「組立順」で着座位置からの引き抜き工程を選んでください。");
            var row = steps.CurrentRow;
            var moving = Value(row, 1);
            var direction = new[] { -Number(row, 2), -Number(row, 3), -Number(row, 4) };
            InsertionMath.UnitDirection(direction);
            var length = Number(row, 5);
            var targets = Included().Where(id => id != moving).ToArray();
            if (insertionMoving.Items.IndexOf(moving) < 1 || !(length > 0) || targets.Length == 0)
                throw new InvalidOperationException("工程の部品、移動量、固定側の検査対象を確認してください。");
            SetInsertionOptions(new InsertionOptions
            {
                Moving = moving, Targets = targets, Direction = direction, FromSeated = true, LengthMm = length
            }, Optional(Value(row, 6), "工程のすきま"));
            Notice("着座を基準に、反転した差し込み方向を設定しました。");
        }

        private void CheckInsertionTargets(string[] names)
        {
            for (int i = 0; i < insertionTargets.Items.Count; i++)
                insertionTargets.SetItemChecked(i, names.Contains((string)insertionTargets.Items[i]));
        }

        private Plan ReadInsertionPlan()
        {
            if (insertionMoving.SelectedIndex < 1)
                throw new InvalidOperationException("差し込みの移動側を1つ選んでください。");
            var moving = (string)insertionMoving.SelectedItem;
            var fixedList = targetSource.SelectedIndex == 0 ? Included() : insertionTargets.CheckedItems.Cast<string>();
            var targets = fixedList.Where(id => id != moving).ToArray();
            if (targets.Length == 0)
                throw new InvalidOperationException("固定側を1つ以上選んでください。");
            var options = new InsertionOptions
            {
                Moving = moving, Targets = targets, FromSeated = insertionOrigin.SelectedIndex == 1,
                Direction = new[] { Number(insertionX.Text, "方向 X"), Number(insertionY.Text, "方向 Y"), Number(insertionZ.Text, "方向 Z") },
                LengthMm = Number(insertionLength.Text, "総移動"), SweepLengthMm = Optional(sweepLength.Text, "経路検査の終了"),
                Expectation = Expectations[insertionExpectation.SelectedIndex]
            };
            if (positionSource.SelectedIndex == 1)
            {
                var positions = insertionPositions.Text.Split(new[] { ' ', '\t', ',', '、', '，' },
                    StringSplitOptions.RemoveEmptyEntries);
                if (positions.Length == 0) throw new InvalidOperationException("確認位置を1点以上入力してください。");
                options.PositionsMm = positions.Select(value => Number(value, "確認位置")).ToArray();
            }
            if (positionSource.SelectedIndex == 2)
            {
                options.StartMm = Number(insertionStart.Text, "確認位置の開始");
                options.EndMm = Number(insertionEnd.Text, "確認位置の終了");
                options.PitchMm = Number(insertionPitch.Text, "ピッチ");
            }
            var plan = new Plan
            {
                Document = document.Document, Configuration = document.Configuration, Backend = Modes[backend.SelectedIndex],
                ClearanceMm = Optional(insertionClearance.Text, "差し込みのすきま") ?? Number(clearance.Text, "最小すきま"),
                Include = new[] { moving }.Concat(targets).ToList(),
                Insertion = options
            };
            Plans.Validate(plan, document);
            return plan;
        }

        private void SetInsertionOptions(InsertionOptions options, double? clearanceOverride = null)
        {
            insertionEnabled.Checked = options != null;
            insertionMoving.SelectedIndex = options == null ? 0 : insertionMoving.Items.IndexOf(options.Moving);
            insertionOrigin.SelectedIndex = options?.FromSeated == true ? 1 : 0;
            insertionExpectation.SelectedIndex = options == null ? 0 : Array.IndexOf(Expectations, options.Expectation);
            insertionX.Text = InputValue(options?.Direction[0] ?? 0);
            insertionY.Text = InputValue(options?.Direction[1] ?? 0);
            insertionZ.Text = InputValue(options?.Direction[2] ?? -1);
            insertionLength.Text = InputValue(options?.LengthMm ?? 30);
            sweepLength.Text = InputValue(options?.SweepLengthMm);
            insertionClearance.Text = InputValue(clearanceOverride);
            insertionStart.Text = InputValue(options?.StartMm ?? 0);
            insertionEnd.Text = InputValue(options?.EndMm ?? options?.LengthMm ?? 30);
            insertionPitch.Text = InputValue(options?.PitchMm ?? 5);
            insertionPositions.Text = options?.PositionsMm == null ? "" : string.Join(", ", options.PositionsMm.Select(p => InputValue(p)));
            positionSource.SelectedIndex = options?.PositionsMm?.Length > 0 ? 1 : options?.StartMm.HasValue == true ? 2 : 0;
            targetSource.SelectedIndex = options?.Targets?.Length > 0 ? 1 : 0;
            CheckInsertionTargets(options?.Targets ?? Array.Empty<string>());
        }

        private static string InputValue(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "";
    }
}
