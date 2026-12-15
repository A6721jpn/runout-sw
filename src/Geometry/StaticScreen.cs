using System;
using System.Collections.Generic;

namespace RunoutSw
{
    internal sealed partial class Geometry
    {
        // A display mesh has no certified chord error. The band keeps near misses for
        // native confirmation. A negative result remains a screening result only.
        internal const double ScreeningBandMm = 0.05;

        internal sealed class SurfacePair
        {
            internal readonly Mesh A, B;
            internal bool Candidate;
            private readonly bool dense;
            private OverlapFocus focus;
            private int sampled;
            internal double Crossing => focus?.Crossing ?? 0;
            internal Point3? Location => dense ? focus?.Location : null;
            // Bound the extra work for ordering. Only dense pairs need a
            // larger sample to choose a site for local native confirmation.
            internal bool Done => Candidate && (dense ? sampled >= 4 * Capacity :
                Crossing > ScreeningBandMm || sampled >= Capacity);

            internal SurfacePair(Mesh a, Mesh b)
            {
                A = a;
                B = b;
                Candidate = a == null || b == null;
                dense = !Candidate && Math.Max(a.Triangles.Length, b.Triangles.Length) >= 9 * Capacity &&
                    Math.Min(a.Triangles.Length, b.Triangles.Length) >= 9 * GpuThreshold;
            }

            internal void Record(double squared, double[] a, int i, double[] b, int j)
            {
                sampled++;
                if (squared > ScreeningBandMm * ScreeningBandMm) return;
                Candidate = true;
                if (squared <= TriangleQuery.Epsilon * TriangleQuery.Epsilon)
                {
                    if (focus == null) focus = new OverlapFocus();
                    focus.Observe(a, i, b, j);
                }
            }
        }

        internal void Screen(IReadOnlyList<SurfacePair> candidates)
        {
            if (disposed) throw new ObjectDisposedException(nameof(Geometry));
            var batch = new ScreeningBatch(this);
            foreach (var pair in candidates)
            {
                cancellation.ThrowIfCancellationRequested();
                if (pair.Candidate) continue;
                batch.Visit(pair, pair.A.Root, pair.B.Root);
            }
            batch.Flush();
            foreach (var pair in candidates)
            {
                cancellation.ThrowIfCancellationRequested();
                if (pair.Candidate) continue;
                // Without a surface crossing, one solid may still enclose the other.
                pair.Candidate = Containment.Inside(pair.A, pair.B.OuterVertex) != false ||
                                 Containment.Inside(pair.B, pair.A.OuterVertex) != false;
            }
        }

        private sealed class ScreeningBatch
        {
            private readonly Geometry engine;
            private readonly SurfacePair[] owner = new SurfacePair[Capacity];
            private int pending, visits;

            internal ScreeningBatch(Geometry engine) { this.engine = engine; }

            private static bool Close(in Box3 a, in Box3 b) =>
                a.Max.X + ScreeningBandMm >= b.Min.X && b.Max.X + ScreeningBandMm >= a.Min.X &&
                a.Max.Y + ScreeningBandMm >= b.Min.Y && b.Max.Y + ScreeningBandMm >= a.Min.Y &&
                a.Max.Z + ScreeningBandMm >= b.Min.Z && b.Max.Z + ScreeningBandMm >= a.Min.Z;

            internal void Visit(SurfacePair pair, Mesh.Node a, Mesh.Node b)
            {
                if (pair.Done || !Close(a.Bounds, b.Bounds)) return;
                if ((visits++ & 1023) == 0) engine.cancellation.ThrowIfCancellationRequested();
                if (a.Left != null && (b.Left == null || a.End - a.Begin >= b.End - b.Begin))
                {
                    Visit(pair, a.Left, b);
                    Visit(pair, a.Right, b);
                    return;
                }
                if (b.Left != null)
                {
                    Visit(pair, a, b.Left);
                    Visit(pair, a, b.Right);
                    return;
                }

                for (int i = a.Begin; i < a.End && !pair.Done; i++)
                for (int j = b.Begin; j < b.End && !pair.Done; j++)
                {
                    int x = pair.A.FaceAt(i), y = pair.B.FaceAt(j);
                    if (!Close(pair.A.BoundsOf(x), pair.B.BoundsOf(y))) continue;
                    if (engine.cpuOnly)
                    {
                        double d = Evaluate(pair.A.Triangles, x * 9, pair.B.Triangles, y * 9, default, null, 0);
                        pair.Record(d, pair.A.Triangles, x * 9, pair.B.Triangles, y * 9);
                        continue;
                    }
                    if (engine.pairs == null) engine.pairs = new double[Capacity * 18];
                    Array.Copy(pair.A.Triangles, x * 9, engine.pairs, pending * 18, 9);
                    Array.Copy(pair.B.Triangles, y * 9, engine.pairs, pending * 18 + 9, 9);
                    owner[pending++] = pair;
                    if (pending == Capacity) Flush();
                }
            }

            internal void Flush()
            {
                if (pending == 0) return;
                bool onGpu = engine.TryGpu(pending, default, null, 0, out _);
                for (int i = 0; i < pending; i++)
                {
                    if (owner[i].Done) continue;
                    double distance = onGpu ? engine.gpu.ResultAt(i) :
                        Evaluate(engine.pairs, i * 18, engine.pairs, i * 18 + 9, default, null, 0);
                    owner[i].Record(distance, engine.pairs, i * 18, engine.pairs, i * 18 + 9);
                }
                pending = 0;
            }
        }
    }
}
