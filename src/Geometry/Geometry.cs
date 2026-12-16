using System;
using System.Threading;

namespace RunoutSw
{
    internal sealed partial class Geometry : IDisposable
    {
        private const int Capacity = 32768;
        private const int GpuThreshold = 4096;
        private readonly bool forceGpu;
        private readonly CancellationToken cancellation;
        private bool cpuOnly, disposed;
        private OpenClGeometry gpu;
        private double[] pairs;

        internal string Backend { get; private set; } = "CPU";
        internal long GpuPairs { get; private set; }

        internal Geometry(string mode, CancellationToken cancellation = default)
        {
            this.cancellation = cancellation;
            if (mode != "auto" && mode != "cpu" && mode != "gpu")
                throw new InvalidOperationException("計算方法を選択してください。");
            cpuOnly = mode == "cpu";
            forceGpu = mode == "gpu";
            if (forceGpu) OpenDevice();
        }

        private void OpenDevice()
        {
            gpu = new OpenClGeometry(Capacity);
            Backend = gpu.Name + " / OpenCL FP64";
        }

        internal double Distance(Mesh moving, Mesh target, double x = 0, double y = 0, double z = 0)
        {
            var search = new Search(this, moving, target, new Point3(x, y, z), null);
            return Math.Sqrt(search.Run());
        }

        internal double? FirstHit(Mesh moving, Mesh target, double dx, double dy, double dz, double clearance,
                                  bool allowInitialTouch = false, Point3 startOffset = default)
        {
            var delta = new Point3(dx, dy, dz);
            var search = new Search(this, moving, target, delta, clearance, allowInitialTouch, startOffset);
            double first = search.Run();
            return double.IsPositiveInfinity(first) ? (double?)null : first * Math.Sqrt(delta.Squared);
        }

        public void Dispose()
        {
            gpu?.Dispose();
            gpu = null;
            pairs = null;
            disposed = true;
        }

        private static double Evaluate(double[] a, int i, double[] b, int j, Point3 delta, double? clearance,
                                       double releaseLength, Point3 startOffset = default)
        {
            var origin = new Point3(b, j);
            var moving = new Facet(a, i, origin).Offset(startOffset);
            var target = new Facet(b, j, origin);
            double value = clearance.HasValue
                ? TriangleQuery.Sweep(moving, target, delta, clearance.Value, releaseLength)
                : TriangleQuery.Nearest(moving.Offset(delta), target).Squared;
            if (!(value >= 0) || (!clearance.HasValue && double.IsInfinity(value)))
                throw new InvalidOperationException("三角形間の判定が収束しませんでした。");
            return value;
        }

