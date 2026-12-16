using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Web.Script.Serialization;
using System.Xml;

namespace RunoutSw
{
    internal static class Plans
    {
        private const int MaxChars = 32 * 1024 * 1024;

        private static JavaScriptSerializer Json()
            => new JavaScriptSerializer { MaxJsonLength = MaxChars, RecursionLimit = 32 };

        internal static string Encode(object value) => Json().Serialize(value);

        internal static Plan Parse(string text)
        {
            CheckUniqueFields(text);
            var json = Json();
            var root = json.DeserializeObject(text) as IDictionary<string, object>;
            if (root == null || !root.ContainsKey("Version"))
                throw new InvalidDataException("工程表の Version がありません。");
            CheckFields<Plan>(root);
            if (root.TryGetValue("Insertion", out var insertion) && insertion != null)
                InsertionPlan.CheckJson(insertion);
            foreach (string list in new[] { "Steps", "Poses" })
            {
                if (!root.ContainsKey(list)) continue;
                var rows = root[list] as object[] ?? throw new InvalidDataException(list + " は配列で指定してください。");
                foreach (object value in rows)
                {
                    var row = value as IDictionary<string, object>;
                    if (row == null) throw new InvalidDataException(list + " の行が不正です。");
                    if (list == "Steps")
                    {
                        CheckFields<Step>(row);
                        if (!(row.ContainsKey("X") && row.ContainsKey("Y") && row.ContainsKey("Z") && row.ContainsKey("TravelMm")))
                            throw new InvalidDataException("工程には方向 X, Y, Z と移動量 TravelMm が必要です。");
                    }
                    else CheckFields<Pose>(row);
                }
            }
            return json.ConvertToType<Plan>(root);
        }

