using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RunoutSw
{
    internal sealed class QuickPair
    {
        internal readonly string First, Second;
        private readonly List<(NativeSolid A, NativeSolid B, Geometry.SurfacePair Test)> bodies =
            new List<(NativeSolid, NativeSolid, Geometry.SurfacePair)>();

        // A pronounced crossing is useful for scheduling, never a verdict.
        internal double Priority => bodies.Count == 0 ? 0 : bodies.Max(b => b.Test.Crossing) /
            System.Math.Sqrt(System.Math.Max(1L, Cost));

        internal long Cost => bodies.Where(b => b.Test.Candidate).Sum(b => (long)b.A.FaceCount * b.B.FaceCount);

        internal QuickPair(NativeItem first, NativeItem second, List<Geometry.SurfacePair> pending, CancellationToken cancellation)
        {
            First = first.Id;
            Second = second.Id;
            foreach (var a in first.Solids)
            foreach (var b in second.Solids)
            {
                cancellation.ThrowIfCancellationRequested();
                var boxA = a.Display == null ? a.Bounds : a.Bounds.Union(a.Display.Root.Bounds);
                var boxB = b.Display == null ? b.Bounds : b.Bounds.Union(b.Display.Root.Bounds);
                double gap = NativeChecks.LowerBound(boxA, boxB);
                if (gap > Geometry.ScreeningBandMm) continue;
                if (gap > NativeChecks.LinearNoiseMm &&
                    NativeChecks.LowerBound(a.PlacedBounds, b.PlacedBounds) > NativeChecks.LinearNoiseMm) continue;
                var test = new Geometry.SurfacePair(a.Display, b.Display);
                bodies.Add((a, b, test));
                pending.Add(test);
            }
        }

        internal Finding Confirm(NativeChecks native)
        {
            var remaining = bodies.Where(b => b.Test.Candidate).Select(b => (A: b.A.Body, B: b.B.Body)).ToList();
            bool screened = remaining.Count < bodies.Count;
            var local = bodies.FirstOrDefault(b => b.Test.Location.HasValue);
            bool localized = local.Test != null && native.OverlapsNear(local.A, local.B, local.Test.Location.Value);
            bool hit = localized || native.Interferes(remaining, false);
            return new Finding
            {
                Kind = "Static", First = First, Second = Second, LocalConfirmation = localized,
                Verdict = hit ? "Fail" : screened ? "Screened" : "Pass",
                Interference = hit ? true : screened ? (bool?)null : false,
                Detail = hit ? "SOLIDWORKS で実体の干渉を確認しました。この組の体積は「体積を測定」で確認できます。" :
                    screened ? "表示形状で候補を絞りました。微小な干渉は「検査を実行」で確認してください。" :
                    "実体の干渉はありません。距離と体積は省略しました。"
            };
        }
    }
}