        private bool TryGpu(int count, Point3 delta, double? clearance, double releaseLength, out double best)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!cpuOnly && (forceGpu || count >= GpuThreshold))
            {
                try
                {
                    if (gpu == null) OpenDevice();
                    best = gpu.Run(pairs, count, delta, clearance, releaseLength);
                    GpuPairs += count;
                    return true;
                }
                catch (InvalidOperationException error) when (!forceGpu)
                {
                    gpu?.Dispose();
                    gpu = null;
                    cpuOnly = true;
                    Backend = "CPU (GPU を利用できません。 " + error.Message + ")";
                }
            }
            best = double.PositiveInfinity;
            return false;
        }

        private double Batch(int count, Point3 delta, double? clearance, double releaseLength)
        {
            if (TryGpu(count, delta, clearance, releaseLength, out double best)) return best;
            for (int i = 0; i < count && best != 0; i++)
                best = Math.Min(best, Evaluate(pairs, i * 18, pairs, i * 18 + 9, delta, clearance, releaseLength));
            return best;
        }

        private sealed class Search
        {
            private readonly Geometry engine;
            private readonly Mesh moving, target;
            private readonly Point3 delta;
            private readonly Point3 startOffset;
            private readonly double? clearance;
            private readonly double releaseLength;
            private int pending, warm, visits;
            private double best = double.PositiveInfinity;

            internal Search(Geometry engine, Mesh moving, Mesh target, Point3 delta, double? clearance,
                            bool allowInitialTouch = false, Point3 startOffset = default)
            {
                if (engine.disposed) throw new ObjectDisposedException(nameof(Geometry));
                if (moving == null || target == null || !(delta.Squared <= 1e60) || !(startOffset.Squared <= 1e60) ||
                    (clearance.HasValue && !(clearance.Value >= 0 && clearance.Value <= 1e30)))
                    throw new InvalidOperationException("形状、移動量またはすきまが不正です。");

                this.engine = engine;
                this.moving = moving;
                this.target = target;
                this.delta = delta;
                this.startOffset = startOffset;
                this.clearance = clearance;
                if (allowInitialTouch && clearance == 0 && delta.Squared > 1e-18)
                    releaseLength = Math.Sqrt(delta.Squared);
                // Early CPU hits narrow the search before allocating a GPU batch.
                warm = engine.forceGpu || engine.cpuOnly ? 0 : engine.gpu == null ? GpuThreshold : 8;
            }

            internal double Run()
            {
                var a = moving.Root;
                var b = target.Root;
                if (Bound(a.Bounds, b.Bounds) < best) Visit(a, b);
                if (pending > 0 && best > 0) Flush();
                if (!clearance.HasValue && double.IsInfinity(best))
                    throw new InvalidOperationException("最短距離を確定できませんでした。");
                return best;
            }

            private double Bound(in Box3 a, in Box3 b)
            {
                if (clearance.HasValue)
                {
                    double first = 0, last = Math.Min(1, best);
                    double r = clearance.Value + 2 * TriangleQuery.Epsilon;
                    for (int k = 0; k < 3; k++)
                        if (!TriangleQuery.Clip(b.Min[k] - a.Max[k] - startOffset[k] - r,
                                                b.Max[k] - a.Min[k] - startOffset[k] + r,
                                                delta[k], ref first, ref last))
                            return double.PositiveInfinity;
                    return first;
                }
                double total = 0;
                for (int k = 0; k < 3; k++)
                {
                    double d = Math.Max(b.Min[k] - a.Max[k] - delta[k], a.Min[k] - b.Max[k] + delta[k]);
                    if (d > 0) total += d * d;
                }
                return total;
            }

            private void Visit(Mesh.Node a, Mesh.Node b)
            {
                if ((visits++ & 1023) == 0) engine.cancellation.ThrowIfCancellationRequested();
                if (a.Left == null && b.Left == null)
                {
                    for (int i = a.Begin; i < a.End && best > 0; i++)
                    {
                        int ia = moving.FaceAt(i);
                        for (int j = b.Begin; j < b.End && best > 0; j++)
                        {
                            int ib = target.FaceAt(j);
                            if (Bound(moving.BoundsOf(ia), target.BoundsOf(ib)) < best)
                                Candidate(ia * 9, ib * 9);
                        }
                    }
                    return;
                }
                bool splitA = b.Left == null || (a.Left != null && a.End - a.Begin >= b.End - b.Begin);
                Mesh.Node a1 = splitA ? a.Left : a, a2 = splitA ? a.Right : a;
                Mesh.Node b1 = splitA ? b : b.Left, b2 = splitA ? b : b.Right;
                double l = Bound(a1.Bounds, b1.Bounds), r = Bound(a2.Bounds, b2.Bounds);
                if (l < r)
                {
                    if (l < best) Visit(a1, b1);
                    if (r < best) Visit(a2, b2);
                }
                else
                {
                    if (r < best) Visit(a2, b2);
                    if (l < best) Visit(a1, b1);
                }
            }

            private void Candidate(int i, int j)
            {
                if (engine.cpuOnly || warm > 0)
                {
                    if (warm > 0) warm--;
                    best = Math.Min(best, Evaluate(moving.Triangles, i, target.Triangles, j, delta, clearance,
                                                   releaseLength, startOffset));
                    return;
                }
                if (engine.pairs == null) engine.pairs = new double[Capacity * 18];
                Array.Copy(moving.Triangles, i, engine.pairs, pending * 18, 9);
                if (startOffset.Squared != 0)
                    for (int axis = 0; axis < 9; axis++) engine.pairs[pending * 18 + axis] += startOffset[axis % 3];
                Array.Copy(target.Triangles, j, engine.pairs, pending * 18 + 9, 9);
                pending++;
                if (pending == Capacity ||
                    (!clearance.HasValue && pending == GpuThreshold && double.IsInfinity(best))) Flush();
            }

            private void Flush()
            {
                best = Math.Min(best, engine.Batch(pending, delta, clearance, releaseLength));
                pending = 0;
            }
        }
    }
}
