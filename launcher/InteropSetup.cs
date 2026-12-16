using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RunoutSw.Launcher
{
    internal static class InteropSetup
    {
        private const string ExecutableName = "SLDWORKS.exe";
        private static readonly string[] InteropNames =
        {
            "SolidWorks.Interop.sldworks", "SolidWorks.Interop.swconst", "SolidWorks.Interop.swpublished"
        };

        internal static string DefaultExecutable()
        {
            using (var classes = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64))
            using (var clsid = classes.OpenSubKey(@"SldWorks.Application\CLSID"))
            using (var server = classes.OpenSubKey(@"CLSID\" + clsid?.GetValue("") + @"\LocalServer32"))
            {
                var command = server?.GetValue("") as string ?? "";
                var executable = Regex.Match(command, @"^\s*""?(?<path>.*?\.exe)(?=""|\s|$)", RegexOptions.IgnoreCase);
                return CheckExecutable(Environment.ExpandEnvironmentVariables(executable.Groups["path"].Value));
            }
        }

        internal static string SessionExecutable(int pid)
        {
            using (var process = Process.GetProcessById(pid))
                return CheckExecutable(process.MainModule.FileName);
        }

        private static string CheckExecutable(string path)
        {
            if (!string.Equals(Path.GetFileName(path), ExecutableName, StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathRooted(path) || !File.Exists(path))
                throw new InvalidOperationException("SOLIDWORKS の実行ファイルを確認できません。対象の SOLIDWORKS を起動してから再度実行してください。");
            return path;
        }

        internal static string Prepare(string library, string executable)
        {
            var install = Path.GetDirectoryName(executable);
            var references = Assembly.ReflectionOnlyLoadFrom(library).GetReferencedAssemblies();
            var dependencies = InteropNames.Select(name =>
            {
                var path = Path.Combine(install, name + ".dll");
                if (!File.Exists(path))
                    throw new FileNotFoundException("SOLIDWORKS のインストール先に " + name + ".dll がありません。SOLIDWORKS のインストールを確認してください。");
                var installed = AssemblyName.GetAssemblyName(path);
                if (!string.Equals(installed.Name, name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("SOLIDWORKS の API DLL を確認できません。" + Environment.NewLine + name + ".dll");
                var required = references.SingleOrDefault(reference => reference.Name == name);
                if (required != null && !string.Equals(installed.FullName, required.FullName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("選択した SOLIDWORKS の API DLL と Runout SW のビルドが一致しません。" +
                        Environment.NewLine + name + " (" + installed.Version + " / 必要な版 " + required.Version + ")");
                return path;
            });
            var sources = new[] { library }.Concat(dependencies).ToArray();
            var hashes = sources.Select(HashFile).ToArray();
            string key;
            using (var sha = SHA256.Create())
                key = Hex(sha.ComputeHash(Encoding.ASCII.GetBytes(string.Concat(hashes))));

            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RunoutSW", "Runtime");
            var destination = Path.Combine(cache, key);
            if (!Directory.Exists(destination))
            {
                var staging = Path.Combine(cache, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    foreach (var source in sources)
                        File.Copy(source, Path.Combine(staging, Path.GetFileName(source)));
                    CheckCopies(staging, sources, hashes);
                    try { Directory.Move(staging, destination); }
                    catch (IOException) when (Directory.Exists(destination)) { }
                }
                finally
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, true);
                }
            }

            CheckCopies(destination, sources, hashes);
            return Path.Combine(destination, Path.GetFileName(library));
        }

        private static void CheckCopies(string directory, string[] sources, string[] hashes)
        {
            for (int i = 0; i < sources.Length; i++)
            {
                var copy = Path.Combine(directory, Path.GetFileName(sources[i]));
                if (!File.Exists(copy) || HashFile(copy) != hashes[i])
                    throw new IOException("Runout SW のローカルコピーを確認できません。" +
                        "次のフォルダーが残っている場合は、SOLIDWORKS を終了し、そのフォルダーだけを削除してください。" +
                        Environment.NewLine + directory + Environment.NewLine +
                        "起動ファイルを開き直してください。");
            }
        }

        private static string HashFile(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return Hex(sha.ComputeHash(stream));
        }

        private static string Hex(byte[] hash) => BitConverter.ToString(hash).Replace("-", "");
    }
}
