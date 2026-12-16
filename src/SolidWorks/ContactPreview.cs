using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace RunoutSw
{
    internal sealed class ContactPreview
    {
        private static readonly string[] MarkerNames = { "橙", "紫", "黄", "緑", "水色", "桃" };
        private static readonly Color PoseColor = Color.FromArgb(70, 150, 230);
        private readonly IModelDoc2 model;
        private readonly IModelView view;
        private readonly IComponent2 displayContext;
        private readonly IModelDoc2 displayPart;
        private readonly MathTransform toContext;
        private readonly IMathUtility math;
        private readonly ContactCalloutHandler calloutHandler = new ContactCalloutHandler();
        private readonly List<ICallout> callouts = new List<ICallout>();
        private readonly List<IBody2> displayed = new List<IBody2>();

        internal static string ColorName(int index) => MarkerNames[index % MarkerNames.Length];

        internal ContactPreview(ISldWorks app, NativeScene scene, string moving)
        {
            model = scene.Model;
            view = model.ActiveView as IModelView ??
                throw new InvalidOperationException("接触を表示するグラフィックス画面が見つかりません。");
            math = (IMathUtility)app.GetMathUtility();
            // Display3 requires a part instance at the top level. Its transform is
            // independent from the moving part, which may be nested.
            var roots = ((IAssemblyDoc)model).GetComponents(true) as object[] ?? Array.Empty<object>();
            var context = roots.OfType<IComponent2>().Where(c => !c.IsHidden(true))
                .OrderByDescending(c => c.Name2 == moving)
                .Select(c => (Component: c, Document: c.GetModelDoc2()))
                .FirstOrDefault(c => c.Document is IPartDoc);
            displayContext = context.Component;
            if (displayContext == null)
                throw new InvalidOperationException("接触の3D表示には、最上位に表示中の解決済み部品が1つ必要です。");
            displayPart = (IModelDoc2)context.Document;
            toContext = displayContext.Transform2?.IInverse() ??
                throw new InvalidOperationException("接触表示の座標を取得できません。");
        }

        internal void Draw(NativeItem pose, ContactRegion[] all, ContactRegion[] selected)
        {
            foreach (var solid in pose.Solids)
                DisplayPoseBody(solid.Body);
            if (selected.Length > 0)
            {
                var toView = view.Transform;
                var fromView = toView?.IInverse() ??
                    throw new InvalidOperationException("接触表示の画面座標を取得できません。");
                foreach (var region in selected)
                    DrawCallout(region, Array.IndexOf(all, region), toView, fromView);
            }
            view.GraphicsRedraw(null);
        }

        private void DrawCallout(ContactRegion region, int index, MathTransform toView, MathTransform fromView)
        {
            if (region.CenterMm?.Length != 3 || region.CenterMm.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
                throw new InvalidOperationException("接触領域の座標を取得できません。");
            var center = region.CenterMm.Select(mm => mm / 1000).ToArray();
            var projected = (double[])((IMathPoint)math.CreatePoint(center)).IMultiplyTransform(toView).ArrayData;
            double offset = 70 + 26 * (index % 6 / 2);
            var label = (IMathPoint)math.CreatePoint(new[]
            {
                projected[0] + (index % 2 == 0 ? -offset : offset), projected[1] - offset, projected[2]
            });

            // The native callout draws a leader above the solids, even when its
            // target is inside the assembly. Only the label is offset in the view.
            var callout = model.Extension.CreateCallout(1, calloutHandler) ??
                throw new InvalidOperationException("接触領域の引出線を作成できません。");
            callout.set_Label2(0, region.Id);
            callout.set_Value(0, string.Empty);
            callout.set_IgnoreValue(0, true);
            callout.set_ValueInactive(0, true);
            callout.SkipColon = true;
            callout.TextBox = true;
            callout.FontSize = 18;
            callout.EnablePushPin = false;
            callout.SetLeader(true, false);
            callout.TargetStyle = (int)swCalloutTargetStyle_e.swCalloutTargetStyle_Arrow;
            callout.SetTargetPoint(0, center[0], center[1], center[2]);
            callout.Position = label.IMultiplyTransform(fromView);
            callouts.Add(callout);
            if (callout.Display(true)) return;
            callouts.RemoveAt(callouts.Count - 1);
            throw new InvalidOperationException($"接触領域 {region.Id} の引出線を表示できません。");
        }

        private void DisplayPoseBody(IBody2 body)
        {
            if (body == null || !body.IsTemporaryBody() || !body.ApplyTransform(toContext))
                throw new InvalidOperationException("接触表示用の一時形状を作成できません。");
            body.MaterialPropertyValues2 = new[] { PoseColor.R / 255.0, PoseColor.G / 255.0, PoseColor.B / 255.0,
                0.5, 0.8, 0.15, 0.3, 0.55, 0.0 };
            // Keep a reference even if the COM call throws after drawing.
            displayed.Add(body);
            int code = body.Display3(displayContext, ColorTranslator.ToWin32(PoseColor),
                (int)swTempBodySelectOptions_e.swTempBodySelectOptionNone);
            if (code == 0) return;
            displayed.RemoveAt(displayed.Count - 1);
            throw new InvalidOperationException($"SOLIDWORKS が接触の一時表示を開始できませんでした（{code}）。");
        }

        internal bool Clear(bool redraw)
        {
            for (int i = callouts.Count - 1; i >= 0; i--)
            {
                var callout = callouts[i];
                bool hidden = false;
                TryCleanup(() => hidden = callout.Display(false));
                if (hidden) callouts.RemoveAt(i);
            }
            for (int i = displayed.Count - 1; i >= 0; i--)
            {
                var body = displayed[i];
                // Hide expects the part document associated with Display3's
                // component instance. Keep the temporary body alive through Hide.
                TryCleanup(() => body.DisableDisplay = true);
                if (!TryCleanup(() => body.Hide(displayPart))) continue;
                displayed.RemoveAt(i);
                TryCleanup(() => Marshal.ReleaseComObject(body));
            }
            bool redrawn = true;
            if (redraw)
            {
                bool viewRedrawn = TryCleanup(() => view.GraphicsRedraw(null));
                redrawn = TryCleanup(model.WindowRedraw) || viewRedrawn;
            }
            return redrawn && callouts.Count == 0 && displayed.Count == 0;
        }

        private static bool TryCleanup(Action cleanup)
        {
            try { cleanup(); return true; }
            catch (COMException error) { Trace.WriteLine(error); }
            catch (InvalidComObjectException error) { Trace.WriteLine(error); }
            return false;
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class ContactCalloutHandler : SwCalloutHandler
    {
        bool ISwCalloutHandler.OnStringValueChanged(object callout, int row, string text) => false;
    }
}
