using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;

namespace RunoutSw.Launcher
{
    internal static class Program
    {
        private const string Id = "{569583FC-CA84-43B0-BC79-AAEC8F95FFAB}";
        private const string Class = "RunoutSw.Addin";
        private const string Clsid = @"Software\Classes\CLSID\" + Id;
        private const string ProgId = @"Software\Classes\" + Class;
        private const string Addin = @"Software\SolidWorks\Addins\" + Id;
        private const string CatalogOwner = "RunoutSwManagedCatalog";
        private const string CatalogKey = @"HKLM\" + Addin;
        private static readonly string Library = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RunoutSw.dll");

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            bool fromFile = args.Length == 1 && args[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            bool interactive = args.Length == 0 || fromFile;
            try
            {
                if (args.Length == 1 && args[0] == "--unregister-catalog")
                {
                    RemoveCatalog();
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--unregister")
                {
                    WithRegistrationLock(Remove);
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--register")
                {
                    var library = InteropSetup.Prepare(Library, InteropSetup.DefaultExecutable());
                    EnsureCatalogRegistration();
                    WithRegistrationLock(() => Register(library));
                    return 0;
                }
                int pid;
                if (interactive) pid = PickSession();
                else if (!((args[0] == "--load" && args.Length == 2) ||
                           (args[0] == "--open" && (args.Length == 2 || args.Length == 3))) ||
                         !int.TryParse(args[1], out pid) || pid <= 0)
                    throw new ArgumentException("Runout SW [plan.json] | --register | --unregister | --unregister-catalog | --load PID | --open PID [plan.json]");
                if (pid == 0) return 0;
                var executable = InteropSetup.SessionExecutable(pid);
                var app = Find(pid);
                var runtimeLibrary = InteropSetup.Prepare(Library, executable);
                EnsureCatalogRegistration();
                dynamic plugin = null;
                WithRegistrationLock(() =>
                {
                    Register(runtimeLibrary);
                    plugin = app.GetAddInObject(Id);
                    if (plugin != null) return;

                    int status = app.LoadAddIn(runtimeLibrary);
                    if (status != 0 && status != 2)
                        throw new InvalidOperationException("アドインを読み込めません。SOLIDWORKS の応答 " + status);
                    plugin = app.GetAddInObject(Id);
                });
                if (plugin == null) throw new InvalidOperationException(
                    "Runout SW に接続できません。SOLIDWORKS の「ツール」→「アドイン」で Runout SW を有効にし、再度実行してください。" +
                    " 一覧に表示されない場合は、SOLIDWORKS を再起動してください。");
                string response = plugin.Ping();
                if (fromFile || args.Length == 3) plugin.OpenPlan(Path.GetFullPath(args[args.Length - 1]));
                else if (interactive || args[0] == "--open") plugin.OpenPanel();
                Console.WriteLine(response);
                return 0;
            }
            catch (Exception error)
            {
                if (interactive) MessageBox.Show(error.Message, "Runout SW", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static int PickSession()
        {
            var windows = Process.GetProcessesByName("SLDWORKS")
                .Where(p => p.MainWindowHandle != IntPtr.Zero && !string.IsNullOrEmpty(p.MainWindowTitle)).ToArray();
            if (windows.Length == 0) throw new InvalidOperationException("SOLIDWORKS でアセンブリか部品を開いてから起動してください。");
            if (windows.Length == 1) return windows[0].Id;
            using (var dialog = new Form { Text = "Runout SW  |  検査するウィンドウを選択", Width = 650, Height = 250,
                     StartPosition = FormStartPosition.CenterScreen, MinimizeBox = false })
            {
                var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true };
                foreach (var process in windows) list.Items.Add(process.MainWindowTitle + "  [" + process.Id + "]");
                var open = new Button { Dock = DockStyle.Bottom, Text = "開く", Height = 38, DialogResult = DialogResult.OK, Enabled = false };
                list.SelectedIndexChanged += (s, e) => open.Enabled = list.SelectedIndex >= 0;
                dialog.Controls.Add(list);
                dialog.Controls.Add(open);
                dialog.AcceptButton = open;
                return dialog.ShowDialog() == DialogResult.OK ? windows[list.SelectedIndex].Id : 0;
            }
        }

        private static void WithRegistrationLock(Action action)
        {
            using (var mutex = new Mutex(false, @"Local\RunoutSW.Registration"))
            {
                try { mutex.WaitOne(); }
                catch (AbandonedMutexException) { }
                try { action(); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static void Register(string library)
        {
            var name = AssemblyName.GetAssemblyName(library);
            var user = Registry.CurrentUser;
            using (var key = user.CreateSubKey(Clsid))
            {
                key.SetValue("", Class);
                using (var prog = key.CreateSubKey("ProgID")) prog.SetValue("", Class);
                using (var server = key.CreateSubKey("InprocServer32"))
                {
                    server.SetValue("", "mscoree.dll");
                    server.SetValue("ThreadingModel", "Both");
                    server.SetValue("RunoutSwPackage", new Uri(Library).AbsoluteUri);
                    SetAssembly(server, name, library);
                    using (var version = server.CreateSubKey(name.Version.ToString())) SetAssembly(version, name, library);
                }
            }
            using (var key = user.CreateSubKey(ProgId + @"\CLSID")) key.SetValue("", Id);
        }

        private static bool CatalogRegistered()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Addin))
                return key?.GetValue("Title") is string;
        }

        private static void EnsureCatalogRegistration()
        {
            if (CatalogRegistered()) return;
            var reg = "\"" + Path.Combine(System.Environment.SystemDirectory, "reg.exe") + "\"";
            var add = reg + " add " + CatalogKey;
            var registration = reg + " query " + CatalogKey + " /v Title >nul 2>&1 || (" +
                add + " /ve /t REG_DWORD /d 0 /f && " +
                add + " /v Description /t REG_SZ /d \"Assembly and wall thickness inspection\" /f && " +
                add + " /v " + CatalogOwner + " /t REG_SZ /d " + Class + " /f && " +
                add + " /v Title /t REG_SZ /d \"Runout SW\" /f)";
            if (!RunCatalogTool("cmd.exe", "/d /s /v:off /c \"" + registration + "\"") || !CatalogRegistered())
                throw new InvalidOperationException("SOLIDWORKS のアドイン一覧に Runout SW を登録できません。");
        }

        private static void RemoveCatalog()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Addin))
            {
                if (key == null) return;
                if (!string.Equals(key.GetValue(CatalogOwner) as string, Class, StringComparison.Ordinal))
                    throw new InvalidOperationException("この起動ファイルで登録したアドイン一覧の項目が見つかりません。");
            }
            if (!RunCatalogTool("reg.exe", "delete " + CatalogKey + " /f"))
                throw new InvalidOperationException("SOLIDWORKS のアドイン一覧から Runout SW を削除できません。");
        }

        private static bool RunCatalogTool(string tool, string arguments)
        {
            var system = System.Environment.SystemDirectory;
            try
            {
                using (var setup = Process.Start(new ProcessStartInfo(Path.Combine(system, tool), arguments)
                {
                    WorkingDirectory = system,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    setup.WaitForExit();
                    return setup.ExitCode == 0;
                }
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException("PC 共通のアドイン一覧を変更するには Windows の管理者承認が必要です。");
            }
        }

        private static void SetAssembly(RegistryKey key, AssemblyName name, string library)
        {
            key.SetValue("Class", Class);
            key.SetValue("Assembly", name.FullName);
            key.SetValue("RuntimeVersion", "v4.0.30319");
            key.SetValue("CodeBase", new Uri(library).AbsoluteUri);
        }

        private static void Remove()
        {
            var user = Registry.CurrentUser;
            using (var key = user.OpenSubKey(Clsid + @"\InprocServer32"))
            {
                if (key == null) return;
                var registeredPackage = key.GetValue("RunoutSwPackage") as string ?? key.GetValue("CodeBase") as string;
                if (!string.Equals(registeredPackage, new Uri(Library).AbsoluteUri, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("別の場所の Runout SW が登録されています。");
            }
            user.DeleteSubKeyTree(Addin, false);
            user.DeleteSubKeyTree(ProgId, false);
            user.DeleteSubKeyTree(Clsid, false);
        }

        [DllImport("ole32.dll")] private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);
        [DllImport("ole32.dll")] private static extern int CreateBindCtx(int reserved, out IBindCtx ctx);

        private static ISldWorks Find(int pid)
        {
            Marshal.ThrowExceptionForHR(GetRunningObjectTable(0, out var table));
            Marshal.ThrowExceptionForHR(CreateBindCtx(0, out var ctx));
            table.EnumRunning(out var items);
            var one = new IMoniker[1];
            while (items.Next(1, one, IntPtr.Zero) == 0)
            {
                string name;
                try { one[0].GetDisplayName(ctx, null, out name); }
                catch (COMException) { continue; }
                if (!string.Equals(name, "SolidWorks_PID_" + pid, StringComparison.OrdinalIgnoreCase)) continue;
                table.GetObject(one[0], out var obj);
                if (obj is ISldWorks app && app.GetProcessID() == pid) return app;
            }
            throw new InvalidOperationException("対象の SOLIDWORKS に接続できません。起動が完了してから再度実行してください。");
        }
    }
}
