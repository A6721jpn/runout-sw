using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RunoutSw
{
    internal sealed partial class Inspection
    {
        private IEnumerable<string> CaptureInsertion(bool background)
        {
            var options = plan.Insertion;
            var positions = InsertionPlan.Positions(options);
            var requested = new HashSet<double>(positions);
            double length = options.SweepLengthMm ?? options.LengthMm;
            var poses = options.Targets.ToDictionary(id => id, _ => new Dictionary<double, Finding>());
            var poseRows = new List<InsertionRow>();
            var sweepRows = new List<InsertionRow>();
            var regions = new List<ContactRegion>();
            items.TryGetValue(options.Moving, out var moving);

            foreach (double travel in positions.Concat(new[] { 0.0 }).Distinct().OrderBy(s => s))
            {
                cancellation.ThrowIfCancellationRequested();
                bool fullDistance = requested.Contains(travel) || length == 0 || plan.MeasureAllDistances;
                NativeItem at = null;
                string problem = "移動側の形状を取得できません。";
                if (moving != null)
                {
                    yield return $"差し込み姿勢を準備中　{travel:G7} mm";
                    try { at = InsertionContact.At(native, moving, options, travel, cancellation); }
                    catch (Exception ex) when (!(ex is OperationCanceledException)) { problem = ex.Message; }
                }
                foreach (string id in options.Targets)
                {
                    cancellation.ThrowIfCancellationRequested();
                    Finding finding = null;
                    foreach (var status in CheckInsertionPose(options.Moving, at, id, travel, problem, fullDistance,
                                                              value => finding = value))
                        yield return status;
                    poses[id].Add(travel, finding);
                    string poseStatus = InsertionContact.PoseStatus(finding, plan.ClearanceMm);
                    if (requested.Contains(travel) || travel == 0 && poseStatus == "Clearance")
                    {
                        report.Findings.Add(finding);
                        poseRows.Add(new InsertionRow
                        {
                            Target = id, Kind = "Pose", Status = poseStatus,
                            TravelMm = travel, RemainingMm = options.LengthMm - travel, GapMm = finding.DistanceMm,
                            VolumeMm3 = finding.VolumeMm3, NativeConfirmed = finding.LocalConfirmation, Detail = finding.Detail
                        });
                    }
                    yield return $"差し込み姿勢を確認中　{travel:G7} mm　{id}";
                }
            }
            report.StaticMs = elapsed.ElapsedMilliseconds - report.CaptureMs;
            long pathStarted = elapsed.ElapsedMilliseconds;
            Geometry engine = null;
            try
            {
                foreach (string id in options.Targets)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var row = new InsertionRow { Kind = "Sweep", Target = id };
                    sweepRows.Add(row);
                    var start = poses[id][0];
                    items.TryGetValue(id, out var target);
                    Sweep physical = null, clearance = null;
                    double[] direction = InsertionMath.UnitDirection(options.Direction);
                    if (length > 0 && moving != null && target != null)
                    {
                        var step = new Step
                        {
                            Id = "差し込み", Moving = options.Moving, TravelMm = length,
                            X = direction[0], Y = direction[1], Z = direction[2], ClearanceMm = 0
                        };
                        var offset = new Point3(InsertionMath.OffsetMm(options, 0), 0);
                        physical = new Sweep(step, id, 0, true, offset);
                        if (plan.ClearanceMm > 0)
                        {
                            var clearanceStep = new Step
                            {
                                Id = step.Id, Moving = step.Moving, TravelMm = step.TravelMm,
                                X = step.X, Y = step.Y, Z = step.Z, ClearanceMm = plan.ClearanceMm
                            };
                            clearance = new Sweep(clearanceStep, id, 0, true, offset);
                        }
                        foreach (var sweep in new[] { physical, clearance })
                        {
                            if (sweep == null) continue;
                            foreach (var stage in CaptureSteps(sweep.Prepare(moving, target, start, cancellation),
                                                               ex => sweep.Uncertain(ex.Message)))
                                yield return $"{stage}　{id}";
                        }
                        if (physical.NeedsCalculation || clearance?.NeedsCalculation == true)
                        {
                            void Calculate()
                            {
                                cancellation.ThrowIfCancellationRequested();
                                if (engine == null) engine = new Geometry(plan.Backend, cancellation);
                                CalculateInsertion(engine, physical, clearance);
                            }

                            if (background)
                            {
                                string message = "差し込みの連続経路を検査中　" + id;
                                PendingCalculation = Task.Run(Calculate, cancellation);
                                yield return message;
                                try { PendingCalculation.GetAwaiter().GetResult(); }
                                finally { PendingCalculation = null; }
                            }
                            else Calculate();
                        }
                        else CalculateInsertion(engine, physical, clearance);
                    }
                    foreach (string status in CompleteInsertionPair(row, start, physical, clearance, moving, target,
                                                                    length, poses[id], regions)) yield return status;
                    report.Findings.Add(new Finding
                    {
                        Kind = row.Kind, Stage = "差し込み", First = options.Moving, Second = id,
                        AtMm = row.TravelMm, DistanceMm = row.GapMm, VolumeMm3 = row.VolumeMm3,
                        Interference = row.Status == "Interference" ? true :
                            row.NativeConfirmed ? (bool?)false : null,
                        LocalConfirmation = row.NativeConfirmed, Detail = row.Detail,
                        Verdict = row.Status == "Interference" || row.Status == "Contact" || row.Status == "Clearance" ? "Fail" :
                            row.Status == "Pass" && row.Unresolved.Length == 0 ? "Pass" : "Unknown"
                    });
                    yield return "差し込み経路の結果を整理中　" + id;
                }
                if (engine != null)
                {
                    report.Backend = engine.Backend + " + SOLIDWORKS";
                    report.GpuPairs = engine.GpuPairs;
                }
            }
            finally { engine?.Dispose(); }
            report.IntersectionQueries = native.IntersectionQueries;
            report.DistanceQueries = native.DistanceQueries;
            report.SweepMs = elapsed.ElapsedMilliseconds - pathStarted;
            report.Insertion = SummarizeInsertion(sweepRows, poseRows, regions);
        }

        private IEnumerable<string> CheckInsertionPose(string moving, NativeItem at, string id, double travel, string problem,
                                                        bool fullDistance, Action<Finding> complete)
        {
            string stage = $"差し込み {travel:G7} mm";
            if (at != null && items.TryGetValue(id, out var target))
            {
                Finding finding = null;
                // An implicit sweep start only needs to rule out interference, contact and insufficient clearance.
                double distanceLimit = fullDistance ? double.PositiveInfinity : Math.Max(plan.ClearanceMm, NativeChecks.LinearNoiseMm);
                var check = native.InspectSteps(at, target, plan.ClearanceMm, value => finding = value, stage,
                                                distanceLimit: distanceLimit, retainInterference: true);
                foreach (var status in CaptureSteps(check, ex => problem = ex.Message))
                    yield return $"{status}　{travel:G7} mm　{id}";
                if (finding != null)
                {
                    finding.AtMm = travel;
                    finding.LocalConfirmation = finding.Interference.HasValue;
                    complete(finding);
                    yield break;
                }
            }
            else if (at != null) problem = "固定側の形状を取得できません。";
            complete(new Finding
            {
                Kind = "Pose", Stage = stage, First = moving, Second = id, Verdict = "Unknown", AtMm = travel, Detail = problem
            });
        }

        private void CalculateInsertion(Geometry engine, Sweep physical, Sweep clearance)
        {
            foreach (var sweep in new[] { physical, clearance })
            {
                if (sweep == null) continue;
                cancellation.ThrowIfCancellationRequested();
                try { sweep.Evaluate(engine, cancellation); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { sweep.Uncertain(ex.Message); }
            }
        }

        private IEnumerable<string> CompleteInsertionPair(InsertionRow row, Finding start, Sweep physical, Sweep clearance,
            NativeItem moving, NativeItem target, double length, Dictionary<double, Finding> poses, List<ContactRegion> regions)
        {
            var options = plan.Insertion;
            var unresolved = new List<InsertionInterval>();
            bool startClearanceShortfall = InsertionContact.PoseStatus(start, plan.ClearanceMm) == "Clearance";
            if (length < options.LengthMm)
                unresolved.Add(new InsertionInterval
                {
                    FromMm = length, ToMm = options.LengthMm, Reason = "この区間は連続経路の検査範囲外です。指定姿勢は独立した実体確認です。"
                });
            row.Status = InsertionContact.PoseStatus(start, 0);
            row.Detail = start.Detail;
            if (row.Status == "Interference" || row.Status == "Contact" || length == 0)
            {
                row.TravelMm = 0;
                row.GapMm = start.DistanceMm;
                row.VolumeMm3 = start.VolumeMm3;
                row.NativeConfirmed = start.LocalConfirmation;
                if (row.Status == "Interference")
                {
                    row.NativeInterferenceMm = 0;
                    var contact = new InsertionContact(options, native, moving, target, cancellation, poses);
                    foreach (string status in contact.ReadRegions(0, 0, 0)) yield return status;
                    row.Detail = "差し込み開始位置に実体干渉があります。" + contact.Detail;
                    AddRegions(regions, row.Target, contact);
                }
                else if (row.Status == "Contact")
                {
                    row.Detail = "差し込み開始位置で接触しています。 " + start.Detail;
                    if (start.ClosestPoint.HasValue) AddContactPoint(regions, row.Target, 0, start.ClosestPoint.Value);
                    if (length > 0) AddTangentRemainder(unresolved, 0, length);
                }
                else if (startClearanceShortfall)
                {
                    row.Status = "Clearance";
                    row.Detail = "差し込み開始位置のすきまが不足しています。";
                }
            }
            else if (physical != null)
            {
                var finding = physical.Result;
                row.Detail = finding.Detail;
                row.Status = finding.Verdict == "Pass" ? "Pass" : finding.AtMm.HasValue ? "Candidate" : "Unknown";
                double? candidate = finding.AtMm ?? physical.NearMm;
                if (candidate.HasValue) row.CandidateTravelMm = Math.Min(length, Math.Max(0, candidate.Value));
                double? probeAt = row.CandidateTravelMm;
                if (!probeAt.HasValue && length == options.LengthMm &&
                    poses.TryGetValue(length, out var seated) && seated.Interference == true)
                    probeAt = length;
                if (probeAt.HasValue)
                {
                    if (row.CandidateTravelMm.HasValue)
                    {
                        row.TravelMm = row.CandidateTravelMm;
                        string method = finding.AtMm.HasValue ? "メッシュ接触候補" : "メッシュの近接候補";
                        row.Detail = $"{method}は移動 {row.CandidateTravelMm:G7} mm です。";
                    }
                    var contact = new InsertionContact(options, native, moving, target, cancellation, poses);
                    foreach (var status in contact.Locate(probeAt.Value, length)) yield return status;
                    row.NativeClearMm = contact.ClearMm;
                    row.NativeInterferenceMm = contact.InterferenceMm;
                    row.NativeConfirmed = contact.InterferenceMm.HasValue || contact.ContactMm.HasValue;
                    if (contact.InterferenceMm.HasValue)
                    {
                        row.Status = "Interference";
                        row.TravelMm = contact.InterferenceMm;
                        row.GapMm = contact.Overlap.DistanceMm;
                        row.VolumeMm3 = contact.Overlap.VolumeMm3;
                        AddRegions(regions, row.Target, contact);
                        if (contact.InterferenceMm == options.LengthMm)
                            unresolved.Add(new InsertionInterval
                            {
                                FromMm = contact.ClearMm ?? InsertionContact.ProbeStart(probeAt.Value),
                                ToMm = length, Reason = "着座姿勢では実体干渉を確認しました。着座前に干渉が始まるかは未確定です。"
                            });
                    }
                    else if (contact.ContactMm.HasValue)
                    {
                        row.Status = "Contact";
                        row.TravelMm = contact.ContactMm;
                        row.GapMm = contact.Touch.DistanceMm;
                        row.VolumeMm3 = contact.Touch.VolumeMm3;
                        if (contact.Touch.ClosestPoint.HasValue)
                            AddContactPoint(regions, row.Target, row.TravelMm.Value, contact.Touch.ClosestPoint.Value);
                        AddTangentRemainder(unresolved, Math.Min(probeAt.Value, row.TravelMm.Value), length);
                    }
                    row.Detail += " " + contact.Detail;

                    double? earlierNear = physical.NearMm;
                    double firstReported = InsertionEventTravel(row);
                    bool withinConfirmedContact = contact.ClearMm.HasValue && contact.InterferenceMm.HasValue &&
                        contact.InterferenceMm <= earlierNear + 2 * Tessellator.ToleranceMm;
                    if (finding.AtMm.HasValue && earlierNear < firstReported && !withinConfirmedContact)
                    {
                        unresolved.Add(new InsertionInterval
                        {
                            FromMm = earlierNear.Value, ToMm = firstReported,
                            Reason = "メッシュ接触候補より手前に別のボディの近接があります。先に接触するかは未確定です。"
                        });
                    }
                }
                if (row.Status == "Unknown" || row.Status == "Candidate")
                    unresolved.Insert(0, new InsertionInterval
                    {
                        FromMm = Math.Min(length, physical.NearMm ?? 0), ToMm = length, Reason = row.Detail
                    });
                if (clearance != null && clearance.Result.Verdict != "Pass")
                {
                    row.Detail += " " + clearance.Result.Detail;
                    if (row.Status == "Pass" && !startClearanceShortfall)
                    {
                        var known = poses.Values.Where(f => f.AtMm <= length &&
                            InsertionContact.PoseStatus(f, plan.ClearanceMm) == "Clearance").OrderBy(f => f.AtMm).FirstOrDefault();
                        row.TravelMm = known?.AtMm ?? clearance.Result.AtMm ?? clearance.NearMm;
                        row.NativeConfirmed = known != null;
                        row.GapMm = known?.DistanceMm;
                        row.Status = known != null ? "Clearance" :
                            clearance.Result.AtMm.HasValue ? "Candidate" : "Unknown";
                        if (known == null)
                            unresolved.Insert(0, new InsertionInterval
                            {
                                FromMm = Math.Min(length, clearance.NearMm ?? 0), ToMm = length,
                                Reason = clearance.Result.Detail
                            });
                    }
                }
            }
            else unresolved.Insert(0, new InsertionInterval { FromMm = 0, ToMm = length, Reason = row.Detail });
            row.RemainingMm = options.LengthMm - row.TravelMm;
            row.Unresolved = unresolved.OrderBy(interval => interval.FromMm).ThenBy(interval => interval.ToMm).ToArray();
            row.UnresolvedFromMm = row.Unresolved.FirstOrDefault()?.FromMm;
            row.UnresolvedToMm = row.Unresolved.FirstOrDefault()?.ToMm;
        }

        private static void AddTangentRemainder(List<InsertionInterval> unresolved, double from, double length)
        {
            if (from < length)
                unresolved.Add(new InsertionInterval
                {
                    FromMm = from, ToMm = length,
                    Reason = "接触は確認しました。この位置以降は連続経路の干渉判定が未確定です。"
                });
        }

        private static void AddRegions(List<ContactRegion> regions, string target, InsertionContact contact)
        {
            foreach (var bounds in contact.Bounds.OrderBy(b => b.Center(0)).ThenBy(b => b.Center(1)).ThenBy(b => b.Center(2)))
                AddRegion(regions, target, bounds, "NativeIntersectionBounds", contact.RegionPoseMm, contact.ExtraMm);
        }

        private static void AddContactPoint(List<ContactRegion> regions, string target, double travel, Point3 point)
        {
            AddRegion(regions, target, new Box3(point, point), "NativeClosestPoint", travel, 0);
        }

        private static void AddRegion(List<ContactRegion> regions, string target, Box3 bounds,
                                      string method, double travel, double extra)
        {
            string id = "";
            for (int n = regions.Count + 1; n > 0; n = (n - 1) / 26) id = (char)('A' + (n - 1) % 26) + id;
            regions.Add(new ContactRegion
            {
                Id = id, Target = target, Method = method,
                CenterMm = new[] { bounds.Center(0), bounds.Center(1), bounds.Center(2) },
                MinMm = new[] { bounds.Min.X, bounds.Min.Y, bounds.Min.Z },
                MaxMm = new[] { bounds.Max.X, bounds.Max.Y, bounds.Max.Z },
                TravelMm = travel, ExtraMm = extra
            });
        }

        private InsertionResult SummarizeInsertion(List<InsertionRow> sweeps, List<InsertionRow> poses, List<ContactRegion> regions)
        {
            var options = plan.Insertion;
            var rows = sweeps.OrderBy(InsertionEventTravel).Concat(poses).ToArray();
            var first = rows.Where(row => row.TravelMm.HasValue && row.Status != "Pass" && row.Status != "Unknown")
                .OrderBy(InsertionEventTravel)
                .ThenByDescending(row => row.NativeConfirmed && row.TravelMm == InsertionEventTravel(row))
                .FirstOrDefault();
            double? firstTravel = first == null ? (double?)null : InsertionEventTravel(first);
            double? firstRemaining = options.LengthMm - firstTravel;
            var unverified = sweeps.SelectMany(row => row.Unresolved)
                .Select(interval => (interval.FromMm, interval.ToMm)).Distinct().OrderBy(interval => interval.FromMm).ToArray();
            var uncertainty = unverified.Length > 0 || rows.Any(row => row.Status == "Unknown" || row.Status == "Candidate");
            bool blocked = rows.Any(row => row.Status == "Interference" || row.Status == "Clearance" ||
                (row.Kind == "Sweep" && row.Status == "Contact"));
            bool startsBlocked = rows.Any(row => row.TravelMm == 0 &&
                (row.Status == "Interference" || row.Status == "Clearance"));
            bool stopped = rows.Any(row => row.NativeInterferenceMm > 0 && row.NativeInterferenceMm < options.LengthMm ||
                row.Kind == "Pose" && row.Status == "Interference" && row.TravelMm > 0 && row.TravelMm < options.LengthMm);
            string expectation = options.Expectation == "Pass" ? blocked ? "Fail" : uncertainty ? "Unknown" : "Pass" :
                options.Expectation == "Stop" ? startsBlocked ? "Fail" : stopped ? "Pass" : uncertainty ? "Unknown" : "Fail" : "Any";

            string summary;
            if (first != null)
            {
                bool earlierUncertainty = unverified.Any(interval => interval.FromMm < firstTravel);
                string state = firstTravel < first.TravelMm ? (earlierUncertainty ? "メッシュ候補" : "初回接触候補") :
                    first.Status == "Interference" ? "実体干渉" :
                    first.Status == "Contact" ? "実体接触" : first.Status == "Clearance" ? "すきま不足" : "経路上の候補";
                summary = $"{options.Moving} → {first.Target}。{options.LengthMm:G7} mm 中 {firstTravel:G7} mm で{state}、着座まで {firstRemaining:G7} mm。 {first.Detail}";
                if (earlierUncertainty) summary = "初回位置は未確定です。 " + summary;
                var overlapRegions = regions.Where(region => region.Target == first.Target &&
                    region.Method == "NativeIntersectionBounds").ToArray();
                if (overlapRegions.Length > 0)
                    summary += $" 移動 {overlapRegions[0].TravelMm:G7} mm で実体干渉の範囲を {overlapRegions.Length} 領域取得。";
            }
            else summary = uncertainty ? "差し込み経路に判定未確定の箇所があります。" :
                options.LengthMm == 0 ? "現在の検査姿勢で実体干渉は確認されませんでした。" :
                $"差し込みの連続経路 {options.LengthMm:G7} mm を通過しました。";
            if (unverified.Length > 0)
                summary += " 連続検査の未確定区間（移動量 mm） " +
                    string.Join("、", unverified.Take(5).Select(interval => $"{interval.FromMm:G7}〜{interval.ToMm:G7}")) +
                    (unverified.Length > 5 ? $" ほか {unverified.Length - 5} 区間。" : "。");
            if (options.Expectation != "Any")
            {
                string expected = options.Expectation == "Pass" ? "通過" : "途中で停止";
                summary += $" 期待結果（{expected}）は" +
                    (expectation == "Pass" ? "一致しました。" : expectation == "Fail" ? "一致しません。" : "未確定です。");
            }
            return new InsertionResult
            {
                Summary = summary, Rows = rows, Regions = regions.ToArray(), SceneKey = Scene.SceneKey,
                ExpectationVerdict = expectation, FirstTarget = first?.Target, FirstTravelMm = firstTravel,
                FirstRemainingMm = firstRemaining
            };
        }

        private static double InsertionEventTravel(InsertionRow row)
        {
            double travel = row.TravelMm ?? double.PositiveInfinity;
            return Math.Min(travel, row.CandidateTravelMm ?? travel);
        }
    }
}
