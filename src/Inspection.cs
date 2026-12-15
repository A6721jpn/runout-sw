using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;

namespace RunoutSw
{
    internal sealed class InspectionCache
    {
        internal bool QuickInterference;
        internal readonly Dictionary<string, NativeItem> Items = new Dictionary<string, NativeItem>();
        internal readonly Dictionary<(string, string), Finding> Pairs = new Dictionary<(string, string), Finding>();
    }

    internal sealed class Inspection
    {
        internal readonly NativeScene Scene;
        private readonly InspectionCache cache;
        private readonly NativeChecks native;
        private readonly List<string> ids;
        private readonly Dictionary<string, NativeItem> items = new Dictionary<string, NativeItem>();
        private readonly Dictionary<(string, string), Finding> stationary = new Dictionary<(string, string), Finding>();
        private readonly List<Sweep> sweeps = new List<Sweep>();
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly Report report;
        private readonly CancellationToken cancellation;
        private readonly Plan plan;
        private readonly Dictionary<string, double> pathLimits;

        internal Inspection(ISldWorks app, NativeScene scene, Plan plan, CancellationToken token, InspectionCache cache)
        {
            Scene = scene;
            this.cache = cache;
            this.plan = plan;
            cancellation = token;
            ids = Plans.Validate(plan, scene.Info);
            pathLimits = plan.Steps.ToDictionary(s => s.Moving, s => s.ClearanceMm ?? plan.ClearanceMm);
            native = new NativeChecks(app, scene.Model);
            report = new Report
            {
                RunoutSwVersion = typeof(Inspection).Assembly.GetName().Version.ToString(),
                StartedUtc = DateTime.UtcNow.ToString("o"),
                Document = scene.Info.Document, Configuration = scene.Info.Configuration, Plan = plan,
                Suppressed = scene.Info.Suppressed, Excluded = scene.Info.Items.Select(i => i.Id).Except(ids).ToList(),
                MeshToleranceMm = plan.QuickInterference ? (double?)null : Tessellator.ToleranceMm, Backend = "SOLIDWORKS"
            };
        }

        private void Missing(string kind, string id, string partner, string stage, string message)
        {
            report.Findings.Add(new Finding
            {
                Kind = kind, First = id, Second = partner, Stage = stage, Verdict = "Unknown", Detail = message
            });
        }

        private void Pair(string a, string b, Pose pose = null, NativeItem transformed = null)
        {
            string kind = pose == null ? "Static" : "Pose";
            if (!items.ContainsKey(a) || !items.ContainsKey(b))
            {
                Missing(kind, a, b, pose?.Id, "いずれかのボディを取得できません。入力の結果を確認してください。");
                return;
            }
            try
            {
                var limit = plan.ClearanceMm > 0 ? plan.ClearanceMm : double.NegativeInfinity;
                if (plan.MeasureAllDistances || ids.Count == 2 || pose != null) limit = double.PositiveInfinity;
                else
                {
                    if (pathLimits.TryGetValue(a, out var first)) limit = Math.Max(limit, first);
                    if (pathLimits.TryGetValue(b, out var second)) limit = Math.Max(limit, second);
                }
                var key = string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
                Finding finding;
                if (pose == null && cache.Pairs.TryGetValue(key, out var prior) &&
                    (prior.DistanceMm.HasValue || prior.DistanceLowerBoundMm > limit + NativeChecks.LinearNoiseMm))
                {
                    report.ReusedPairs++;
                    finding = NativeChecks.Assess(a, b, null, plan.ClearanceMm, prior.Interference.Value, prior.VolumeMm3,
                                                  prior.DistanceMm, prior.DistanceLowerBoundMm);
                }
                else
                {
                    finding = native.Inspect(transformed ?? items[a], items[b], plan.ClearanceMm, pose?.Id, limit);
                    if (pose == null) cache.Pairs[key] = finding;
                }
                report.Findings.Add(finding);
                if (pose == null) stationary[(a, b)] = stationary[(b, a)] = finding;
            }
            catch (Exception ex) { Missing(kind, a, b, pose?.Id, ex.Message); }
        }

