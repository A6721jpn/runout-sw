using System;

namespace RunoutSw
{
    // Find a small region worth checking first on a dense pair of meshes.
    // These crossings only choose a location. They cannot establish interference.
    internal sealed class OverlapFocus
    {
        private int crossings;
        private double best;
        private Point3 point;

        internal double Crossing => best;
        internal Point3? Location => crossings >= 1024 && best > Geometry.ScreeningBandMm ? point : (Point3?)null;

        internal void Observe(double[] a, int i, double[] b, int j)
        {
            var origin = new Point3(a, i);
            var first = new Facet(a, i, origin);
            var second = new Facet(b, j, origin);
            CheckEdges(first, second, origin);
            CheckEdges(second, first, origin);
        }

        private void CheckEdges(in Facet edges, in Facet face, in Point3 origin)
        {
            var normal = face.Normal;
            double length = Math.Sqrt(normal.Squared);
            if (length <= TriangleQuery.Epsilon) return;
            for (int k = 0; k < 3; k++)
            {
                var start = edges[k];
                var edge = edges.Edge(k);
                double from = (start - face[0]).Dot(normal);
                double to = from + edge.Dot(normal);
                if (from * to >= 0) continue;
                var hit = start + edge * (from / (from - to));
                double margin = Math.Min(Math.Abs(from), Math.Abs(to)) / length;
                for (int m = 0; m < 3 && margin > 0; m++)
                {
                    var side = face.Edge(m);
                    margin = Math.Min(margin, side.Cross(hit - face[m]).Dot(normal) / (length * Math.Sqrt(side.Squared)));
                }
                if (!(margin > TriangleQuery.Epsilon)) continue;
                crossings++;
                if (margin <= best) continue;
                best = margin;
                point = hit + origin;
            }
        }
    }
}
