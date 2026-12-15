using System;
using System.Collections.Generic;
using System.Threading;

namespace RunoutSw
{
    internal sealed class Sweep
    {
        private readonly Step step;
        private readonly double required;
        private readonly Point3 delta;
        private bool allowStart;
        private readonly List<(Mesh moving, Mesh other)> surfaces = new List<(Mesh, Mesh)>();
        internal readonly Finding Result;

        internal Sweep(Step step, string other, double defaultClearance)
        {
            this.step = step;
            required = step.ClearanceMm ?? defaultClearance;
            var direction = new Point3(step.X, step.Y, step.Z);
            delta = direction * (step.TravelMm / Math.Sqrt(direction.Squared));
            Result = new Finding { Kind = "Sweep", Stage = step.Id, First = step.Moving, Second = other };
        }

        internal void Prepare(NativeItem moving, NativeItem other, Finding start)
        {
            if (start == null || start.Verdict == "Unknown")
            {
                Uncertain("完成位置での実体の関係が不明です。");
                return;
            }
            allowStart = step.AllowStartContactWith == other.Id && start.DistanceMm <= NativeChecks.LinearNoiseMm;
            if (start.Interference == true || start.DistanceMm + NativeChecks.LinearNoiseMm < required ||
                (start.DistanceMm <= NativeChecks.LinearNoiseMm && !allowStart))
            {
                Result.Verdict = "Fail";
                Result.AtMm = 0;
                Result.DistanceMm = start.DistanceMm;
                Result.Interference = start.Interference;
                Result.VolumeMm3 = start.VolumeMm3;
                Result.Detail = start.Interference == true ? "完成位置に重なりがあります。" :
                    required > 0 ? "完成位置のすきまが不足しています。" : "完成位置で許可されていない接触があります。";
                return;
            }
            foreach (var a in moving.Solids)
            foreach (var b in other.Solids)
            {
                var box = a.PlacedBounds;
                var span = box.Union(new Box3(box.Min + delta, box.Max + delta));
                if (NativeChecks.LowerBound(span, b.PlacedBounds) > required + NativeChecks.LinearNoiseMm) continue;
                if (allowStart && Separates(box, b.PlacedBounds)) continue;
                surfaces.Add((a.Surface(), b.Surface()));
            }
        }

        private bool Separates(Box3 moving, Box3 other)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                double speed = delta[axis] / step.TravelMm;
                if (speed > 1e-10 && moving.Min[axis] >= other.Max[axis] - NativeChecks.LinearNoiseMm) return true;
                if (speed < -1e-10 && moving.Max[axis] <= other.Min[axis] + NativeChecks.LinearNoiseMm) return true;
            }
            return false;
        }

        internal void Uncertain(string reason)
        {
            Result.Verdict = "Unknown";
            Result.Detail = reason;
        }

        internal void Evaluate(Geometry engine, CancellationToken cancellation)
        {
            if (Result.Verdict != null) return;
            double first = double.PositiveInfinity;
            bool near = false;
            foreach (var pair in surfaces)
            {
                cancellation.ThrowIfCancellationRequested();
                var hit = engine.FirstHit(pair.moving, pair.other, delta.X, delta.Y, delta.Z,
                    Math.Max(0, required - NativeChecks.LinearNoiseMm), allowStart);
                if (hit.HasValue) first = Math.Min(first, hit.Value);
                else if (double.IsInfinity(first) && !near)
                    near = engine.FirstHit(pair.moving, pair.other, delta.X, delta.Y, delta.Z,
                        required + 2*Tessellator.ToleranceMm).HasValue;
            }
            if (!double.IsInfinity(first))
            {
                Result.Verdict = "Fail";
                Result.AtMm = first;
                Result.Detail = required == 0
                    ? "完成位置から引き抜いたときに、メッシュ上で最初に接触する位置です。"
                    : $"引き抜き中にメッシュ間のすきまが {required:G7} mm を下回ります。";
            }
            else if (near)
                Uncertain("経路上の余裕が三角形分割の許容差に近く、通過を確定できません。");
            else
            {
                Result.Verdict = "Pass";
                Result.Detail = Result.Second == null ? "この工程の前に取り付けた検査対象はありません。" :
                    $"指定区間 {step.TravelMm:G7} mm を通過しました。" +
                    (surfaces.Count != 0 ? " メッシュで全区間を検査しました。" :
                        allowStart ? " 許可した始点の接触から離れます。" : " 移動範囲と相手の外形が離れています。");
            }
        }

        internal bool NeedsCalculation => Result.Verdict == null && surfaces.Count != 0;
    }
}
