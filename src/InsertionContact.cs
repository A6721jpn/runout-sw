using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RunoutSw
{
    internal sealed class InsertionContact
    {
        private readonly InsertionOptions options;
        private readonly NativeChecks native;
        private readonly NativeItem moving, target;
        private readonly CancellationToken cancellation;
        private readonly Dictionary<double, Finding> poses;
        internal double? ClearMm, InterferenceMm, ContactMm;
        internal Finding Overlap, Touch;
        internal readonly List<Box3> Bounds = new List<Box3>();
        internal string Detail;
        internal double RegionPoseMm;
        internal double ExtraMm;

        internal InsertionContact(InsertionOptions options, NativeChecks native, NativeItem moving, NativeItem target,
                                  CancellationToken cancellation, Dictionary<double, Finding> poses)
        {
            this.options = options;
            this.native = native;
            this.moving = moving;
            this.target = target;
            this.cancellation = cancellation;
            this.poses = poses;
        }

        internal static NativeItem At(NativeChecks native, NativeItem moving, InsertionOptions options, double travel,
                                      CancellationToken cancellation)
        {
            var offset = InsertionMath.OffsetMm(options, travel);
            if (offset.All(component => component == 0)) return moving;
            return moving.At(native.Transform(new Pose { Xmm = offset[0], Ymm = offset[1], Zmm = offset[2] }), cancellation);
        }

        internal static string PoseStatus(Finding finding, double required)
        {
            if (finding.Interference == true) return "Interference";
            if (finding.Interference != false) return "Unknown";
            if (!finding.DistanceMm.HasValue)
                return finding.DistanceLowerBoundMm > Math.Max(required, NativeChecks.LinearNoiseMm) ? "Pass" : "Unknown";
            if (finding.DistanceMm <= NativeChecks.LinearNoiseMm) return "Contact";
            return finding.DistanceMm + NativeChecks.LinearNoiseMm < required ? "Clearance" : "Pass";
        }

        internal static double ProbeStart(double candidate) => Math.Max(0, candidate - 2 * Tessellator.ToleranceMm);

        internal IEnumerable<string> Locate(double candidate, double sweepLength)
        {
            double tolerance = Tessellator.ToleranceMm;
            var positions = new SortedSet<double>();
            double from = ProbeStart(candidate);
            double to = Math.Min(sweepLength, candidate + 2 * tolerance);
            for (int step = -2; step <= 2; step++)
                positions.Add(Math.Max(from, Math.Min(to, candidate + step * tolerance)));
            foreach (double travel in poses.Keys.Where(s => s >= from && s <= to)) positions.Add(travel);
            string failure = null;
            foreach (double travel in positions)
            {
                yield return $"初回候補付近を実体で確認中　{target.Id}　{travel:G7} mm";
                Finding sample = null;
                foreach (string status in Probe(travel, travel == candidate, value => sample = value)) yield return status;
                if (sample.Interference == true)
                {
                    InterferenceMm = travel;
                    Overlap = sample;
                    break;
                }
                if (sample.Interference == false)
                {
                    ClearMm = travel;
                    if (sample.DistanceMm <= NativeChecks.LinearNoiseMm && !ContactMm.HasValue)
                    {
                        ContactMm = travel;
                        Touch = sample;
                    }
                }
                else failure = sample.Detail;
            }
            if (!InterferenceMm.HasValue)
            {
                Detail = ContactMm.HasValue ? "実体の距離測定で接触を確認しました。周辺の確認位置に体積のある重なりはありません。" :
                    "初回候補付近の確認位置では、実体の接触・干渉を確定できませんでした。";
                if (failure != null) Detail += " " + failure;
                yield break;
            }

            if (InterferenceMm == options.LengthMm)
            {
                double beforeSeat = ClearMm ?? from;
                for (int i = 0; i < 3 && options.LengthMm - beforeSeat > NativeChecks.LinearNoiseMm; i++)
                {
                    double travel = beforeSeat + (options.LengthMm - beforeSeat) * 0.5;
                    yield return $"着座直前を実体で確認中　{target.Id}　{travel:G7} mm";
                    Finding sample = null;
                    foreach (string status in Probe(travel, false, value => sample = value)) yield return status;
                    if (sample.Interference == true)
                    {
                        InterferenceMm = travel;
                        Overlap = sample;
                        break;
                    }
                    beforeSeat = travel;
                    if (sample.Interference == false) ClearMm = travel;
                    else failure = sample.Detail;
                }
            }

            if (ClearMm.HasValue)
                Detail = $"初回候補付近の実体確認では {ClearMm.Value:G7} mm で非干渉、{InterferenceMm.Value:G7} mm で干渉。" +
                    $" この確認区間の着座までの残りは {(options.LengthMm - InterferenceMm.Value):G7}〜{(options.LengthMm - ClearMm.Value):G7} mm です。";
            else Detail = $"初回候補付近の {InterferenceMm.Value:G7} mm で実体干渉を確認。直前の非干渉位置は未確定です。";
            if (failure != null) Detail += " 一部の確認位置で実体判定ができませんでした。 " + failure;
            foreach (string status in ReadRegions(InterferenceMm.Value, candidate, to)) yield return status;
        }

        internal IEnumerable<string> ReadRegions(double firstOverlap, double reference, double limit)
        {
            double next = Math.Min(limit, firstOverlap + Tessellator.ToleranceMm * 0.5);
            foreach (double travel in new[] { firstOverlap, next }.Distinct())
            {
                yield return $"干渉領域の姿勢を準備中　{target.Id}　{travel:G7} mm";
                cancellation.ThrowIfCancellationRequested();
                NativeItem at;
                try { at = At(native, moving, options, travel, cancellation); }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    Detail += " 領域の取得に失敗しました。 " + ex.Message;
                    continue;
                }
                yield return $"干渉領域を取得中　{target.Id}　{travel:G7} mm";
                bool complete = false;
                try
                {
                    Bounds.AddRange(native.IntersectionRegions(at, target, cancellation, out complete));
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { Detail += " 領域の取得に失敗しました。 " + ex.Message; }
                if (Bounds.Count == 0) continue;
                RegionPoseMm = travel;
                ExtraMm = Math.Max(0, travel - reference);
                if (!complete) Detail += " 一部の領域の範囲を取得できませんでした。";
                Detail += travel > firstOverlap
                    ? $" 初回の干渉確認位置から {(travel - firstOverlap):G7} mm 進めた {travel:G7} mm で取得した、接触直後の推定領域です。"
                    : " 実体が重なった確認姿勢での概略範囲です。";
                yield break;
            }
            Detail += " 実体干渉の範囲は取得できませんでした。";
        }

        private IEnumerable<string> Probe(double travel, bool measureDistance, Action<Finding> complete)
        {
            cancellation.ThrowIfCancellationRequested();
            if (poses.TryGetValue(travel, out var known) && known.Interference.HasValue)
            {
                complete(known);
                yield break;
            }
            NativeItem at;
            try { at = At(native, moving, options, travel, cancellation); }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                complete(new Finding { Detail = ex.Message });
                yield break;
            }
            var check = native.InspectSteps(at, target, 0, complete, distanceLimit: measureDistance ?
                double.PositiveInfinity : double.NegativeInfinity, measureVolume: false, retainInterference: measureDistance);
            foreach (string status in Inspection.CaptureSteps(check, ex => complete(new Finding { Detail = ex.Message })))
                yield return $"{status}　{target.Id}　{travel:G7} mm";
        }
    }
}
