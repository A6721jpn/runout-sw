using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RunoutSw
{
    internal sealed class InspectionHost : IHost
    {
        private readonly ISldWorks app;
        private NativeScene lastRun;
        private InspectionCache cache;
        private Report latestInsertion;
        private string resultKey;
        private ContactPreview preview;
        private bool clearingPreview;
        private DAssemblyDocEvents_Event previewEvents;
        private System.Windows.Forms.Timer previewWatch;

        internal InspectionHost(ISldWorks app) { this.app = app; }
        internal bool IsRunning { get; private set; }

        public DocumentInfo ReadDocument(bool reset = false)
        {
            if (reset) Reset();
            return new NativeScene(app).Info;
        }

        internal void Reset()
        {
            ClearContactPreview();
            cache = null;
            lastRun = null;
            latestInsertion = null;
            resultKey = null;
        }

        private Inspection Begin(NativeScene scene, Plan plan, CancellationToken token)
        {
            bool screen = plan.QuickInterference || plan.AutoSequence;
            if (cache == null || !scene.SameGeometry(lastRun) || cache.QuickInterference != screen)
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
            latestInsertion = null;
            resultKey = null;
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

        internal Report LoadReport(string path)
        {
            const int maxChars = 32 * 1024 * 1024;
            var file = new FileInfo(path);
            if (!string.Equals(file.Extension, ".json", StringComparison.OrdinalIgnoreCase) || file.Length > maxChars)
                throw new InvalidDataException("検査結果の JSON ファイルを指定してください。");
            var serializer = new JavaScriptSerializer { MaxJsonLength = maxChars, RecursionLimit = 32 };
            var report = serializer.Deserialize<Report>(File.ReadAllText(path, Encoding.UTF8));
            if (report?.Plan == null || report.Plan.Version != 1 || report.Findings == null ||
                report.Findings.Any(f => f == null) || (report.Insertion != null &&
                (report.Plan.Insertion == null || report.Insertion.Rows?.Any(r => r == null) == true ||
                 report.Insertion.Regions?.Any(r => r == null) == true)))
                throw new InvalidDataException("検査結果の形式を確認してください。");
            return report;
        }

        private void Remember(NativeScene scene, Report report, InspectionProgress progress = null)
        {
            scene.CheckCurrent(app, true, progress?.Token ?? CancellationToken.None);
            void Publish()
            {
                latestInsertion = report.Insertion == null ? null : report;
                resultKey = latestInsertion == null ? null : Guid.NewGuid().ToString("N");
                lastRun = scene;
            }
            if (progress == null) Publish();
            else progress.Commit(Publish);
        }

        internal string InsertionSummary(Report report)
        {
            var insertion = report.Insertion;
            if (!ReferenceEquals(report, latestInsertion) || insertion == null)
                throw new InvalidOperationException("差し込み条件で検査してください。");
            return Plans.Encode(new
            {
                ResultKey = resultKey, report.Document, report.Configuration, report.MeshToleranceMm,
                insertion.Summary, insertion.ExpectationVerdict, insertion.FirstTarget, insertion.FirstTravelMm,
                insertion.FirstRemainingMm, Rows = insertion.Rows?.Length ?? 0, Regions = insertion.Regions?.Length ?? 0
            });
        }

        internal Report FindInsertionResult(string key)
        {
            if (latestInsertion == null || string.IsNullOrEmpty(key) || key != resultKey)
                throw new InvalidOperationException("表示できる検査結果が見つかりません。差し込み検査を再実行してください。");
            return latestInsertion;
        }

        private void CheckPreviewScene()
        {
            lastRun.CheckCurrent(app);
            var sceneKey = latestInsertion.Insertion.SceneKey;
            var current = new NativeScene(app);
            if (string.IsNullOrEmpty(sceneKey) || current.SceneKey != sceneKey || !lastRun.SameGeometry(current))
                throw new InvalidOperationException("現在の文書、構成、配置か形状を検査時と照合できません。解決済みの状態で再検査してください。");
        }

        internal static ContactRegion[] PreviewRegions(InsertionResult result, string target, InsertionRow row) =>
            (result.Regions ?? Array.Empty<ContactRegion>()).Where(region =>
                (target == null || region.Target == target) &&
                (row == null || (region.Target == row.Target && (row.Kind == "Sweep" || region.TravelMm == row.TravelMm))))
            .ToArray();

        internal static double? PreviewTravel(InsertionResult result, string target, InsertionRow row) => result.Rows?
            .Where(item => (target == null || item.Target == target) && (row == null || item == row) &&
                (item.Status == "Candidate" || item.Status == "Interference" || item.Status == "Contact"))
            .Min(item => item.TravelMm);

        internal string ShowContactPreview(Report report, string regionId, string target = null, InsertionRow row = null)
        {
            ClearContactPreview();
            if (report?.Insertion == null || !ReferenceEquals(report, latestInsertion) || lastRun == null)
                throw new InvalidOperationException("この結果の接触位置を表示するには、現在の文書で再検査してください。");
            CheckPreviewScene();
            var options = report.Plan.Insertion;
            var regions = report.Insertion.Regions ?? Array.Empty<ContactRegion>();
            var available = PreviewRegions(report.Insertion, target, row);
            bool singleRegion = !string.IsNullOrEmpty(regionId);
            var selected = singleRegion ? available.Where(r => r.Id == regionId).ToArray() : available;
            if (singleRegion && selected.Length != 1)
                throw new InvalidOperationException("接触領域が見つかりません。結果一覧の領域 ID を指定してください。");
            double? travel = selected.Length > 0 ? selected.Min(r => r.TravelMm) : PreviewTravel(report.Insertion, target, row);
            if (!travel.HasValue)
                throw new InvalidOperationException("選択範囲に表示できる接触候補がありません。");
            selected = selected.Where(r => r.TravelMm == travel.Value).ToArray();
            var offset = InsertionMath.OffsetMm(options, travel.Value);
            var transform = new NativeChecks(app, lastRun.Model).Transform(new Pose { Xmm = offset[0], Ymm = offset[1], Zmm = offset[2] });
            var moving = cache.Items.TryGetValue(options.Moving, out var captured) ? captured : lastRun.Capture(options.Moving);
            var pose = moving.At(transform);
            try
            {
                preview = new ContactPreview(app, lastRun, options.Moving);
                preview.Draw(pose, regions, selected);
                CheckPreviewScene();
                previewEvents = (DAssemblyDocEvents_Event)lastRun.Model;
                previewEvents.ActiveConfigChangeNotify += ClearPreviewEvent;
                previewEvents.RegenNotify += ClearPreviewEvent;
                previewEvents.DestroyNotify2 += DestroyPreviewEvent;
                previewWatch = new System.Windows.Forms.Timer { Interval = 750 };
                previewWatch.Tick += WatchPreview;
                previewWatch.Start();
            }
            catch
            {
                ClearPreviewEvent();
                throw;
            }
            string caption = selected.Length == 0 ? "接触候補の姿勢" : singleRegion ? $"接触領域 {regionId}" :
                $"最も早い確認位置の接触領域 {selected.Length}/{available.Length} 件";
            string scope = selected.Length == 0 ? row?.Target ?? target ?? "全固定側" :
                string.Join("、", selected.Select(r => r.Target).Distinct());
            return $"{caption}　{options.Moving} → {scope}　青い部品の移動 {travel.Value:G7} mm";
        }

        private void WatchPreview(object sender, EventArgs args)
        {
            try { CheckPreviewScene(); }
            catch (Exception error) when (error is InvalidOperationException || error is COMException ||
                error is InvalidComObjectException)
            {
                Trace.WriteLine(error);
                ClearPreviewEvent();
            }
        }

        private int ClearPreviewEvent()
        {
            try { ClearContactPreview(); }
            catch (InvalidOperationException error) { Trace.WriteLine(error); }
            return 0;
        }

        private int DestroyPreviewEvent(int type)
        {
            if (type != (int)swDestroyNotifyType_e.swDestroyNotifyDestroy) return ClearPreviewEvent();
            ClearPreview(true);
            return 0;
        }

        internal bool ClearContactPreview() => ClearPreview(false);

        private bool ClearPreview(bool documentClosing)
        {
            if (preview == null || clearingPreview) return false;
            clearingPreview = true;
            try
            {
                if (!preview.Clear(!documentClosing) && !documentClosing)
                    throw new InvalidOperationException("接触の一時表示を解除できませんでした。");
                preview = null;
                StopPreviewWatch();
                return true;
            }
            finally { clearingPreview = false; }
        }

        private void StopPreviewWatch()
        {
            var clock = previewWatch;
            previewWatch = null;
            clock?.Dispose();
            var events = previewEvents;
            previewEvents = null;
            if (events == null) return;
            try
            {
                events.ActiveConfigChangeNotify -= ClearPreviewEvent;
                events.RegenNotify -= ClearPreviewEvent;
                events.DestroyNotify2 -= DestroyPreviewEvent;
            }
            catch (COMException error) { Trace.WriteLine(error); }
            catch (InvalidComObjectException error) { Trace.WriteLine(error); }
        }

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

        internal Report Run(string json, bool insertionOnly = false)
        {
            IsRunning = true;
            try
            {
                ClearContactPreview();
                var scene = new NativeScene(app);
                var plan = string.IsNullOrWhiteSpace(json)
                    ? new Plan { Document = scene.Info.Document, Configuration = scene.Info.Configuration }
                    : Plans.Parse(json);
                if (insertionOnly && plan.Insertion == null)
                    throw new InvalidOperationException("差し込み条件（Insertion）を指定してください。");
                var job = Begin(scene, plan, CancellationToken.None);
                foreach (var message in job.Capture()) { }
                var result = job.Finish(null);
                Remember(scene, result);
                return result;
            }
            finally { IsRunning = false; }
        }

        internal static bool CaptureBatch(IEnumerator<string> capture, Func<Task> calculation,
                                          CancellationToken cancellation, Func<string, bool> reportProgress)
        {
            var budget = Stopwatch.StartNew();
            if (calculation()?.IsCompleted == false) return false;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                long started = budget.ElapsedMilliseconds;
                bool moved = capture.MoveNext();
                var pending = calculation();
                // MoveNext can launch a task that uses geometry owned by the iterator.
                // Leave it suspended when cancellation races with the launch.
                if (pending?.IsCompleted == false)
                {
                    if (moved && !cancellation.IsCancellationRequested) reportProgress(capture.Current);
                    return false;
                }
                cancellation.ThrowIfCancellationRequested();
                if (!moved) return true;
                if (reportProgress(capture.Current) || pending != null || budget.ElapsedMilliseconds >= 25 ||
                    budget.ElapsedMilliseconds - started >= 12) return false;
            }
        }

        public Task<Report> RunAsync(Plan plan, InspectionProgress progress, Action<DocumentInfo> validateDocument,
                                     bool refreshGeometry, Action started)
        {
            var cancellation = progress.Token;
            var result = new TaskCompletionSource<Report>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new System.Windows.Forms.Timer { Interval = 10 };
            NativeScene scene = null;
            Inspection job = null;
            IEnumerator<string> capture = null;
            Task<Report> compute = null;
            Exception failure = null;
            int displayed = 0;

            bool RestartWhileBusy()
            {
                if (job?.PendingCalculation?.IsCompleted != false && compute?.IsCompleted != false) return false;
                clock.Start();
                return true;
            }

            void Finish()
            {
                try { capture?.Dispose(); }
                catch (Exception error) { Trace.WriteLine(error); }
                finally
                {
                    clock.Dispose();
                    IsRunning = false;
                }
            }

            void Fail(Exception error)
            {
                failure = error;
                if (RestartWhileBusy()) return;
                _ = job?.PendingCalculation?.Exception;
                _ = compute?.Exception;
                Finish();
                if (cancellation.IsCancellationRequested) result.TrySetCanceled();
                else result.TrySetException(error);
            }

            void Advance(object sender, EventArgs args)
            {
                clock.Stop();
                try
                {
                    if (RestartWhileBusy()) return;
                    if (failure != null) { Fail(failure); return; }
                    cancellation.ThrowIfCancellationRequested();
                    if (job == null)
                    {
                        scene = new NativeScene(app, cancellation);
                        validateDocument(scene.Info);
                        ClearContactPreview();
                        if (refreshGeometry) Reset();
                        started();
                        job = Begin(scene, plan, cancellation);
                        capture = job.Capture(background: true).GetEnumerator();
                        clock.Start();
                        return;
                    }
                    if (compute == null)
                    {
                        scene.CheckCurrent(app, cancellation: cancellation);
                        bool complete = CaptureBatch(capture, () => job.PendingCalculation, cancellation, message =>
                        {
                            if (message != null) progress.Report(message);
                            bool firstHit = displayed == 0 && job.Confirmed.Count > 0;
                            displayed = job.Confirmed.Count;
                            return firstHit;
                        });
                        if (!complete)
                        {
                            clock.Start();
                            return;
                        }
                        scene.CheckCurrent(app, cancellation: cancellation);
                        compute = Task.Run(() => job.Finish(progress), cancellation);
                        clock.Interval = 40;
                        clock.Start();
                        return;
                    }
                    var report = compute.GetAwaiter().GetResult();
                    Remember(scene, report, progress);
                    Finish();
                    result.TrySetResult(report);
                }
                catch (Exception error) { Fail(error); }
            }

            clock.Tick += Advance;
            IsRunning = true;
            try { clock.Start(); }
            catch { Finish(); throw; }
            return result.Task;
        }
    }
}
