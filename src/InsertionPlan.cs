using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RunoutSw
{
    internal static class InsertionPlan
    {
        private const int MaxPositions = 1000;
        private const int MaxPosePairs = 10000;

        internal static void CheckJson(object value)
        {
            if (!(value is IDictionary<string, object> fields))
                throw new InvalidDataException("Insertion には差し込み条件を指定してください。");
            foreach (var field in fields)
            {
                var property = typeof(InsertionOptions).GetProperty(field.Key);
                if (property == null || !Matches(field.Value, property.PropertyType))
                    throw new InvalidDataException("差し込み条件の項目または値が不正です。 " + field.Key);
            }
            foreach (string name in new[] { "Moving", "Direction", "LengthMm" })
                if (!fields.TryGetValue(name, out var field) || field == null)
                    throw new InvalidDataException("差し込み条件に必要な項目がありません。 " + name);
        }

        private static bool Matches(object value, Type type)
        {
            if (value == null) return !type.IsValueType || Nullable.GetUnderlyingType(type) != null;
            if (type.IsArray)
                return value is object[] array && array.All(item => item != null && Matches(item, type.GetElementType()));
            if (type == typeof(double) || type == typeof(double?))
                return value is int || value is long || value is decimal || value is double;
            return type.IsInstanceOfType(value);
        }

        internal static void Validate(Plan plan, DocumentInfo doc, HashSet<string> included)
        {
            var options = plan.Insertion;
            if (!doc.IsAssembly || plan.AutoSequence || plan.QuickInterference ||
                plan.Steps.Count != 0 || plan.Poses.Count != 0 || plan.ThicknessMm.HasValue)
                throw new InvalidDataException("差し込みはアセンブリで指定し、通常の工程・姿勢や自動探索とは別に検査してください。");
            if (string.IsNullOrWhiteSpace(options.Moving) || !included.Contains(options.Moving))
                throw new InvalidDataException("差し込みで移動する部品を検査対象から1つ選んでください。");
            if (options.Targets == null || options.Targets.Length == 0)
                options.Targets = doc.Items.Select(i => i.Id).Where(id => id != options.Moving && included.Contains(id)).ToArray();
            if (options.Targets.Length == 0 ||
                options.Targets.Distinct(StringComparer.Ordinal).Count() != options.Targets.Length ||
                options.Targets.Any(id => id == options.Moving || !included.Contains(id)))
                throw new InvalidDataException("固定側には、移動側と異なる検査対象を重複なく指定してください。");
            InsertionMath.UnitDirection(options.Direction);
            if (!(options.LengthMm >= 0 && options.LengthMm <= 1e9))
                throw new InvalidDataException("差し込み距離を 0〜1,000,000,000 mm で指定してください。");
            if (options.Expectation != "Any" && options.Expectation != "Pass" && options.Expectation != "Stop")
                throw new InvalidDataException("期待結果は Any、Pass、Stop のいずれかを指定してください。");
            CheckTravel(options.SweepLengthMm ?? options.LengthMm, options.LengthMm);
            if ((long)Positions(options).Length * options.Targets.Length > MaxPosePairs)
                throw new InvalidDataException($"確認位置と固定側の組み合わせを {MaxPosePairs} 組以内に絞ってください。");
        }

        private static void CheckTravel(double travel, double length)
        {
            if (!(travel >= 0 && travel <= length))
                throw new InvalidDataException("確認位置と経路の検査範囲は差し込み距離の範囲内で指定してください。");
        }

        internal static double[] Positions(InsertionOptions options)
        {
            var explicitPositions = options.PositionsMm;
            bool hasRange = options.StartMm.HasValue || options.EndMm.HasValue || options.PitchMm.HasValue;
            if (explicitPositions != null && explicitPositions.Length > 0)
            {
                if (hasRange) throw new InvalidDataException("任意の確認位置と開始・終了・ピッチはどちらか一方を指定してください。");
                if (explicitPositions.Length > MaxPositions)
                    throw new InvalidDataException($"確認位置を {MaxPositions} 点以内に絞ってください。");
                foreach (double position in explicitPositions) CheckTravel(position, options.LengthMm);
                return explicitPositions.Distinct().OrderBy(p => p).ToArray();
            }
            if (!hasRange) return options.LengthMm == 0 ? new[] { 0.0 } : new[] { 0.0, options.LengthMm };
            if (!options.StartMm.HasValue || !options.EndMm.HasValue ||
                !options.PitchMm.HasValue)
                throw new InvalidDataException("等間隔の確認位置には開始・終了・ピッチを指定してください。");
            double start = options.StartMm.Value, end = options.EndMm.Value, pitch = options.PitchMm.Value;
            CheckTravel(start, options.LengthMm);
            CheckTravel(end, options.LengthMm);
            if (!(pitch > 0) || double.IsInfinity(pitch) || end < start)
                throw new InvalidDataException("開始以降の終了位置と、正のピッチを指定してください。");
            if (start == end) return new[] { end };
            double resolution = 8 * 2.2204460492503131e-16 * end;
            if (pitch < resolution || (end - start) / pitch > MaxPositions)
                throw new InvalidDataException($"ピッチを広げ、確認位置を {MaxPositions} 点以内に絞ってください。");
            var positions = new List<double> { start };
            for (int i = 1; positions.Count < MaxPositions; i++)
            {
                double p = start + i * pitch;
                if (p >= end - resolution) break;
                positions.Add(p);
            }
            if (positions.Count == MaxPositions)
                throw new InvalidDataException($"確認位置を {MaxPositions} 点以内に絞ってください。");
            positions.Add(end);
            return positions.ToArray();
        }
    }
}