        private static void CheckUniqueFields(string text)
        {
            if (text == null || text.Length > MaxChars) throw new InvalidDataException("工程表のサイズが不正です。");
            var bytes = Encoding.UTF8.GetBytes(text);
            var limits = new XmlDictionaryReaderQuotas { MaxDepth = 32, MaxStringContentLength = MaxChars };
            using (var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, limits))
            {
                var scopes = new Stack<HashSet<string>>();
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.EndElement) scopes.Pop();
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    string key = reader.GetAttribute("item") ?? reader.LocalName;
                    if (scopes.Count != 0 && scopes.Peek()?.Add(key) == false)
                        throw new InvalidDataException("工程表の項目が重複しています。 " + key);
                    if (!reader.IsEmptyElement)
                        scopes.Push(reader.GetAttribute("type") == "object" ? new HashSet<string>(StringComparer.Ordinal) : null);
                }
            }
        }

        private static void CheckFields<T>(IDictionary<string, object> row)
        {
            foreach (string name in row.Keys)
                if (typeof(T).GetProperty(name) == null)
                    throw new InvalidDataException("未対応の項目です。 " + name);
        }

        internal static List<string> Validate(Plan plan, DocumentInfo doc)
        {
            if (plan == null || plan.Version != 1 || plan.Include == null || plan.Steps == null || plan.Poses == null)
                throw new InvalidDataException("工程表のバージョンか項目の形式が不正です。");
            if (plan.Document != doc.Document || plan.Configuration != doc.Configuration)
                throw new InvalidDataException("工程表と、現在の文書または構成が異なります。対象を確認して再取得してください。");
            if (plan.Backend != "auto" && plan.Backend != "cpu" && plan.Backend != "gpu")
                throw new InvalidDataException("計算方法は auto、cpu、gpu から選択してください。");
            CheckNumber(plan.ClearanceMm, true);
            if (plan.ThicknessMm.HasValue) CheckNumber(plan.ThicknessMm.Value, false);
            var available = new HashSet<string>(doc.Items.Select(i => i.Id), StringComparer.Ordinal);
            var ids = plan.Include.Count == 0 ? doc.Items.Select(i => i.Id).ToList() : plan.Include.ToList();
            var included = new HashSet<string>(ids, StringComparer.Ordinal);
            if (ids.Count == 0 || ids.Count != included.Count || !included.IsSubsetOf(available))
                throw new InvalidDataException("対象が空、重複、または現在の構成に存在しません。対象を再取得してください。");
            var references = doc.Items.Where(i => included.Contains(i.Id)).ToDictionary(i => i.Id, i => i.Configuration);
            if (plan.References != null && (plan.References.Count != references.Count ||
                references.Any(r => !plan.References.TryGetValue(r.Key, out var saved) || saved != r.Value)))
                throw new InvalidDataException("保存した検査対象または部品の参照構成が変わっています。対象を確認してください。");
            if (plan.QuickInterference && (ids.Count < 2 || plan.MeasureAllDistances || plan.ClearanceMm != 0 ||
                plan.ThicknessMm.HasValue || plan.Steps.Count != 0 || plan.Poses.Count != 0))
                throw new InvalidDataException("高速干渉は 2 件以上の完成位置のみを対象とします。距離、肉厚、姿勢、組立順は通常の検査で指定してください。");
            if (plan.AutoSequence)
            {
                if (ids.Count < 2 || plan.QuickInterference || plan.Steps.Count > 0 || plan.Poses.Count > 0 ||
                    plan.ThicknessMm.HasValue || plan.MeasureAllDistances)
                    throw new InvalidDataException("自動探索には 2 点以上の対象と最小すきまを指定してください。工程・姿勢・肉厚・全組の距離は別に検査します。");
                if (plan.BaseId != null && !included.Contains(plan.BaseId))
                    throw new InvalidDataException("土台に指定した部品を検査対象に含めてください。");
                if (plan.TryStartContact && plan.ClearanceMm != 0)
                    throw new InvalidDataException("最小すきまを指定した場合は、始点の接触許可を外してください。");
            }
            else if (plan.BaseId != null || plan.Diagonals || plan.TryStartContact)
                throw new InvalidDataException("土台と斜め方向の指定は自動探索で使用します。");
            var stages = new HashSet<string>(StringComparer.Ordinal);
            var moving = new HashSet<string>(StringComparer.Ordinal);
            foreach (var step in plan.Steps)
            {
                ValidateStage(step.Id, step.Moving, included, stages);
                if (!moving.Add(step.Moving)) throw new InvalidDataException("取付工程で同じ対象を複数回指定しています。 " + step.Moving);
                var length = Math.Sqrt(step.X * step.X + step.Y * step.Y + step.Z * step.Z);
                CheckNumber(length, false);
                CheckNumber(step.TravelMm, false);
                CheckNumber(step.ClearanceMm ?? plan.ClearanceMm, true);
                if (!string.IsNullOrEmpty(step.AllowStartContactWith) && (step.ClearanceMm ?? plan.ClearanceMm) > 0)
                    throw new InvalidDataException("初期接触を許す工程は、工程の要求すきまを 0 mm にしてください。 " + step.Id);
            }
            foreach (var step in plan.Steps)
            {
                string allowed = step.AllowStartContactWith;
                if (!string.IsNullOrEmpty(allowed) && (!included.Contains(allowed) || moving.Contains(allowed)))
                    throw new InvalidDataException("初期接触を許す相手は固定側か、先に取り付ける部品を指定してください。 " + step.Id);
                moving.Remove(step.Moving);
            }
            foreach (var pose in plan.Poses)
            {
                ValidateStage(pose.Id, pose.Moving, included, stages);
                foreach (double value in new[] {pose.Xmm, pose.Ymm, pose.Zmm, pose.RxDeg, pose.RyDeg, pose.RzDeg})
                    CheckNumber(Math.Abs(value), true);
            }
            if (plan.Insertion != null) InsertionPlan.Validate(plan, doc, included);
            plan.References = references;
            return ids;
        }

        private static void ValidateStage(string id, string item, HashSet<string> included, HashSet<string> stages)
        {
            if (string.IsNullOrWhiteSpace(id) || !stages.Add(id))
                throw new InvalidDataException("工程と姿勢にはそれぞれ異なる ID を指定してください。");
            if (!included.Contains(item)) throw new InvalidDataException("検査対象に含まれていない部品です。 " + item);
        }

        private static void CheckNumber(double value, bool allowZero)
        {
            if (!(value >= 0 && value <= 1e9) || (!allowZero && value == 0))
                throw new InvalidDataException("移動方向、移動量、角度、すきま、肉厚の数値を確認してください。");
        }

        internal static Plan Read(string path)
        {
            if (new FileInfo(path).Length > MaxChars)
                throw new InvalidDataException("工程表が大きすぎます。");
            return Parse(File.ReadAllText(path, Encoding.UTF8));
        }

        internal static void Write(string path, object value)
        {
            if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("保存先に .json ファイルを指定してください。");
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, Encode(value), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
