using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RunoutSw
{
    internal sealed class NativeChecks
    {
        private readonly IModelDoc2 model;
        private readonly IModeler modeler;
        private readonly IMathUtility math;
        internal const double LinearNoiseMm = 1e-7;
        internal int DistanceQueries { get; private set; }
        internal int IntersectionQueries { get; private set; }

        internal NativeChecks(ISldWorks app, IModelDoc2 model)
        {
            this.model = model;
            modeler = (IModeler)app.GetModeler();
            math = (IMathUtility)app.GetMathUtility();
        }

        internal MathTransform Transform(Pose p)
        {
            double k = Math.PI / 180;
            double cx = Math.Cos(p.RxDeg*k), cy = Math.Cos(p.RyDeg*k), cz = Math.Cos(p.RzDeg*k);
            double sx = Math.Sin(p.RxDeg*k), sy = Math.Sin(p.RyDeg*k), sz = Math.Sin(p.RzDeg*k);
            return (MathTransform)math.CreateTransform(new[]
            {
                cz*cy, sz*cy, -sy,
                cz*sy*sx-sz*cx, sz*sy*sx+cz*cx, cy*sx,
                cz*sy*cx+sz*sx, sz*sy*cx-cz*sx, cy*cx,
                p.Xmm/1000, p.Ymm/1000, p.Zmm/1000, 1.0, 0.0, 0.0, 0.0
            }) ?? throw new InvalidOperationException("指定姿勢を作成できません。");
        }

        internal static double LowerBound(Box3 a, Box3 b)
        {
            double sum = 0;
            for (int axis = 0; axis < 3; axis++)
            {
                double d = Math.Max(b.Min[axis] - a.Max[axis], a.Min[axis] - b.Max[axis]);
                if (d > 0) sum += d*d;
            }
            return Math.Sqrt(sum);
        }

        private static DispatchWrapper[] Dispatch(IEnumerable<IBody2> bodies) =>
            bodies.Distinct().Select(body => new DispatchWrapper(body)).ToArray();

        internal bool Interferes(List<(IBody2 A, IBody2 B)> pairs, bool narrowForVolume = true)
        {
            if (pairs.Count == 0) return false;
            IntersectionQueries++;
            object facesA = null, facesB = null, solids = null;
            var options = swCheckInterferenceOption_e.swBodyInterference_OptionDefault;
            if (narrowForVolume && pairs.Count > 1) options |= swCheckInterferenceOption_e.swBodyInterference_ReturnInterferingObject;
            bool hit = modeler.CheckInterference3(Dispatch(pairs.Select(p => p.A)), Dispatch(pairs.Select(p => p.B)),
                (int)options, ref facesA, ref facesB, ref solids);
            if (hit && solids is object[] returned && returned.Length >= 2)
            {
                // The returned objects are participating inputs, not the intersection solids.
                var inputs = new HashSet<object>(returned);
                var matched = pairs.Where(p => inputs.Contains(p.A) && inputs.Contains(p.B)).ToList();
                if (matched.SelectMany(p => new[] { p.A, p.B }).Distinct().Count() == inputs.Count)
                {
                    pairs.Clear();
                    pairs.AddRange(matched);
                }
            }
            return hit;
        }

        // A valid intersection with a subset proves that the full solids overlap.
        // Never use a failed or empty local probe to rule out an interference.
        internal bool OverlapsNear(NativeSolid a, NativeSolid b, Point3 point)
        {
            const double size = 0.005; // 5 mm search window, independent of the design clearance.
            if (a.FaceCount > b.FaceCount) (a, b) = (b, a);
            try
            {
                var box = modeler.CreateBodyFromBox3(new[]
                {
                    point.X / 1000, point.Y / 1000, point.Z / 1000 - size / 2, 0, 0, 1, size, size, size
                });
                var copy = a.Body.Copy() as IBody2;
                if (box == null || copy == null) return false;
                var pieces = copy.Operations2((int)swBodyOperationType_e.SWBODYINTERSECT, box, out int error) as object[];
                if (error != (int)swBodyOperationError_e.swBodyOperationNoError || pieces == null) return false;
                var clipped = pieces.Cast<IBody2>().Select(p => (A: p, B: b.Body)).ToList();
                return Interferes(clipped) && IntersectionVolume(clipped, false) > 1e-9;
            }
            catch (COMException) { return false; }
        }

        private double? IntersectionVolume(List<(IBody2 A, IBody2 B)> pairs, bool retry = true)
        {
            double volume = 0;
            foreach (var pair in pairs)
            {
                var target = (IBody2)pair.A.Copy();
                var tool = (IBody2)pair.B.Copy();
                if (target == null || tool == null) return null;
                var pieces = target.Operations2((int)swBodyOperationType_e.SWBODYINTERSECT, tool, out int error) as object[];
                if (error != (int)swBodyOperationError_e.swBodyOperationNoError)
                {
                    if (!retry) return null;
                    bool hit = modeler.CheckInterferenceBetweenTwoBodies(pair.A, pair.B, false, out _, out _, out object raw);
                    pieces = raw as object[];
                    if (!hit || pieces == null || pieces.Length == 0) return null;
                }
                if (pieces == null) continue;
                foreach (IBody2 piece in pieces)
                {
                    var mass = (double[])piece.GetMassProperties(1);
                    if (mass == null || mass.Length < 5 || !(mass[3] > 0 && mass[4] > 0) || double.IsInfinity(mass[3]))
                        return null;
                    volume += mass[3] * 1e9;
                }
            }
            return volume > 0 && !double.IsInfinity(volume) ? volume : (double?)null;
        }

        internal Finding Inspect(NativeItem first, NativeItem second, double required, string pose = null,
                                 double distanceLimit = double.PositiveInfinity, bool measureVolume = true)
        {
            double minimum = double.PositiveInfinity, unmeasured = double.PositiveInfinity;
            var overlapping = new List<(IBody2 A, IBody2 B)>();
            var candidates = new List<(IBody2 A, IBody2 B, double Bound)>();
            foreach (var a in first.Solids)
            foreach (var b in second.Solids)
            {
                double lower = LowerBound(a.PlacedBounds, b.PlacedBounds);
                if (lower <= LinearNoiseMm) overlapping.Add((a.Body, b.Body));
                if (lower > distanceLimit + LinearNoiseMm) unmeasured = Math.Min(unmeasured, lower);
                else candidates.Add((a.Body, b.Body, lower));
            }
            if (Interferes(overlapping))
            {
                double? volume;
                try { volume = measureVolume ? IntersectionVolume(overlapping) : null; }
                catch (COMException) { volume = null; }
                return Assess(first.Id, second.Id, pose, required, true, volume, 0, null);
            }
            candidates.Sort((a, b) => a.Bound.CompareTo(b.Bound));
            foreach (var candidate in candidates)
            {
                if (minimum == 0 || candidate.Bound > minimum + LinearNoiseMm) break;
                DistanceQueries++;
                double distance = 1000 * model.ClosestDistance(candidate.A, candidate.B, out _, out _);
                if (!(distance >= 0) || double.IsInfinity(distance) || distance + LinearNoiseMm < candidate.Bound)
                    throw new InvalidOperationException("最小すきまを確定できません。");
                minimum = Math.Min(minimum, distance);
            }
            if (double.IsInfinity(Math.Min(minimum, unmeasured))) throw new InvalidOperationException("測定できるソリッドがありません。");
            bool measured = minimum <= unmeasured;
            return Assess(first.Id, second.Id, pose, required, false, 0, measured ? minimum : (double?)null,
                          measured ? (double?)null : unmeasured);
        }

        internal static Finding Assess(string first, string second, string pose, double required, bool interference, double? volume,
                                       double? minimum, double? lower)
        {
            bool shortfall = minimum + LinearNoiseMm < required;
            return new Finding
            {
                Kind = pose == null ? "Static" : "Pose", Stage = pose, First = first, Second = second,
                Verdict = interference || shortfall ? "Fail" : "Pass", Interference = interference, VolumeMm3 = volume,
                DistanceMm = minimum, DistanceLowerBoundMm = lower,
                Detail = !volume.HasValue ? "干渉あり。重なった領域の体積をすべて測定できないため、合計は未確定です。" :
                    volume > 0 ? "実体が重なっています。" : shortfall ? "要求すきまを下回ります。" :
                    !minimum.HasValue ? "干渉なし。≥ は外形から求めた下限です。最短距離は「全組の距離」で測定できます。" :
                    minimum <= LinearNoiseMm ? "接触のみ。実体の重なりはありません。" : "実体間の最短距離を測定しました。"
            };
        }
    }
}
