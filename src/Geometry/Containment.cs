using System;

namespace RunoutSw
{
    internal static class Containment
    {
        private static readonly Point3[] Directions =
        {
            new Point3(1, 0.37129, 0.61803),
            new Point3(-0.54321, 1, 0.21739),
            new Point3(0.29473, -0.76923, 1)
        };

        // Display facets can meet at T-junctions. Require independent rays to agree
        // before discarding a potential enclosure, regardless of facet winding.
        internal static bool? Inside(Mesh shell, Point3 point)
        {
            if (!(point.Squared < double.PositiveInfinity)) return null;
            var bounds = shell.Root.Bounds;
            double pad = shell.IncludesOtherSurfaces ? Geometry.ScreeningBandMm : TriangleQuery.Epsilon;
            for (int i = 0; i < 3; i++)
                if (point[i] < bounds.Min[i] - pad || point[i] > bounds.Max[i] + pad) return false;
            // A superset of the solid's facets is not a closed shell. Leave
            // potential enclosures to SOLIDWORKS instead of counting its crossings.
            if (shell.IncludesOtherSurfaces) return null;
            int votes = 0;
            bool? answer = null;
            foreach (var direction in Directions)
            {
                var odd = Crossings(shell, shell.Root, point, direction);
                if (!odd.HasValue) continue;
                if (answer.HasValue && answer != odd) return null;
                answer = odd;
                votes++;
            }
            return votes >= 2 ? answer : null;
        }

        private static bool Intersects(in Box3 box, in Point3 point, in Point3 direction)
        {
            double enter = 0, exit = double.PositiveInfinity;
            for (int i = 0; i < 3; i++)
                if (!TriangleQuery.Clip(box.Min[i] - point[i] - TriangleQuery.Epsilon,
                                        box.Max[i] - point[i] + TriangleQuery.Epsilon,
                                        direction[i], ref enter, ref exit)) return false;
            return true;
        }

        private static bool? Crossings(Mesh shell, Mesh.Node node, in Point3 point, in Point3 direction)
        {
            if (!Intersects(node.Bounds, point, direction)) return false;
            if (node.Left != null)
            {
                var left = Crossings(shell, node.Left, point, direction);
                if (!left.HasValue) return null;
                return left ^ Crossings(shell, node.Right, point, direction);
            }

            bool odd = false;
            for (int i = node.Begin; i < node.End; i++)
            {
                int face = shell.FaceAt(i);
                if (!Intersects(shell.BoundsOf(face), point, direction)) continue;
                var f = new Facet(shell.Triangles, 9 * face, point);
                var normal = f.Normal;
                double divisor = direction.Dot(normal);
                if (divisor * divisor <= 1e-24 * normal.Squared) return null;
                double t = f[0].Dot(normal) / divisor;
                if (t < -TriangleQuery.Epsilon) continue;

                // Signed projected areas all have the same sign for an interior hit.
                double u = direction.Dot(f[1].Cross(f[2]));
                double v = direction.Dot(f[2].Cross(f[0]));
                double w = direction.Dot(f[0].Cross(f[1]));
                double tol = 1e-13 * Math.Max(f[0].Squared, Math.Max(f[1].Squared, f[2].Squared));
                if (Math.Min(u, Math.Min(v, w)) < -tol && Math.Max(u, Math.Max(v, w)) > tol) continue;
                if (Math.Abs(u) <= tol || Math.Abs(v) <= tol || Math.Abs(w) <= tol ||
                    t <= TriangleQuery.Epsilon) return null;
                odd = !odd;
            }
            return odd;
        }
    }
}
