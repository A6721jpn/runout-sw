using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RunoutSw
{
    internal sealed class SequenceResult
    {
        public bool Complete { get; set; }
        public bool NeedsRebuild { get; set; }
        public string BaseId { get; set; }
        public List<Step> Steps { get; set; } = new List<Step>();
        public List<string> Remaining { get; set; } = new List<string>();
        public List<Finding> Blockers { get; set; } = new List<Finding>();
        public int Attempts { get; set; }
        public int Checks { get; set; }
        internal readonly List<Finding> Proof = new List<Finding>();
    }

    internal static class SequenceSearch
    {
        internal sealed class Trial
        {
            internal readonly Step Move;
            internal readonly string Partner;
            internal Finding Result;
            internal Trial(Step move, string partner) { Move = move; Partner = partner; }
        }

        internal static IEnumerable<Trial> Find(IReadOnlyDictionary<string, Box3> bounds, string baseId,
            double clearance, bool diagonals, SequenceResult result, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (bounds.Count < 2 || (baseId != null && !bounds.ContainsKey(baseId)))
                throw new ArgumentException("検査対象を 2 点以上選び、基準部品を対象に含めてください。");
            if (!(clearance >= 0 && clearance <= 1e9))
                throw new ArgumentException("最小すきまを確認してください。");

            var remaining = new SortedSet<string>(bounds.Keys, StringComparer.Ordinal);
            var envelope = bounds.Values.Aggregate((a, b) => a.Union(b));
            var bySize = remaining.OrderByDescending(id => Volume(bounds[id])).ToArray();
            var locked = new HashSet<string>(result.Blockers.SelectMany(f => new[] { f.First, f.Second }));
            var exits = remaining.Where(id => id != baseId && !locked.Contains(id))
                .SelectMany(id => Exits(id, bounds[id], envelope, clearance, diagonals))
                .OrderBy(step => step.TravelMm)
                .ThenBy(step => Volume(bounds[step.Moving])).ToArray();
            var blocked = new Dictionary<Step, Finding>();
            result.BaseId = baseId;
            var proofs = new Dictionary<Step, List<Finding>>();

            bool StillBlocked(Step step) => blocked.TryGetValue(step, out var witness) &&
                remaining.Contains(witness.Second) &&
                (step.AllowStartContactWith == null || remaining.Contains(step.AllowStartContactWith));

            while (remaining.Count > 1)
            {
                token.ThrowIfCancellationRequested();
                string preferred = baseId ?? bySize.First(remaining.Contains);
                Step chosen = null;
                foreach (var step in exits.OrderBy(s => s.Moving == preferred))
                {
                    token.ThrowIfCancellationRequested();
                    if (!remaining.Contains(step.Moving)) continue;
                    if (StillBlocked(step)) continue;

                    result.Attempts++;
                    blocked.Remove(step);
                    step.AllowStartContactWith = null;
                    var passed = new List<Finding>();
                    foreach (var partner in remaining.OrderBy(id => NativeChecks.LowerBound(bounds[step.Moving], bounds[id])))
                    {
                        if (partner == step.Moving) continue;
                        token.ThrowIfCancellationRequested();
                        result.Checks++;
                        var trial = new Trial(step, partner);
                        yield return trial;
                        var finding = trial.Result;
                        if (finding?.Verdict == "Pass")
                        {
                            passed.Add(finding);
                            continue;
                        }
                        blocked[step] = Blocker(step, partner, finding);
                        break;
                    }
                    if (blocked.ContainsKey(step)) continue;
                    chosen = step;
                    proofs.Add(step, passed);
                    break;
                }
                if (chosen == null)
                {
                    result.Remaining.AddRange(remaining);
                    foreach (var step in exits.Where(s => remaining.Contains(s.Moving)))
                        result.Blockers.Add(blocked[step]);
                    break;
                }
                result.Steps.Add(chosen);
                remaining.Remove(chosen.Moving);
            }

            token.ThrowIfCancellationRequested();
            result.Complete = remaining.Count == 1;
            if (result.Complete) result.BaseId = remaining.Min;
            result.Steps.Reverse();
            for (int i = 0; i < result.Steps.Count; i++)
            {
                var step = result.Steps[i];
                step.Id = $"自動 {i + 1}";
                foreach (var finding in proofs[step])
                {
                    finding.Stage = step.Id;
                    result.Proof.Add(finding);
                }
            }
        }

        private static double Volume(Box3 box)
        {
            var size = box.Max - box.Min;
            return size.X * size.Y * size.Z;
        }

        private static IEnumerable<Step> Exits(string id, Box3 part, Box3 envelope, double clearance, bool diagonals)
        {
            var components = new[] { 0, 1, -1 };
            foreach (int x in components)
            foreach (int y in components)
            foreach (int z in components)
            {
                var vector = new Point3(x, y, z);
                if (vector.Squared == 0 || (!diagonals && vector.Squared != 1)) continue;
                var direction = vector * (1 / Math.Sqrt(vector.Squared));
                double travel = double.PositiveInfinity;
                string label = "";
                for (int axis = 0; axis < 3; axis++)
                {
                    double speed = direction[axis];
                    if (speed == 0) continue;
                    label += (speed > 0 ? "+" : "-") + "XYZ"[axis];
                    double distance = speed > 0 ? envelope.Max[axis] - part.Min[axis]
                                                : part.Max[axis] - envelope.Min[axis];
                    travel = Math.Min(travel, (distance + clearance + 1) / Math.Abs(speed));
                }
                if (!(travel > 0 && travel <= 1e9))
                    throw new ArgumentException("外形から引き抜き量を決定できません。 " + id);
                yield return new Step { Id = label, Moving = id, X = x, Y = y, Z = z,
                                        TravelMm = Math.Ceiling(travel * 1000) / 1000 };
            }
        }

        private static Finding Blocker(Step step, string other, Finding finding) => new Finding
        {
            Kind = "Sweep", Stage = step.Id, First = step.Moving, Second = other,
            Verdict = finding?.Verdict == "Fail" ? "Fail" : "Unknown",
            AtMm = finding?.AtMm, DistanceMm = finding?.DistanceMm,
            Interference = finding?.Interference, VolumeMm3 = finding?.VolumeMm3,
            Detail = finding?.Detail ?? "経路の通過を確認できません。"
        };
    }
}
