using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RunoutSw
{
    internal interface IHost
    {
        DocumentInfo ReadDocument(bool reset = false);
        void Select(string first, string second = null);
        void MeasureOverlap(Finding finding);
        Task<Report> RunAsync(Plan plan, InspectionProgress progress, Action<DocumentInfo> validateDocument,
                              bool refreshGeometry, Action started);
        Plan LoadPlan(string path);
        void SavePlan(string path, Plan plan);
        void SaveReport(string path, Report report);
    }

    internal sealed class DocumentInfo
    {
        public string Document { get; set; }
        public string Configuration { get; set; }
        public bool IsAssembly { get; set; }
        public List<ItemInfo> Items { get; set; } = new List<ItemInfo>();
        public List<string> Suppressed { get; set; } = new List<string>();
    }

    internal sealed class ItemInfo
    {
        public string Id { get; set; }
        public string Configuration { get; set; }
        public bool Selected { get; set; }
        public string Problem { get; set; }
    }

    internal sealed class Plan
    {
        public int Version { get; set; } = 1;
        public string Document { get; set; }
        public string Configuration { get; set; }
        public string Backend { get; set; } = "auto";
        public bool QuickInterference { get; set; }
        public bool AutoSequence { get; set; }
        public string BaseId { get; set; }
        public bool Diagonals { get; set; }
        public bool TryStartContact { get; set; }
        public bool MeasureAllDistances { get; set; }
        public double ClearanceMm { get; set; }
        public double? ThicknessMm { get; set; }
        public List<string> Include { get; set; } = new List<string>();
        public Dictionary<string, string> References { get; set; }
        public List<Step> Steps { get; set; } = new List<Step>();
        public List<Pose> Poses { get; set; } = new List<Pose>();
        public InsertionOptions Insertion { get; set; }
    }

    public sealed class InsertionOptions
    {
        public string Moving { get; set; }
        public string[] Targets { get; set; }
        public double[] Direction { get; set; }
        public bool FromSeated { get; set; }
        public double LengthMm { get; set; }
        public double[] PositionsMm { get; set; }
        public double? StartMm { get; set; }
        public double? EndMm { get; set; }
        public double? PitchMm { get; set; }
        public double? SweepLengthMm { get; set; }
        public string Expectation { get; set; } = "Any";
    }

    public static class InsertionMath
    {
        public static double[] OffsetMm(InsertionOptions options, double travelMm)
        {
            var direction = UnitDirection(options.Direction);
            double distance = options.FromSeated ? travelMm - options.LengthMm : travelMm;
            return new[] { direction[0] * distance, direction[1] * distance, direction[2] * distance };
        }

        internal static double[] UnitDirection(double[] direction)
        {
            if (direction == null || direction.Length != 3)
                throw new ArgumentException("差し込み方向は3成分で指定してください。");
            double scale = Math.Max(Math.Abs(direction[0]), Math.Max(Math.Abs(direction[1]), Math.Abs(direction[2])));
            if (!(scale > 0) || double.IsInfinity(scale))
                throw new ArgumentException("差し込み方向には有限のゼロでないベクトルを指定してください。");
            double x = direction[0] / scale, y = direction[1] / scale, z = direction[2] / scale;
            double length = Math.Sqrt(x * x + y * y + z * z);
            return new[] { x / length, y / length, z / length };
        }
    }

    public sealed class InsertionResult
    {
        public string Summary { get; set; }
        public string SceneKey { get; set; }
        public InsertionRow[] Rows { get; set; }
        public ContactRegion[] Regions { get; set; }
        public string ExpectationVerdict { get; set; }
        public string FirstTarget { get; set; }
        public double? FirstTravelMm { get; set; }
        public double? FirstRemainingMm { get; set; }
    }

    public sealed class InsertionRow
    {
        public string Target { get; set; }
        public string Kind { get; set; }
        public string Status { get; set; }
        public string Detail { get; set; }
        public double? TravelMm { get; set; }
        public double? RemainingMm { get; set; }
        public double? GapMm { get; set; }
        public double? VolumeMm3 { get; set; }
        public bool NativeConfirmed { get; set; }
        public double? NativeClearMm { get; set; }
        public double? NativeInterferenceMm { get; set; }
        public double? CandidateTravelMm { get; set; }
        public InsertionInterval[] Unresolved { get; set; }
        public double? UnresolvedFromMm { get; set; }
        public double? UnresolvedToMm { get; set; }
    }

    public sealed class InsertionInterval
    {
        public double FromMm { get; set; }
        public double ToMm { get; set; }
        public string Reason { get; set; }
    }

    public sealed class ContactRegion
    {
        public string Id { get; set; }
        public string Target { get; set; }
        public string Method { get; set; }
        public double[] CenterMm { get; set; }
        public double[] MinMm { get; set; }
        public double[] MaxMm { get; set; }
        public double TravelMm { get; set; }
        public double ExtraMm { get; set; }
    }

    internal sealed class Step
    {
        public string Id { get; set; }
        public string Moving { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; } = 1;
        public double TravelMm { get; set; } = 10;
        public double? ClearanceMm { get; set; }
        public string AllowStartContactWith { get; set; }
    }

    internal sealed class Pose
    {
        public string Id { get; set; }
        public string Moving { get; set; }
        public double Xmm { get; set; }
        public double Ymm { get; set; }
        public double Zmm { get; set; }
        public double RxDeg { get; set; }
        public double RyDeg { get; set; }
        public double RzDeg { get; set; }
    }

    internal sealed class Report
    {
        public string RunoutSwVersion { get; set; }
        public string StartedUtc { get; set; }
        public string Document { get; set; }
        public string Configuration { get; set; }
        public string Verdict { get; set; }
        public string Backend { get; set; }
        public long GpuPairs { get; set; }
        public long ElapsedMs { get; set; }
        public long CaptureMs { get; set; }
        public long StaticMs { get; set; }
        public long ScreeningMs { get; set; }
        public long? FirstInterferenceMs { get; set; }
        public int ScreenedPairs { get; set; }
        public double? ScreeningBandMm { get; set; }
        public long PathPreparationMs { get; set; }
        public long SweepMs { get; set; }
        public int DistanceQueries { get; set; }
        public int IntersectionQueries { get; set; }
        public int ReusedItems { get; set; }
        public int ReusedPairs { get; set; }
        public int Bodies { get; set; }
        public int Faces { get; set; }
        public List<Finding> Findings { get; set; } = new List<Finding>();
        public Plan Plan { get; set; }
        public SequenceResult Sequence { get; set; }
        public List<string> Suppressed { get; set; }
        public List<string> Excluded { get; set; }
        public double? MeshToleranceMm { get; set; }
        public InsertionResult Insertion { get; set; }
    }

    internal sealed class Finding
    {
        public string Kind { get; set; }
        public string Stage { get; set; }
        public string First { get; set; }
        public string Second { get; set; }
        public string Verdict { get; set; }
        public double? DistanceMm { get; set; }
        public double? DistanceLowerBoundMm { get; set; }
        public bool? Interference { get; set; }
        public bool LocalConfirmation { get; set; }
        public double? VolumeMm3 { get; set; }
        public long? VolumeMeasurementMs { get; set; }
        public double? AtMm { get; set; }
        public string Detail { get; set; }
        internal Point3? ClosestPoint { get; set; }
    }
}
