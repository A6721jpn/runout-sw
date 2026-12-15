using System;
using System.Linq;

namespace RunoutSw
{
    internal static class GeometryChecks
    {
        private static int count;

        private static Mesh Box(double x, double y, double z, double width = 1)
        {
            var faces = new[] { 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4,
                                2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5 };
            return new Mesh(faces.SelectMany(i =>
                new[] { x + (i & 1) * width, y + (i >> 1 & 1), z + (i >> 2) }).ToArray());
        }

        private static void Check(string test, double? actual, double? expected)
        {
            count++;
            if (actual.HasValue != expected.HasValue ||
                (actual.HasValue && !(Math.Abs(actual.Value - expected.Value) <= 1e-7)))
                throw new InvalidOperationException(test + " expected " + expected + " got " + actual);
        }

        private static void Escape(Geometry g, Mesh part, bool diagonals)
        {
            var cage = new Mesh(new[] { Box(3,0,0), Box(-3,0,0), Box(0,3,0), Box(0,-3,0),
                Box(0,0,3), Box(0,0,-3) }.SelectMany(m => m.Triangles).ToArray());
            var bounds = new[] { ("part", part.Root.Bounds), ("base", cage.Root.Bounds) }
                .ToDictionary(p => p.Item1, p => p.Item2);
            var order = new SequenceResult();
            foreach (var test in SequenceSearch.Find(bounds, "base", 0, diagonals, order, default))
            {
                var move = test.Move;
                var d = new Point3(move.X, move.Y, move.Z);
                d = d * (move.TravelMm / Math.Sqrt(d.Squared));
                if (Math.Max(Math.Abs(d.X), Math.Max(Math.Abs(d.Y), Math.Abs(d.Z))) <= 4)
                    throw new Exception("Withdrawal ended inside the assembly envelope.");
                var hit = g.FirstHit(part, cage, d.X, d.Y, d.Z, 0);
                test.Result = new Finding { Verdict = hit.HasValue ? "Fail" : "Pass", AtMm = hit };
            }
            if (order.Complete != diagonals || order.BaseId != "base" ||
                (diagonals ? order.Steps.Single().Moving != "part" : order.Blockers.Count != 6))
                throw new Exception("Only diagonal withdrawal should escape the six stops.");
            count++;
        }

        public static void Main(string[] args)
        {
            foreach (string mode in args.Length == 0 ? new[] { "cpu", "auto" } : args)
            using (var g = new Geometry(mode))
            {
                count = 0;
                var box = Box(0, 0, 0);
                Escape(g, box, false);
                Escape(g, box, true);
                var plate = Box(5, 0, 0, 0.25);
                Check("start", g.Distance(box, plate), 4);
                Check("finish", g.Distance(box, plate, 10), 4.75);
                Check("crossing", g.Distance(box, plate, 4.1), 0);
                Check("path", g.FirstHit(box, plate, 10, 0, 0, 0), 4);
                Check("reverse", g.FirstHit(plate, box, -10, 0, 0, 0), 4);
                Check("clear", g.FirstHit(box, plate, -10, 0, 0, 0), null);
                Check("end contact", g.FirstHit(box, plate, 4, 0, 0, 0), 4);
                Check("initial contact", g.FirstHit(box, Box(1, 0, 0), -5, 0, 0, 0), 0);
                var seated = Box(-1, 0, 0);
                Check("separating", g.FirstHit(box, seated, 10, 0, 0, 0, true), null);
                Check("into material", g.FirstHit(box, seated, -10, 0, 0, 0, true), 0);
                Check("sliding", g.FirstHit(box, seated, 0, 10, 0, 0, true), 0);
                Check("no movement", g.FirstHit(box, seated, 0, 0, 0, 0, true), 0);
                Check("positive requirement", g.FirstHit(box, seated, 10, 0, 0, 0.1, true), 0);
                var both = new Mesh(seated.Triangles.Concat(plate.Triangles).ToArray());
                Check("re-contact", g.FirstHit(box, both, 10, 0, 0, 0, true), 4);
                Check("clearance", g.FirstHit(box, plate, 10, 0, 0, 0.25), 3.75);
                Check("corner", g.FirstHit(box, Box(5, 1.3, 0), 10, 0, 0, 0.5), 3.6);
                Check("grazing", g.FirstHit(box, Box(5, 1.1, 0), 10, 0, 0, 0.1), 4);
                Check("corner miss", g.FirstHit(box, Box(5, 1.4, 1.4), 10, 0, 0, 0.5), null);
                Check("diagonal", g.FirstHit(box, Box(5, 5, 0), 10, 10, 0, 0), Math.Sqrt(32));
                var a = new Mesh(new double[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 });
                var b = new Mesh(new double[] { 1, 1, 0, 2, 1, 0, 1, 2, 0 });
                Check("coplanar miss", g.FirstHit(a, b, 0, 0, 1, 0), null);
                Check("coplanar edge", g.FirstHit(a, b, 2, 2, 0, 0), Math.Sqrt(0.5));
                Check("coplanar distance", g.Distance(a, b), Math.Sqrt(0.5));
                var c = new Mesh(new double[] { 0.25, 0.25, 1, 0.25, 0.25, -1, 0.2, 0.25, 1 });
                Check("piercing", g.Distance(a, c), 0);
                var many = new Mesh(Enumerable.Repeat(a.Triangles, 72).SelectMany(x => x).ToArray());
                var other = new Mesh(Enumerable.Repeat(b.Triangles, 72).SelectMany(x => x).ToArray());
                Check("dense", g.Distance(many, other), Math.Sqrt(0.5));
                Check("dense sweep", g.FirstHit(many, other, 2, 2, 0, 0), Math.Sqrt(0.5));
                var outer = new Mesh(box.Triangles.Select(x => x * 4 - 1).ToArray());
                var cavity = new Mesh(outer.Triangles.Concat(box.Triangles.Select(x => x * 2 - 0.5)).ToArray());
                var screen = new[]
                {
                    new Geometry.SurfacePair(box, plate), new Geometry.SurfacePair(outer, box),
                    new Geometry.SurfacePair(cavity, box), new Geometry.SurfacePair(seated, box),
                    new Geometry.SurfacePair(null, plate), new Geometry.SurfacePair(plate, Box(5.1, 0, 0)),
                    new Geometry.SurfacePair(new Mesh(cavity.Triangles, outer.OuterVertex), box)
                };
                g.Screen(screen);
                if (!screen.Select(pair => pair.Candidate).SequenceEqual(new[] { false, true, false, true, true, true, true }))
                    throw new Exception("Static interference screening lost an enclosure, contact, or incomplete surface.");
                count++;
                var crossing = new Geometry.SurfacePair(a, c);
                g.Screen(new[] { crossing });
                if (!crossing.Candidate || crossing.Crossing <= screen[3].Crossing || crossing.Location.HasValue)
                    throw new Exception("A crossing should rank above contact without authorizing a local shortcut.");
                count++;
                if (mode == "gpu" && g.GpuPairs == 0) throw new Exception("GPU did no work");
                Console.WriteLine("{0} {1} checks={2} GPU pairs={3}", mode, g.Backend, count, g.GpuPairs);
            }
        }
    }
}
