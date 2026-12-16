using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RunoutSw
{
    internal static class DisplaySurface
    {
        // Use the underlying part only if it matches the instance and no body was
        // modified by assembly features. Fall back to individual faces on any doubt.
        internal static Mesh[] ReadPart(IComponent2 component, object bodyInfo, double[] placement, NativeSolid[] solids,
                                        CancellationToken cancellation)
        {
            int n = solids.Length;
            if ((n > 1 && n < 8) || !NativeItem.NormalBodies(n, bodyInfo)) return null;
            try
            {
                var document = component.GetModelDoc2() as IModelDoc2;
                if (!(document is IPartDoc part) ||
                    document.ConfigurationManager.ActiveConfiguration.Name != component.ReferencedConfiguration ||
                    !document.IsTessellationValid()) return null;
                var originals = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
                if (originals?.Length != n || originals.Cast<IBody2>().Any(body => !body.Visible)) return null;
                if (n == 1 && (part.GetBodies2((int)swBodyType_e.swSheetBody, false) as object[])?.Length > 0)
                    return null;

                int count = part.GetTessTriangleCount();
                // Bound the work of testing every triangle against every body.
                if (count < solids.Sum(s => s.FaceCount) || (n > 1 && (long)count * n > 40_000_000)) return null;
                var raw = part.GetTessTriangles(true) as float[];
                if (!Valid(raw) || raw.Length / 9 != count) return null;
                var vertices = new double[raw.Length];
                Transform(raw, placement, vertices, 0, cancellation);
                return n == 1 ? new[] { new Mesh(vertices) } : Split(vertices, solids, cancellation);
            }
            catch (COMException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        // Facet order does not identify bodies. Keep a facet in every box that
        // could own it. Excessive duplication or incomplete coverage cancels the batch.
        private static Mesh[] Split(double[] points, NativeSolid[] solids, CancellationToken cancellation)
        {
            var pad = new Point3(1, 1, 1) * Geometry.ScreeningBandMm;
            var boxes = solids.Select(b => new Box3(b.Bounds.Min - pad, b.Bounds.Max + pad)).ToArray();
            var members = solids.Select(_ => new List<int>()).ToArray();
            int entries = 0;
            for (int i = 0; i < points.Length; i += 9)
            {
                cancellation.ThrowIfCancellationRequested();
                var tri = Box3.Face(points, i);
                int before = entries;
                for (int j = 0; j < boxes.Length; j++)
                {
                    ref readonly var box = ref boxes[j];
                    if (tri.Min.X < box.Min.X || tri.Max.X > box.Max.X ||
                        tri.Min.Y < box.Min.Y || tri.Max.Y > box.Max.Y ||
                        tri.Min.Z < box.Min.Z || tri.Max.Z > box.Max.Z) continue;
                    members[j].Add(i);
                    entries++;
                }
                if (entries == before || entries > 4 * (points.Length / 9)) return null;
            }
            var result = new Mesh[solids.Length];
            for (int i = 0; i < solids.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var offsets = members[i];
                if (offsets.Count < solids[i].FaceCount) return null;
                var body = new double[offsets.Count * 9];
                for (int j = 0; j < offsets.Count; j++) Array.Copy(points, offsets[j], body, 9 * j, 9);
                var mesh = new Mesh(body, solids[i].Exterior);
                var bounds = mesh.Root.Bounds;
                for (int axis = 0; axis < 3; axis++)
                    if (bounds.Min[axis] > solids[i].Bounds.Min[axis] + Geometry.ScreeningBandMm ||
                        bounds.Max[axis] < solids[i].Bounds.Max[axis] - Geometry.ScreeningBandMm) return null;
                result[i] = mesh;
            }
            return result;
        }

        // Temporary transformed solids do not retain the source's display facets.
        internal static Mesh Read(IBody2 source, double[] placement, int faceCount, CancellationToken cancellation)
        {
            try
            {
                var faces = source.GetFaces() as object[];
                if (faces == null || faces.Length == 0 || faces.Length != faceCount) return null;
                var triangles = new float[faces.Length][];
                int count = 0;
                for (int i = 0; i < faces.Length; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var values = ((IFace2)faces[i]).GetTessTriangles(true) as float[];
                    if (!Valid(values)) return null;
                    triangles[i] = values;
                    count = checked(count + values.Length);
                }
                var points = new double[count];
                int offset = 0;
                foreach (var values in triangles)
                {
                    Transform(values, placement, points, offset, cancellation);
                    offset += values.Length;
                }
                return new Mesh(points);
            }
            catch (COMException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static bool Valid(float[] values) => values != null && values.Length > 0 && values.Length % 9 == 0;

        private static void Transform(float[] values, double[] t, double[] points, int offset, CancellationToken cancellation)
        {
            if (t == null)
            {
                for (int i = 0; i < values.Length; i++)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    points[offset + i] = values[i] * 1000.0;
                }
                return;
            }
            for (int i = 0; i < values.Length; i += 3)
            {
                if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                double x = values[i], y = values[i + 1], z = values[i + 2];
                for (int k = 0; k < 3; k++)
                    points[offset + i + k] = 1000 * ((x * t[k] + y * t[k + 3] + z * t[k + 6]) * t[12] + t[k + 9]);
            }
        }
    }
}
