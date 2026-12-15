using System;

namespace RunoutSw
{
    internal readonly struct Facet
    {
        private readonly Point3 a, b, c;

        internal Facet(double[] data, int i, Point3 origin)
            : this(new Point3(data, i) - origin, new Point3(data, i + 3) - origin,
                   new Point3(data, i + 6) - origin) { }

        private Facet(Point3 a, Point3 b, Point3 c) { this.a = a; this.b = b; this.c = c; }
        internal Point3 this[int i] => i == 0 ? a : i == 1 ? b : c;
        internal Point3 Edge(int i) => i == 0 ? b - a : i == 1 ? c - b : a - c;
        internal Point3 Normal => (b - a).Cross(c - a);
        internal Facet Offset(Point3 delta) => new Facet(a + delta, b + delta, c + delta);
        internal double Low(Point3 n) => Math.Min(a.Dot(n), Math.Min(b.Dot(n), c.Dot(n)));
        internal double High(Point3 n) => Math.Max(a.Dot(n), Math.Max(b.Dot(n), c.Dot(n)));

        internal bool ContainsProjection(Point3 p, Point3 n)
        {
            double margin = -1e-14 * n.Squared;
            return (b - a).Cross(p - a).Dot(n) >= margin &&
                   (c - b).Cross(p - b).Dot(n) >= margin &&
                   (a - c).Cross(p - c).Dot(n) >= margin;
        }
    }

    internal static class TriangleQuery
    {
        internal const double Epsilon = 1e-10;
        private static double Unit(double v) => Math.Max(0, Math.Min(1, v));

        private static Point3 Edges(Point3 w, Point3 u, Point3 v)
        {
            double a = u.Squared, e = v.Squared, f = v.Dot(w);
            if (a == 0) return e == 0 ? w : w - v * Unit(f / e);
            double c = u.Dot(w);
            if (e == 0) return w + u * Unit(-c / a);
            var cross = u.Cross(v);
            double b = u.Dot(v), det = cross.Squared;
            double x = det > 0 ? Unit(v.Cross(w).Dot(cross) / det) : 0;
            double y = (b * x + f) / e;
            if (y < 0) { y = 0; x = Unit(-c / a); }
            else if (y > 1) { y = 1; x = Unit((b - c) / a); }
            return w + u * x - v * y;
        }

        private static bool Face(Point3 p, Point3 edge, in Facet face, Point3 n, double sign, ref Point3 best)
        {
            double nn = n.Squared;
            if (nn == 0) return false;
            double d = (p - face[0]).Dot(n), rate = edge.Dot(n);
            if (rate != 0)
            {
                double t = -d / rate;
                if (t >= 0 && t <= 1 && face.ContainsProjection(p + edge * t, n)) return true;
            }
            if (d * d < best.Squared * nn && face.ContainsProjection(p, n))
                best = n * (sign * d / nn);
            return false;
        }

        // Signed closest vector from B to A. Its direction is also a separating axis.
        internal static Point3 Nearest(in Facet a, in Facet b)
        {
            Point3 na = a.Normal, nb = b.Normal, best = a[0] - b[0];
            for (int i = 0; i < 3; i++)
            {
                if (Face(a[i], a.Edge(i), b, nb, 1, ref best) ||
                    Face(b[i], b.Edge(i), a, na, -1, ref best)) return default;
                for (int j = 0; j < 3; j++)
                {
                    Point3 delta = Edges(a[i] - b[j], a.Edge(i), b.Edge(j));
                    if (delta.Squared < best.Squared) best = delta;
                }
            }
            return best;
        }

        internal static bool Clip(double min, double max, double speed, ref double enter, ref double exit)
        {
            if (speed == 0) return min <= 0 && max >= 0;
            if (speed < 0)
            {
                double tmp = min;
                min = max;
                max = tmp;
            }
            enter = Math.Max(enter, min / speed);
            exit = Math.Min(exit, max / speed);
            return enter <= exit;
        }

        private static bool Project(in Facet a, in Facet b, Point3 velocity, Point3 axis, double radius,
                                    ref double enter, ref double exit, double releaseLength = 0)
        {
            double norm = Math.Sqrt(axis.Squared), speed = velocity.Dot(axis);
            double lo = b.Low(axis) - a.High(axis), hi = b.High(axis) - a.Low(axis);
            // Ignore a contact interval only when a separating axis proves its
            // unpadded exit is at the start. Parallel sliding must still block.
            if (releaseLength > 0 && Math.Abs(speed) > 1e-10 * releaseLength * norm &&
                (speed > 0 ? hi : -lo) * releaseLength <= 1e-9 * Math.Abs(speed)) return false;
            return Clip(lo - radius * norm, hi + radius * norm, speed, ref enter, ref exit);
        }

        // Intersect time intervals along both face normals, all edge products,
        // and the in-plane edge normals needed for coplanar triangles.
        internal static double Sweep(in Facet a, in Facet b, Point3 velocity, double clearance, double releaseLength)
        {
            const double miss = double.PositiveInfinity;
            double enter = 0, exit = 1, radius = clearance + Epsilon;
            Point3 na = a.Normal, nb = b.Normal;
            if (!Project(a, b, velocity, na, radius, ref enter, ref exit, releaseLength) ||
                !Project(a, b, velocity, nb, radius, ref enter, ref exit, releaseLength)) return miss;
            for (int i = 0; i < 3; i++)
            {
                if (!Project(a, b, velocity, a.Edge(i).Cross(na), radius, ref enter, ref exit, releaseLength) ||
                    !Project(a, b, velocity, b.Edge(i).Cross(nb), radius, ref enter, ref exit, releaseLength)) return miss;
                for (int j = 0; j < 3; j++)
                    if (!Project(a, b, velocity, a.Edge(i).Cross(b.Edge(j)), radius, ref enter, ref exit, releaseLength))
                        return miss;
            }
            if (clearance == 0 && na.Squared > 0 && nb.Squared > 0) return enter;

            // A rounded clearance envelope needs additional axes near corners.
            // Advance only through an interval proven separate on the current axis.
            for (int k = 0; k < 48; k++)
            {
                var delta = Nearest(a.Offset(velocity * enter), b);
                bool near = delta.Squared <= (radius + Epsilon) * (radius + Epsilon);
                if (near && delta.Squared <= (clearance + 1e-14) * (clearance + 1e-14)) return enter;
                double previous = enter;
                if (!Project(a, b, velocity, delta, clearance, ref enter, ref exit)) return near ? previous : miss;
                if (!(enter > previous)) return near ? previous : double.NaN;
            }
            return double.NaN;
        }
    }
}
