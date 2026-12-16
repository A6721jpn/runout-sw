using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RunoutSw
{
    internal static class Thickness
    {
        private sealed class Ray
        {
            internal int Face;
            internal Point3 Origin, Direction;
            internal readonly List<Hit> Hits = new List<Hit>();
        }

        private struct Hit
        {
            internal swRayPtsResults_e Code;
            internal Point3 Point, Normal;
        }

        internal static Finding Sample(IModelDoc2 model, NativeItem item, double limit, CancellationToken cancellation)
        {
            double min = double.PositiveInfinity;
            Point3 at = default;
            int faces = 0, measured = 0, count = 0;
            foreach (var solid in item.Solids)
            {
                cancellation.ThrowIfCancellationRequested();
                var body = solid.Body;
                var tess = Tessellator.Build(body, true, cancellation);
                var probes = new List<Ray>();
                foreach (IFace2 face in (object[])body.GetFaces())
                {
                    cancellation.ThrowIfCancellationRequested();
                    int index = faces++;
                    var facets = (int[])tess.GetFaceFacets(face);
                    if (facets == null) continue;
                    int samples = Math.Min(facets.Length, 3);
                    for (int s = 0; s < samples; s++)
                    {
                        int facet = facets[(2*s + 1) * facets.Length / (2*samples)];
                        var ray = CreateRay(tess, facet, face, index);
                        if (ray != null) probes.Add(ray);
                    }
                }
                var observed = new HashSet<int>();
                for (int start = 0; start < probes.Count; start += 512)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var batch = probes.GetRange(start, Math.Min(512, probes.Count - start));
                    Cast(model, body, batch);
                    cancellation.ThrowIfCancellationRequested();
                    foreach (var ray in batch)
                    {
                        double? mm = Wall(ray);
                        if (!mm.HasValue) continue;
                        count++;
                        observed.Add(ray.Face);
                        if (mm.Value < min) { min = mm.Value; at = ray.Origin * 1000; }
                    }
                }
                measured += observed.Count;
            }
            bool valid = count > 0;
            string where = valid ? $" 最小の測定点 ({at.X:F3}, {at.Y:F3}, {at.Z:F3}) mm。" : "";
            return new Finding
            {
                Kind = "Thickness", First = item.Id,
                DistanceMm = valid ? min : (double?)null,
                Verdict = min + NativeChecks.LinearNoiseMm < limit ? "Fail" : !valid || measured < faces ? "Unknown" : "Pass",
                Detail = $"法線方向の抜き取り測定。{faces} 面中 {measured} 面、{count} 点を測定。目安 {limit:G6} mm。{where} 全域の最小値は保証しません。"
            };
        }

        private static Ray CreateRay(ITessellation tess, int facet, IFace2 face, int index)
        {
            Tessellator.Corners(tess, facet, out int a, out int b, out int c);
            var seed = (new Point3((double[])tess.GetVertexPoint(a), 0) +
                        new Point3((double[])tess.GetVertexPoint(b), 0) +
                        new Point3((double[])tess.GetVertexPoint(c), 0)) * (1.0/3);
            var hit = (double[])face.GetClosestPointOn(seed.X, seed.Y, seed.Z);
            if (hit == null || hit.Length < 5) return null;
            var surface = (ISurface)face.GetSurface();
            var result = (double[])surface.Evaluate(hit[3], hit[4], 0, 0);
            if (result == null || result.Length < 6) return null;
            var n = new Point3(result, result.Length - 3);
            if (!(n.Squared > 0)) return null;
            var inward = n * ((face.FaceInSurfaceSense() ? 1 : -1) / Math.Sqrt(n.Squared));
            return new Ray { Face = index, Origin = new Point3(hit, 0), Direction = inward };
        }

        private static void Cast(IModelDoc2 model, IBody2 body, List<Ray> rays)
        {
            var starts = new double[3*rays.Count];
            var dirs = new double[starts.Length];
            for (int i = 0; i < rays.Count; i++)
            for (int k = 0; k < 3; k++)
            {
                dirs[3*i+k] = rays[i].Direction[k];
                starts[3*i+k] = rays[i].Origin[k] - 1e-5 * dirs[3*i+k];
            }
            const int options = (int)(swRayPtsOpts_e.swRayPtsOptsNORMALS | swRayPtsOpts_e.swRayPtsOptsENTRY_EXIT);
            int n = model.Extension.RayIntersections(new[] { new DispatchWrapper(body) }, starts, dirs, options, 1e-8, 0, true);
            if (n == 0) return;
            var hits = (double[])model.GetRayIntersectionsPoints();
            if (hits == null || hits.Length != 9*n || hits.Any(x => double.IsNaN(x) || double.IsInfinity(x)))
                throw new InvalidOperationException("肉厚の測定点を取得できません。");
            for (int j = 0; j < hits.Length; j += 9)
            {
                if (hits[j] != 0) throw new InvalidOperationException("異なるボディの測定点を検出しました。");
                rays[(int)hits[j+1]].Hits.Add(new Hit
                {
                    Code = (swRayPtsResults_e)(int)hits[j+2],
                    Point = new Point3(hits, j+3), Normal = new Point3(hits, j+6)
                });
            }
        }

        private static double? Wall(Ray ray)
        {
            if (ray.Hits.Count < 2) return null;
            var hits = ray.Hits.OrderBy(x => (x.Point - ray.Origin).Dot(ray.Direction)).Take(2).ToArray();
            var enter = hits[0];
            var exit = hits[1];
            if (enter.Code != (swRayPtsResults_e.swRayPtsResultsFACE | swRayPtsResults_e.swRayPtsResultsENTER) ||
                exit.Code != (swRayPtsResults_e.swRayPtsResultsFACE | swRayPtsResults_e.swRayPtsResultsEXIT) ||
                (enter.Point - ray.Origin).Squared > 1e-16 || exit.Normal.Dot(ray.Direction) < 0.5) return null;
            double mm = 1000 * Math.Sqrt((exit.Point - enter.Point).Squared);
            return mm > 0 ? mm : (double?)null;
        }
    }
}
