using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RunoutSw
{
    internal sealed class NativeScene
    {
        internal readonly IModelDoc2 Model;
        internal readonly DocumentInfo Info;
        private readonly int stamp;
        private readonly Dictionary<string, IComponent2> components = new Dictionary<string, IComponent2>();
        private readonly Dictionary<string, IBody2> bodies = new Dictionary<string, IBody2>();
        private readonly Dictionary<string, Source> sources = new Dictionary<string, Source>();
        private bool reusable = true;

        private sealed class Source
        {
            private readonly IModelDoc2 document;
            private readonly int update;
            private readonly string configuration;
            private readonly double[] placement;
            private readonly int suppression;

            internal Source(IComponent2 component, IModelDoc2 document, int suppression, double[] placement)
            {
                this.document = document;
                update = document.GetUpdateStamp();
                configuration = component.ReferencedConfiguration;
                this.suppression = suppression;
                this.placement = placement;
            }

            internal bool SameDefinition(Source other) => ReferenceEquals(document, other.document) &&
                update == other.update && configuration == other.configuration && suppression == other.suppression;

            internal bool SamePlacement(Source other) => placement.SequenceEqual(other.placement);
        }

        internal NativeScene(ISldWorks app)
        {
            Model = app.IActiveDoc2;
            if (Model == null || !(Model is IAssemblyDoc || Model is IPartDoc))
                throw new InvalidOperationException("検査するアセンブリか部品を開いてください。");
            stamp = Model.GetUpdateStamp();
            var config = Model.ConfigurationManager.ActiveConfiguration;
            string file = Model.GetPathName();
            Info = new DocumentInfo
            {
                Document = string.IsNullOrEmpty(file) ? Model.GetTitle() : Path.GetFileName(file),
                Configuration = config.Name,
                IsAssembly = Model is IAssemblyDoc
            };
            var selected = SelectedIds();
            if (Info.IsAssembly)
            {
                var root = config.GetRootComponent3(false);
                if (root == null) throw new InvalidOperationException("アセンブリを解決済みで開いてください。");
                foreach (IComponent2 child in ArrayOf(root.GetChildren())) AddComponent(child, selected, false);
            }
            else
            {
                foreach (IBody2 body in ArrayOf(((IPartDoc)Model).GetBodies2((int)swBodyType_e.swSolidBody, false)))
                {
                    string id = body.Name;
                    bodies.Add(id, body);
                    Info.Items.Add(new ItemInfo { Id = id, Configuration = config.Name, Selected = selected.Contains(id) });
                }
            }
            Info.Items.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            Info.Suppressed.Sort(StringComparer.Ordinal);
        }

        private static object[] ArrayOf(object value) => value as object[] ?? Array.Empty<object>();

        private void AddComponent(IComponent2 component, HashSet<string> selected, bool parentSelected)
        {
            string id = component.Name2;
            var state = (swComponentSuppressionState_e)component.GetSuppression2();
            if (state == swComponentSuppressionState_e.swComponentSuppressed)
            {
                Info.Suppressed.Add(id);
                return;
            }
            bool active = parentSelected || selected.Contains(id);
            string problem = null;
            var referenced = component.GetModelDoc2() as IModelDoc2;
            var transform = component.Transform2?.ArrayData as double[];
            if (referenced != null && transform?.Length == 16)
                sources.Add(id, new Source(component, referenced, (int)state, transform));
            else reusable = false;
            if (state == swComponentSuppressionState_e.swComponentInternalIdMismatch)
                problem = "参照先の内部 ID が一致しません。";
            else if (component.IsSpeedPak)
                problem = "SpeedPak を解除して再取得してください。";
            else if (state == swComponentSuppressionState_e.swComponentLightweight ||
                     state == swComponentSuppressionState_e.swComponentFullyLightweight || referenced == null)
                problem = "未解決の構成品です。解決済みで開いて再取得してください。";
            else if (referenced is IAssemblyDoc ||
                     string.Equals(Path.GetExtension(component.GetPathName()), ".sldasm", StringComparison.OrdinalIgnoreCase))
            {
                var children = ArrayOf(component.GetChildren());
                if (children.Length != 0)
                {
                    foreach (IComponent2 child in children) AddComponent(child, selected, active);
                    return;
                }
                problem = "サブアセンブリの子を取得できません。解決済みで開いてください。";
            }
            components.Add(id, component);
            Info.Items.Add(new ItemInfo
            {
                Id = id, Selected = active, Configuration = component.ReferencedConfiguration, Problem = problem
            });
        }

        private HashSet<string> SelectedIds()
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var selection = Model.ISelectionManager;
            for (int i = 1, n = selection.GetSelectedObjectCount2(-1); i <= n; i++)
            {
                if (Info.IsAssembly)
                {
                    var c = selection.GetSelectedObjectsComponent4(i, -1) as IComponent2 ??
                            selection.GetSelectedObject6(i, -1) as IComponent2;
                    if (c != null) result.Add(c.Name2);
                }
                else
                {
                    var selected = selection.GetSelectedObject6(i, -1);
                    var body = selected as IBody2 ?? (selected as IFace2)?.GetBody() as IBody2;
                    if (body != null) result.Add(body.Name);
                }
            }
            return result;
        }

        private bool SameDefinitions(NativeScene previous) => reusable && previous != null && previous.reusable &&
            ReferenceEquals(Model, previous.Model) &&
            Info.Configuration == previous.Info.Configuration && Info.Document == previous.Info.Document &&
            Info.Suppressed.SequenceEqual(previous.Info.Suppressed) &&
            Info.Items.Select(i => (i.Id, i.Problem)).SequenceEqual(previous.Info.Items.Select(i => (i.Id, i.Problem))) &&
            sources.Count == previous.sources.Count && sources.All(s =>
                previous.sources.TryGetValue(s.Key, out var old) && s.Value.SameDefinition(old));

        private bool SamePlacement(string id, NativeScene previous) =>
            sources[id].SamePlacement(previous.sources[id]);

        internal bool SameGeometry(NativeScene previous) => previous != null && stamp == previous.stamp &&
            SameDefinitions(previous) && sources.Keys.All(id => SamePlacement(id, previous));

        internal bool HasPlacementChange(NativeScene previous) => Info.IsAssembly && SameDefinitions(previous) &&
            components.Keys.Any(id => !SamePlacement(id, previous));

        // A move can rebuild assembly features. Retain only stationary parts
        // whose original, uncut bodies are still present and unchanged.
        internal bool CanRetain(NativeScene previous, NativeItem item)
        {
            if (!SamePlacement(item.Id, previous)) return false;
            try
            {
                var bodies = components[item.Id].GetBodies3((int)swBodyType_e.swSolidBody, out var info);
                return item.SameBodies(ArrayOf(bodies), info);
            }
            catch (COMException) { return false; }
            catch (InvalidComObjectException) { return false; }
        }

        internal void CheckCurrent(ISldWorks app, bool checkSources = false)
        {
            if (!ReferenceEquals(app.IActiveDoc2, Model) || stamp != Model.GetUpdateStamp() ||
                Model.ConfigurationManager.ActiveConfiguration.Name != Info.Configuration ||
                (checkSources && reusable && !SameGeometry(new NativeScene(app))))
                throw new InvalidOperationException("検査中に文書か構成が変わりました。対象を再取得して検査してください。");
        }

        internal void Select(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || !Known(a) || (!string.IsNullOrEmpty(b) && !Known(b)))
                throw new InvalidOperationException("現在の構成で対象を特定できません。");
            if (!SelectOne(a, false) || (!string.IsNullOrEmpty(b) && b != a && !SelectOne(b, true)))
                throw new InvalidOperationException("対象を選択できません。表示や抑制状態を確認してください。");
        }

        private bool Known(string id) => components.ContainsKey(id) || bodies.ContainsKey(id);

        private bool SelectOne(string id, bool append) => Info.IsAssembly
            ? components[id].Select4(append, null, false)
            : bodies[id].Select2(append, null);

        internal NativeItem Capture(string id, bool quick = false)
        {
            var info = Info.Items.First(i => i.Id == id);
            if (info.Problem != null) throw new InvalidOperationException(info.Problem);
            if (!Info.IsAssembly)
                return new NativeItem(id, NativeSolid.Capture(new[] { bodies[id] }, null, quick));
            var component = components[id];
            var transform = component.Transform2;
            if (transform == null) throw new InvalidOperationException("組立座標での配置を取得できません。");
            var solids = ArrayOf(component.GetBodies3((int)swBodyType_e.swSolidBody, out var bodyInfo));
            if (solids.Length == 0) throw new InvalidOperationException("ソリッドを取得できません。解決済みで開いてください。");
            var copies = NativeSolid.Capture(solids.Cast<IBody2>().ToArray(), transform, quick, component, bodyInfo);
            return new NativeItem(id, copies, quick ? solids : null, bodyInfo);
        }
    }

    internal sealed class NativeItem
    {
        internal readonly string Id;
        internal readonly NativeSolid[] Solids;
        private readonly (IBody2 Body, int Stamp)[] originals;

        internal NativeItem(string id, NativeSolid[] solids, object[] sources = null, object info = null)
        {
            Id = id;
            Solids = solids;
            if (sources == null || !NormalBodies(sources.Length, info)) return;
            try { originals = sources.Cast<IBody2>().Select(b => (b, b.GetUpdateStamp())).ToArray(); }
            catch (COMException) { } // No proof for reuse after a move.
        }

        internal static bool NormalBodies(int count, object info) => info is int[] flags &&
            flags.Length == count && flags.All(flag => flag == (int)swBodyInfo_e.swNormalBody_e);

        internal bool SameBodies(object[] current, object info)
        {
            if (originals == null || current.Length != originals.Length || !NormalBodies(current.Length, info)) return false;
            // SOLIDWORKS may change enumeration order. Reacquire on any mismatch.
            for (int i = 0; i < current.Length; i++)
                if (!ReferenceEquals(originals[i].Body, current[i]) ||
                    originals[i].Stamp != originals[i].Body.GetUpdateStamp()) return false;
            return true;
        }

        internal NativeItem At(MathTransform pose) => new NativeItem(Id, Solids.Select(b => NativeSolid.Copy(b.Body, pose)).ToArray());
    }

    internal sealed class NativeSolid
    {
        private IBody2 body, source;
        private MathTransform transform;
        private readonly int captureThread = System.Environment.CurrentManagedThreadId;
        internal readonly int FaceCount;
        internal readonly Box3 Bounds;
        internal readonly Point3 Exterior;
        internal Mesh Display { get; private set; }
        private Mesh mesh;
        private Box3? placedBounds;

        // The kernel may round a transformed surface slightly differently from
        // a projection. Resolve small separations and measurements on the copy.
        internal Box3 PlacedBounds
        {
            get
            {
                if (!placedBounds.HasValue) placedBounds = ReadBounds(Body, null, out _);
                return placedBounds.Value;
            }
        }

        // Screening uses managed bounds and meshes. Only native confirmation or
        // a later volume measurement needs a separate, assembly-space solid.
        internal IBody2 Body
        {
            get
            {
                if (System.Environment.CurrentManagedThreadId != captureThread)
                    throw new InvalidOperationException("検査用ボディは取得時と同じスレッドで準備してください。");
                if (body != null) return body;
                var copy = Duplicate(source, transform);
                if (copy.GetFaceCount() != FaceCount)
                    throw new InvalidOperationException("ボディの面数が変わりました。対象を再取得してください。");
                body = copy;
                source = null;
                transform = null;
                return body;
            }
        }

        private NativeSolid(IBody2 solid, double[] placement)
        {
            FaceCount = solid.GetFaceCount();
            if (FaceCount <= 0) throw new InvalidOperationException("ボディの面を取得できません。");
            Bounds = ReadBounds(solid, placement, out Exterior);
            if (placement == null) placedBounds = Bounds;
        }

        private static Box3 ReadBounds(IBody2 solid, double[] placement, out Point3 exterior)
        {
            Point3 Support(int axis, int sign) => Extreme(solid, placement, axis, sign);
            exterior = Support(0, -1);
            var bounds = new Box3(new Point3(exterior.X, Support(1, -1).Y, Support(2, -1).Z),
                                  new Point3(Support(0, 1).X, Support(1, 1).Y, Support(2, 1).Z));
            for (int axis = 0; axis < 3; axis++)
                if (!(bounds.Min[axis] <= bounds.Max[axis]) || double.IsInfinity(bounds.Min[axis]) ||
                    double.IsInfinity(bounds.Max[axis]))
                    throw new InvalidOperationException("ボディの外形を確定できません。");
            return bounds;
        }

        internal static NativeSolid[] Capture(IBody2[] bodies, MathTransform transform, bool quick,
                                              IComponent2 component = null, object info = null)
        {
            var placement = quick ? transform?.ArrayData as double[] : null;
            if (!quick || (transform != null && placement?.Length != 16))
                return bodies.Select(b => Copy(b, transform)).ToArray();

            var items = bodies.Select(b => new NativeSolid(b, placement) { source = b, transform = transform }).ToArray();
            var batch = component == null ? null : DisplaySurface.ReadPart(component, info, placement, items);
            for (int i = 0; i < items.Length; i++)
                items[i].Display = batch?[i] ?? DisplaySurface.Read(bodies[i], placement, items[i].FaceCount);
            return items;
        }

        internal static NativeSolid Copy(IBody2 source, MathTransform transform)
        {
            var copy = Duplicate(source, transform);
            return new NativeSolid(copy, null) { body = copy };
        }

        private static IBody2 Duplicate(IBody2 source, MathTransform transform)
        {
            var copy = source.Copy() as IBody2;
            if (copy == null || (transform != null && !copy.ApplyTransform(transform)))
                throw new InvalidOperationException("検査用ボディの複製か移動に失敗しました。");
            return copy;
        }

        private static Point3 Extreme(IBody2 solid, double[] t, int axis, int sign)
        {
            // Project the assembly axis into part space before asking the solid for support.
            var direction = t == null
                ? new Point3(axis == 0 ? 1 : 0, axis == 1 ? 1 : 0, axis == 2 ? 1 : 0)
                : new Point3(t[axis], t[axis + 3], t[axis + 6]);
            double scale = t == null ? 1 : t[12];
            int sense = scale < 0 ? -sign : sign;
            if (!(direction.Squared > 0) || double.IsInfinity(direction.Squared) || scale == 0 ||
                !solid.GetExtremePoint(sense * direction.X, sense * direction.Y, sense * direction.Z,
                    out double x, out double y, out double z))
                throw new InvalidOperationException("ボディの外形を確定できません。");
            if (t == null) return new Point3(x, y, z) * 1000;
            double Project(int k) => 1000 * ((x * t[k] + y * t[k + 3] + z * t[k + 6]) * scale + t[k + 9]);
            return new Point3(Project(0), Project(1), Project(2));
        }

        internal Mesh Surface()
        {
            if (mesh == null) mesh = Tessellator.Read(Body);
            return mesh;
        }
    }
}
