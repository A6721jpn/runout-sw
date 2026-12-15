using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;

namespace RunoutSw
{
    internal sealed class InspectionHost : IHost
    {
        private readonly ISldWorks app;
        private NativeScene lastRun;
        private InspectionCache cache;

        internal InspectionHost(ISldWorks app) { this.app = app; }

        public DocumentInfo ReadDocument(bool reset = false)
        {
            if (reset) Reset();
            return new NativeScene(app).Info;
        }

        internal void Reset()
        {
            cache = null;
            lastRun = null;
        }

        private Inspection Begin(NativeScene scene, Plan plan, CancellationToken token)
        {
            bool screen = plan.QuickInterference || plan.AutoSequence;
            if (!scene.SameGeometry(lastRun) || cache.QuickInterference != screen)
            {
                var next = new InspectionCache { QuickInterference = screen };
                if (screen && cache?.QuickInterference == true && scene.HasPlacementChange(lastRun))
                {
                    foreach (var item in cache.Items.Values)
                    {
                        token.ThrowIfCancellationRequested();
                        if (scene.CanRetain(lastRun, item)) next.Items.Add(item.Id, item);
                    }
                    foreach (var pair in cache.Pairs)
                        if (next.Items.ContainsKey(pair.Key.Item1) && next.Items.ContainsKey(pair.Key.Item2))
                            next.Pairs.Add(pair.Key, pair.Value);
                }
                cache = next;
            }
            lastRun = null;
            return new Inspection(app, scene, plan, token, cache);
        }

        public Plan LoadPlan(string path)
        {
            if (!string.Equals(System.IO.Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("検査条件の JSON ファイルを指定してください。");
            var plan = Plans.Read(path);
            Plans.Validate(plan, ReadDocument());
            return plan;
        }

        public void SavePlan(string path, Plan plan) => Plans.Write(path, plan);

        public void SaveReport(string path, Report report) => Plans.Write(path, report);

        public void Select(string first, string second = null)
        {
            if (lastRun == null) throw new InvalidOperationException("検査を実行してください。");
            lastRun.CheckCurrent(app, true);
            lastRun.Select(first, second);
        }

        public void MeasureOverlap(Finding finding)
        {
            if (lastRun == null || !cache.QuickInterference || finding?.Interference != true ||
                !cache.Pairs.TryGetValue((finding.First, finding.Second), out var saved) ||
                !ReferenceEquals(saved, finding))
                throw new InvalidOperationException("高速干渉を再実行し、干渉している組を選んでください。");
            lastRun.CheckCurrent(app, true);
            var timer = Stopwatch.StartNew();
            // Recheck every overlapping body box in this component pair. The display
            // filter may have omitted smaller contributions to the total volume.
            var precise = new NativeChecks(app, lastRun.Model).Inspect(cache.Items[finding.First],
                cache.Items[finding.Second], 0, distanceLimit: double.NegativeInfinity);
            lastRun.CheckCurrent(app, true);
            if (precise.Interference != true)
                throw new InvalidOperationException("再検査の結果が一致しません。文書を更新して通常検査で確認してください。");
            finding.VolumeMm3 = precise.VolumeMm3;
            finding.VolumeMeasurementMs = timer.ElapsedMilliseconds;
            finding.Detail = precise.Detail;
        }

        internal Report Run(string json)
        {
            var scene = new NativeScene(app);
            var plan = string.IsNullOrWhiteSpace(json)
                ? new Plan { Document = scene.Info.Document, Configuration = scene.Info.Configuration }
                : Plans.Parse(json);
            var job = Begin(scene, plan, CancellationToken.None);
            foreach (var message in job.Capture()) { }
            var result = job.Finish(null);
            scene.CheckCurrent(app, true);
            lastRun = scene;
            return result;
        }

        public Task<Report> RunAsync(Plan plan, IProgress<string> progress, CancellationToken cancellation,
                                     Action<Finding[]> showConfirmed)
        {
            var scene = new NativeScene(app);
            var job = Begin(scene, plan, cancellation);
            var result = new TaskCompletionSource<Report>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new System.Windows.Forms.Timer { Interval = 10 };
            var capture = job.Capture(background: true).GetEnumerator();
            Task<Report> compute = null;
            int displayed = 0;

            void Finish()
            {
                clock.Dispose();
                capture.Dispose();
            }

            void Advance(object sender, EventArgs args)
            {
                clock.Stop();
                try
                {
                    if (job.PendingCalculation?.IsCompleted == false)
                    {
                        clock.Start();
                        return;
                    }
                    cancellation.ThrowIfCancellationRequested();
                    if (compute == null)
                    {
                        scene.CheckCurrent(app);
                        var budget = Stopwatch.StartNew();
                        while (capture.MoveNext())
                        {
                            bool firstHit = displayed == 0 && job.Confirmed.Count > 0;
                            if (!firstHit && job.PendingCalculation == null && budget.ElapsedMilliseconds < 45) continue;
                            if (job.Confirmed.Count > displayed)
                            {
                                displayed = job.Confirmed.Count;
                                showConfirmed(job.Confirmed.ToArray());
                            }
                            progress?.Report(capture.Current);
                            clock.Start();
                            return;
                        }
                        scene.CheckCurrent(app);
                        compute = Task.Run(() => job.Finish(progress), cancellation);
                    }
                    if (!compute.IsCompleted)
                    {
                        clock.Interval = 40;
                        clock.Start();
                        return;
                    }
                    var report = compute.GetAwaiter().GetResult();
                    scene.CheckCurrent(app, true);
                    lastRun = scene;
                    Finish();
                    result.TrySetResult(report);
                }
                catch (OperationCanceledException) { Finish(); result.TrySetCanceled(); }
                catch (Exception error) { Finish(); result.TrySetException(error); }
            }

            clock.Tick += Advance;
            clock.Start();
            return result.Task;
        }
    }
}
