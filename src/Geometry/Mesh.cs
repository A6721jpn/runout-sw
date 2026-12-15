using System;

namespace RunoutSw
{
    internal readonly struct Point3
    {
        internal readonly double X, Y, Z;

        internal Point3(double x, double y, double z) { X = x; Y = y; Z = z; }
        internal Point3(double[] a, int i) : this(a[i], a[i + 1], a[i + 2]) { }
        internal double this[int axis] => axis == 0 ? X : axis == 1 ? Y : Z;
        internal double Squared => Dot(this);
        internal double Dot(Point3 b) => X * b.X + Y * b.Y + Z * b.Z;
        internal Point3 Cross(Point3 b) =>
            new Point3(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
        public static Point3 operator +(Point3 a, Point3 b) => new Point3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Point3 operator -(Point3 a, Point3 b) => new Point3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Point3 operator *(Point3 v, double k) => new Point3(v.X * k, v.Y * k, v.Z * k);
    }

    internal readonly struct Box3
    {
        internal readonly Point3 Min, Max;

        internal Box3(Point3 min, Point3 max) { Min = min; Max = max; }

        internal Box3 Union(Box3 b) => new Box3(
            new Point3(Math.Min(Min.X, b.Min.X), Math.Min(Min.Y, b.Min.Y), Math.Min(Min.Z, b.Min.Z)),
            new Point3(Math.Max(Max.X, b.Max.X), Math.Max(Max.Y, b.Max.Y), Math.Max(Max.Z, b.Max.Z)));

        internal double Center(int axis) => (Min[axis] + Max[axis]) * 0.5;

        internal static Box3 Face(double[] triangles, int start)
        {
            Point3 a = new Point3(triangles, start), b = new Point3(triangles, start + 3),
                   c = new Point3(triangles, start + 6);
            return new Box3(a, a).Union(new Box3(b, b)).Union(new Box3(c, c));
        }
    }

    internal sealed class Mesh
    {
        internal sealed class Node
        {
            internal readonly Box3 Bounds;
            internal readonly int Begin, End;
            internal readonly Node Left, Right;

            internal Node(Mesh mesh, int begin, int end)
            {
                Begin = begin;
                End = end;
                var ids = mesh.order;
                var boxes = mesh.boxes;
                var bounds = boxes[ids[begin]];
                for (int i = begin + 1; i < end; i++)
                    bounds = bounds.Union(boxes[ids[i]]);
                Bounds = bounds;
                if (end - begin <= 4) return;

                var extent = bounds.Max - bounds.Min;
                int axis = extent.X > extent.Y ? 0 : 1;
                if (extent.Z > extent[axis]) axis = 2;
                double center = bounds.Center(axis);
                int mid = begin;
                for (int i = begin; i < end; i++)
                {
                    int id = ids[i];
                    if (boxes[id].Center(axis) >= center) continue;
                    ids[i] = ids[mid];
                    ids[mid++] = id;
                }
                int minSide = (end - begin + 7) / 8;
                if (mid - begin < minSide || end - mid < minSide)
                    mid = begin + (end - begin) / 2;

                Left = new Node(mesh, begin, mid);
                Right = new Node(mesh, mid, end);
            }
        }

        private readonly int[] order;
        private readonly Box3[] boxes;
        private readonly Lazy<Node> tree;
        internal double[] Triangles { get; }
        internal Point3 OuterVertex { get; }
        internal bool IncludesOtherSurfaces { get; }
        internal Node Root => tree.Value;
        internal int FaceAt(int i) => order[i];
        internal Box3 BoundsOf(int face) => boxes[face];

        internal Mesh(double[] triangles, Point3? nativeExterior = null)
        {
            if (triangles == null || triangles.Length == 0 || triangles.Length % 9 != 0)
                throw new InvalidOperationException("三角形データが空か、頂点が不足しています。");
            foreach (double x in triangles)
                if (!(Math.Abs(x) <= 1e30))
                    throw new InvalidOperationException("頂点の座標が数値範囲外です。");

            Triangles = triangles;
            int outer = 0;
            for (int i = 3; i < triangles.Length; i += 3)
                if (triangles[i] < triangles[outer]) outer = i;
            // For a multi-body display, use an actual exterior point of this
            // solid. The leftmost vertex may belong to a neighbour.
            IncludesOtherSurfaces = nativeExterior.HasValue;
            OuterVertex = nativeExterior ?? new Point3(triangles, outer);
            order = new int[triangles.Length / 9];
            boxes = new Box3[order.Length];
            for (int i = 0; i < order.Length; i++)
            {
                order[i] = i;
                boxes[i] = Box3.Face(triangles, 9 * i);
            }
            tree = new Lazy<Node>(() => new Node(this, 0, order.Length));
        }
    }
}
