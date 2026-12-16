using System;
using System.Collections.Generic;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RunoutSw
{
    internal static class Tessellator
    {
        internal const double ToleranceMm = 0.005;

        internal static ITessellation Build(IBody2 body, bool mapFaces, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var tess = (ITessellation)body.GetTessellation(null);
            tess.MatchType = (int)swTesselationMatchType_e.swTesselationMatchFacetTopology;
            tess.NeedFaceFacetMap = mapFaces;
            tess.SurfacePlaneTolerance = ToleranceMm / 1000;
            tess.CurveChordTolerance = ToleranceMm / 1000;
            bool tessellated = tess.Tessellate();
            cancellation.ThrowIfCancellationRequested();
            if (!tessellated || tess.GetFacetCount() <= 0)
                throw new InvalidOperationException("ボディを検査用の三角形に分割できません。");
            return tess;
        }

        internal static void Corners(ITessellation tess, int facet, out int a, out int b, out int c)
        {
            var fins = tess.GetFacetFins(facet) as int[];
            if (fins == null || fins.Length != 3) throw new InvalidOperationException("三角形の辺が不足しています。");
            var first = (int[])tess.GetFinVertices(fins[0]);
            var next = (int[])tess.GetFinVertices(fins[1]);
            a = first[0];
            b = first[1];
            c = next[0] != a && next[0] != b ? next[0] : next[1];
            if (c == a || c == b || a == b) throw new InvalidOperationException("分割面の頂点が重複しています。");
        }

        internal static IEnumerable<string> Read(IBody2 body, CancellationToken cancellation, Action<Mesh> complete)
        {
            var tess = Build(body, false, cancellation);
            int count = tess.GetFacetCount();
            var points = new Point3[tess.GetVertexCount()];
            for (int i = 0; i < points.Length; i++)
            {
                if ((i & 255) == 0) yield return "分割形状の頂点を取得中";
                cancellation.ThrowIfCancellationRequested();
                points[i] = new Point3((double[])tess.GetVertexPoint(i), 0) * 1000;
            }
            var vertices = new double[checked(count * 9)];
            for (int j = 0; j < count; j++)
            {
                if ((j & 255) == 0) yield return "分割形状の面を取得中";
                cancellation.ThrowIfCancellationRequested();
                Corners(tess, j, out int a, out int b, out int c);
                Write(vertices, 9 * j, points[a]);
                Write(vertices, 9 * j + 3, points[b]);
                Write(vertices, 9 * j + 6, points[c]);
            }
            cancellation.ThrowIfCancellationRequested();
            complete(new Mesh(vertices));
        }

        private static void Write(double[] buffer, int i, Point3 point)
        {
            buffer[i] = point.X;
            buffer[i + 1] = point.Y;
            buffer[i + 2] = point.Z;
        }
    }
}
