using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace RunoutSw
{
    [ComVisible(true)]
    [Guid(AddinIdentity.Guid)]
    [ProgId(AddinIdentity.ProgId)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class Addin : ISwAddin
    {
        private const int Group = AddinIdentity.CommandGroup;
        private ISldWorks app;
        private DSldWorksEvents_Event appEvents;
        private ICommandManager commands;
        private Control dispatcher;
        private InspectionForm form;
        private InspectionHost host;

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            try
            {
                app = (ISldWorks)ThisSW;
                // GetAddInObject can dispatch external calls on a worker without a message pump.
                dispatcher = new Control();
                dispatcher.CreateControl();
                if (!dispatcher.IsHandleCreated) throw new InvalidOperationException("画面を初期化できません。");
                if (!app.SetAddinCallbackInfo2(0, this, Cookie))
                    throw new InvalidOperationException("SOLIDWORKS callback registration failed.");
                host = new InspectionHost(app);
                commands = app.GetCommandManager(Cookie);
                int error = 0;
                var group = commands.CreateCommandGroup2(Group, AddinIdentity.Title, "組立検証", AddinIdentity.Title, -1, false, ref error);
                if (group == null) throw new InvalidOperationException("Runout SW command group " + error);
                int index = group.AddCommandItem2("組立と肉厚を検査...", -1,
                    "干渉、すきま、組立経路、差し込み、指定姿勢、肉厚を検査", "Runout SW", -1,
                    nameof(OpenPanel), nameof(CanOpen), 1, (int)swCommandItemType_e.swMenuItem);
                group.HasMenu = true;
                group.HasToolbar = false;
                if (index < 0 || !group.Activate())
                    throw new InvalidOperationException("Runout SW menu registration failed.");
                appEvents = (DSldWorksEvents_Event)app;
                appEvents.ActiveModelDocChangeNotify += ActiveDocumentChanged;
                return true;
            }
            catch (Exception error)
            {
                RecordError(error);
                DisconnectFromSW();
                return false;
            }
        }

        public bool DisconnectFromSW()
        {
            try
            {
                form?.Shutdown();
                host?.Reset();
                if (appEvents != null) appEvents.ActiveModelDocChangeNotify -= ActiveDocumentChanged;
                commands?.RemoveCommandGroup2(Group, true);
            }
            catch (Exception error) { RecordError(error); }
            form = null;
            host = null;
            appEvents = null;
            commands = null;
            app = null;
            dispatcher?.Dispose();
            dispatcher = null;
            return true;
        }

        private int ActiveDocumentChanged()
        {
            host?.ClearContactPreview();
            return 0;
        }

        private T OnUi<T>(Func<T> action)
        {
            var control = dispatcher;
            if (control == null || !control.IsHandleCreated) throw new InvalidOperationException("アドインは接続されていません。");
            if (!control.InvokeRequired) return action();
            try { return (T)control.Invoke(action); }
            catch (TargetInvocationException error) when (error.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        public string Ping() => "Runout SW " + typeof(Addin).Assembly.GetName().Version + " / " + Process.GetCurrentProcess().Id;

        public int CanOpen()
        {
            if (form?.IsRunning == true || host?.IsRunning == true) return 0;
            try { var doc = app?.IActiveDoc2; return doc is IAssemblyDoc || doc is IPartDoc ? 1 : 0; }
            catch (COMException) { return 0; }
        }

        public void OpenPanel() => OnUi(ShowPanel);

        public void OpenPlan(string path) => OnUi(() =>
        {
            RequireIdle();
            var plan = host.LoadPlan(path);
            ShowPanel();
            form.LoadSettings(plan);
            return true;
        });

        public void OpenReport(string path) => OnUi(() =>
        {
            RequireIdle();
            var report = host.LoadReport(path);
            ShowPanel();
            form.ShowSavedReport(report);
            return true;
        });

        private bool ShowPanel()
        {
            try
            {
                if (form?.IsRunning == true || host?.IsRunning == true) return true;
                if (form == null || form.IsDisposed)
                {
                    var owner = new Owner((IFrame)app.Frame());
                    form = new InspectionForm(host, owner);
                    form.FormClosed += (s, e) => { form = null; host?.Reset(); };
                    form.Show(owner);
                }
                else
                {
                    if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
                    form.Activate();
                }
                return true;
            }
            catch (Exception error)
            {
                RecordError(error);
                throw;
            }
        }

        public string Describe() => OnUi(() =>
        {
            RequireIdle();
            return Plans.Encode(host.ReadDocument());
        });

        public string Inspect(string planJson) => Inspect(planJson, false);

        public string InspectFresh(string planJson) => Inspect(planJson, true);

        private string Inspect(string planJson, bool fresh) => OnUi(() =>
        {
            RequireIdle();
            if (fresh) host.Reset();
            return Plans.Encode(host.Run(planJson));
        });

        public string InspectInsertion(string planJson) => OnUi(() =>
        {
            RequireIdle();
            return host.InsertionSummary(host.Run(planJson, insertionOnly: true));
        });

        public string GetInsertionDetails(string resultKey) => OnUi(() =>
        {
            RequireIdle();
            var result = host.FindInsertionResult(resultKey);
            return Plans.Encode(new { result.Plan, result.Insertion });
        });

        public string ShowContactPreview(string resultKey, string regionId) => OnUi(() =>
        {
            RequireIdle();
            host.ClearContactPreview();
            return host.ShowContactPreview(host.FindInsertionResult(resultKey), regionId);
        });

        public void ClearContactPreview() => OnUi(() =>
        {
            host.ClearContactPreview();
            return true;
        });

        private void RequireIdle()
        {
            if (form?.IsRunning == true || host?.IsRunning == true)
                throw new InvalidOperationException("検査が進行中です。");
        }

        public void SelectPair(string first, string second) => OnUi(() =>
        {
            RequireIdle();
            host.Select(first, second);
            return true;
        });

        private sealed class Owner : IWin32Window
        {
            internal Owner(IFrame frame) { Handle = new IntPtr(frame.GetHWndx64()); }
            public IntPtr Handle { get; }
        }

        private static void RecordError(Exception error)
        {
            Trace.WriteLine(error);
            try
            {
                string path = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "RunoutSW");
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "last-error.txt"), error.ToString());
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