        internal Task PendingCalculation { get; private set; }
        internal readonly List<Finding> Confirmed = new List<Finding>();

        private void Screen(List<Geometry.SurfacePair> queries)
        {
            using (var engine = new Geometry(plan.Backend, cancellation))
            {
                engine.Screen(queries);
                report.Backend = engine.Backend + " + SOLIDWORKS";
                report.GpuPairs = engine.GpuPairs;
            }
        }

        private void RecordScreening(Finding finding, bool reused)
        {
            if (plan.AutoSequence)
            {
                if (finding.Interference == true)
                    report.Sequence.Blockers.Add(new Finding
                    {
                        Kind = "Static", First = finding.First, Second = finding.Second,
                        Stage = "全方向", Verdict = "Fail", Interference = true, AtMm = 0,
                        Detail = "完成位置で実体が重なっています。この 2 点はどの方向にも取り外せません。"
                    });
                return;
            }
            report.Findings.Add(finding);
            if (finding.Interference != true) return;
            if (!reused && Confirmed.Count == 0) report.FirstInterferenceMs = elapsed.ElapsedMilliseconds;
            Confirmed.Add(finding);
        }

        private IEnumerable<string> QuickInterference(bool background)
        {
            report.ScreeningBandMm = Geometry.ScreeningBandMm;
            var queries = new List<Geometry.SurfacePair>();
            var targets = new List<QuickPair>();
            for (int i = 0; i < ids.Count; i++)
            {
                for (int j = i + 1; j < ids.Count; j++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var a = ids[i];
                    var b = ids[j];
                    if (!items.ContainsKey(a) || !items.ContainsKey(b))
                        Missing("Static", a, b, null, "対象のボディを取得できません。入力の結果を確認してください。");
                    else if (cache.Pairs.TryGetValue((a, b), out var prior))
                    {
                        report.ReusedPairs++;
                        RecordScreening(prior, true);
                    }
                    else
                    {
                        try { targets.Add(new QuickPair(items[a], items[b], queries)); }
                        catch (Exception error) { if (!plan.AutoSequence) Missing("Static", a, b, null, error.Message); }
                    }
                }
                yield return $"高速干渉　候補を抽出中　{i+1} / {ids.Count} 点";
            }
            if (queries.Count != 0)
            {
                if (background)
                {
                    PendingCalculation = Task.Run(() => Screen(queries), cancellation);
                    yield return "高速干渉　表示形状から候補を絞っています…";
                    PendingCalculation.GetAwaiter().GetResult();
                    PendingCalculation = null;
                }
                else Screen(queries);
            }
            report.ScreeningMs = elapsed.ElapsedMilliseconds - report.CaptureMs;
            int done = 0;
            foreach (var target in targets.OrderByDescending(pair => pair.Priority).ThenBy(pair => pair.Cost))
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    var finding = target.Confirm(native);
                    cache.Pairs[(target.First, target.Second)] = finding;
                    RecordScreening(finding, false);
                }
                catch (Exception error) { if (!plan.AutoSequence) Missing("Static", target.First, target.Second, null, error.Message); }
                yield return $"高速干渉　{++done} / {targets.Count} 組　干渉 {report.Sequence?.Blockers.Count ?? Confirmed.Count} 組";
            }
            report.ScreenedPairs = report.Findings.Count(f => f.Verdict == "Screened");
        }

        private Sweep PrepareSweep(Step step, string other)
        {
            var sweep = new Sweep(step, other, plan.ClearanceMm);
            try
            {
                if (!stationary.TryGetValue((step.Moving, other), out var start) && plan.AutoSequence)
                {
                    start = native.Inspect(items[step.Moving], items[other], plan.ClearanceMm,
                        distanceLimit: plan.ClearanceMm, measureVolume: false);
                    stationary[(step.Moving, other)] = stationary[(other, step.Moving)] = start;
                }
                if (plan.TryStartContact && step.AllowStartContactWith == null &&
                    start?.Interference == false && start.DistanceMm <= NativeChecks.LinearNoiseMm)
                    step.AllowStartContactWith = other;
                if (start == null) sweep.Uncertain("完成位置の検査が完了していません。");
                else sweep.Prepare(items[step.Moving], items[other], start);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { sweep.Uncertain(ex.Message); }
            return sweep;
        }

        private IEnumerable<string> Search(bool background)
        {
            var result = report.Sequence = new SequenceResult
            {
                BaseId = plan.BaseId, NeedsRebuild = Scene.Model.Extension.NeedsRebuild2 != 0
            };
            if (items.Count != ids.Count)
            {
                result.Remaining.AddRange(ids);
                yield break;
            }
            foreach (var status in QuickInterference(background)) yield return status;
            report.StaticMs = elapsed.ElapsedMilliseconds - report.CaptureMs;
            var bounds = items.ToDictionary(p => p.Key, p => p.Value.Solids.Select(s => s.Bounds).Aggregate((a,b) => a.Union(b)));
            Geometry engine = null;
            try
            {
                foreach (var trial in SequenceSearch.Find(bounds, plan.BaseId, plan.ClearanceMm, plan.Diagonals, result, cancellation))
                {
                    var step = trial.Move;
                    var message = $"組立順を探索中　残り {ids.Count - result.Steps.Count} 点　{step.Moving}　{step.Id}";
                    var sweep = PrepareSweep(step, trial.Partner);
                    if (sweep.NeedsCalculation && engine == null) engine = new Geometry(plan.Backend, cancellation);
                    if (background && sweep.NeedsCalculation)
                    {
                        PendingCalculation = Task.Run(() => sweep.Evaluate(engine, cancellation), cancellation);
                        yield return message;
                        PendingCalculation.GetAwaiter().GetResult();
                        PendingCalculation = null;
                    }
                    else sweep.Evaluate(engine, cancellation);
                    trial.Result = sweep.Result;
                    yield return message;
                }
                report.Findings.AddRange(result.Blockers);
                report.Findings.AddRange(result.Proof);
                if (engine != null)
                {
                    if (engine.GpuPairs != 0 || report.GpuPairs == 0) report.Backend = engine.Backend + " + SOLIDWORKS";
                    report.GpuPairs += engine.GpuPairs;
                }
            }
            finally { engine?.Dispose(); }
        }

        internal IEnumerable<string> Capture(bool background = false)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string id = ids[i];
                try
                {
                    if (cache.Items.TryGetValue(id, out var item)) report.ReusedItems++;
                    else cache.Items.Add(id, item = Scene.Capture(id, cache.QuickInterference));
                    items.Add(id, item);
                }
                catch (Exception ex) { Missing("Input", id, null, null, ex.Message); }
                yield return $"形状を取得中　{i+1} / {ids.Count}　{id}";
            }
            report.CaptureMs = elapsed.ElapsedMilliseconds;
            report.Bodies = items.Values.Sum(i => i.Solids.Length);
            report.Faces = items.Values.Sum(i => i.Solids.Sum(b => b.FaceCount));
            if (plan.AutoSequence)
            {
                foreach (var status in Search(background)) yield return status;
                report.IntersectionQueries = native.IntersectionQueries;
                report.DistanceQueries = native.DistanceQueries;
                report.SweepMs = elapsed.ElapsedMilliseconds - report.CaptureMs - report.StaticMs;
                yield break;
            }
            if (plan.QuickInterference)
            {
                foreach (var status in QuickInterference(background)) yield return status;
            }
            else
            {
                int pair = 0;
                for (int i = 0; i < ids.Count; i++)
                for (int j = i+1; j < ids.Count; j++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    Pair(ids[i], ids[j]);
                    yield return $"完成位置を検査中　{++pair} / {ids.Count*(ids.Count-1)/2} 組";
                }
            }
            report.StaticMs = elapsed.ElapsedMilliseconds - report.CaptureMs;
            if (plan.ThicknessMm.HasValue)
            {
                foreach (var item in items.Values)
                {
                    cancellation.ThrowIfCancellationRequested();
                    try { report.Findings.Add(Thickness.Sample(Scene.Model, item, plan.ThicknessMm.Value)); }
                    catch (Exception ex) { Missing("Thickness", item.Id, null, null, ex.Message); }
                    yield return "肉厚を検査中　" + item.Id;
                }
            }
            foreach (var pose in plan.Poses)
            {
                cancellation.ThrowIfCancellationRequested();
                NativeItem at;
                try { at = items[pose.Moving].At(native.Transform(pose)); }
                catch (Exception ex) { Missing("Pose", pose.Moving, null, pose.Id, ex.Message); continue; }
                if (ids.Count < 2) Missing("Pose", pose.Moving, null, pose.Id, "姿勢を比較する相手を追加してください。");
                foreach (var other in ids)
                {
                    if (other == pose.Moving) continue;
                    cancellation.ThrowIfCancellationRequested();
                    Pair(pose.Moving, other, pose, at);
                    yield return "指定姿勢を検査中　" + pose.Id;
                }
            }
            report.IntersectionQueries = native.IntersectionQueries;
            report.DistanceQueries = native.DistanceQueries;
            long preparation = elapsed.ElapsedMilliseconds;
            var placed = ids.Except(pathLimits.Keys).ToList();
            foreach (var step in plan.Steps)
            {
                if (placed.Count == 0)
                {
                    var first = new Sweep(step, null, plan.ClearanceMm);
                    if (!items.ContainsKey(step.Moving)) first.Uncertain("動かす対象を取得できません。");
                    sweeps.Add(first);
                }
                foreach (var partner in placed)
                {
                    cancellation.ThrowIfCancellationRequested();
                    sweeps.Add(PrepareSweep(step, partner));
                    yield return "経路の検査を準備中　" + step.Id;
                }
                placed.Add(step.Moving);
            }
            items.Clear();
            stationary.Clear();
            report.PathPreparationMs = elapsed.ElapsedMilliseconds - preparation;
        }

        internal Report Finish(IProgress<string> progress)
        {
            cancellation.ThrowIfCancellationRequested();
            long start = elapsed.ElapsedMilliseconds;
            using (var engine = sweeps.Any(s => s.NeedsCalculation) ? new Geometry(plan.Backend, cancellation) : null)
            {
                for (int i = 0; i < sweeps.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var sweep = sweeps[i];
                    progress?.Report($"直線経路を検査中　{i+1} / {sweeps.Count}　{sweep.Result.Stage}");
                    try { sweep.Evaluate(engine, cancellation); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { sweep.Uncertain(ex.Message); }
                }
                foreach (var stage in sweeps.Select(s => s.Result).GroupBy(f => f.Stage))
                    report.Findings.AddRange(stage.OrderBy(f => f.AtMm ?? double.PositiveInfinity));
                if (engine != null)
                {
                    report.Backend = engine.Backend;
                    report.GpuPairs = engine.GpuPairs;
                }
            }
            if (report.Findings.Count == 0)
                Missing("Input", ids[0], null, null, "対象が 1 件です。相手を追加するか、肉厚の目安を入力してください。");
            report.Verdict = report.Findings.Any(f => f.Verdict == "Fail") ? "Fail" :
                report.Findings.Any(f => f.Verdict == "Unknown") ? "Unknown" :
                report.ScreenedPairs > 0 ? "Screened" : "Pass";
            report.ElapsedMs = elapsed.ElapsedMilliseconds;
            if (!plan.AutoSequence) report.SweepMs = report.ElapsedMs - start;
            return report;
        }
    }
}
