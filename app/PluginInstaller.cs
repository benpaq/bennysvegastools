using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace BennysVegasTools
{
    /// <summary>
    /// Copies tools' VST3 plug-ins into C:\Program Files\Common Files\VST3, the only VST3 folder
    /// Adobe Audition / Premiere scan. That folder needs admin, so the copy runs elevated (one UAC prompt).
    /// A tool opts in with "vst3": "&lt;subfolder of its install folder&gt;" in tool.json.
    /// </summary>
    internal static class PluginInstaller
    {
        public static string SystemVst3Dir
        {
            get
            {
                // CommonProgramW6432 points at the 64-bit Common Files even from a 32-bit process.
                var common = Environment.GetEnvironmentVariable("CommonProgramW6432");
                if (string.IsNullOrEmpty(common))
                    common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
                return Path.Combine(common, "VST3");
            }
        }

        /// <summary>Every plug-in bundle (folder or file) the installed tools ship.</summary>
        public static List<string> Bundles(IEnumerable<ToolInfo> tools)
        {
            var result = new List<string>();
            foreach (var t in tools)
            {
                if (string.IsNullOrEmpty(t.Vst3)) continue;
                var src = Path.Combine(t.Folder, t.Vst3);
                if (!Directory.Exists(src)) continue;
                result.AddRange(Directory.GetDirectories(src, "*.vst3"));
                result.AddRange(Directory.GetFiles(src, "*.vst3"));
            }
            return result;
        }

        /// <summary>Bundles that are missing from the system VST3 folder or differ from the shipped copy.</summary>
        public static List<string> OutOfDate(IEnumerable<ToolInfo> tools) =>
            Bundles(tools).Where(b => !SameContent(b, Path.Combine(SystemVst3Dir, Path.GetFileName(b)))).ToList();

        /// <summary>Copies the bundles with one UAC prompt. Returns null on success, else a message.</summary>
        public static string Install(IList<string> bundles)
        {
            if (bundles.Count == 0) return null;
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine("try {");
            sb.AppendLine("  $dst = " + Q(SystemVst3Dir));
            sb.AppendLine("  New-Item -ItemType Directory -Force -Path $dst | Out-Null");
            foreach (var b in bundles)
            {
                var target = Path.Combine(SystemVst3Dir, Path.GetFileName(b));
                sb.AppendLine("  if (Test-Path -LiteralPath " + Q(target) + ") { Remove-Item -LiteralPath " + Q(target) + " -Recurse -Force }");
                sb.AppendLine("  Copy-Item -LiteralPath " + Q(b) + " -Destination $dst -Recurse -Force");
            }
            sb.AppendLine("} catch { exit 1 }");
            return RunElevated(sb.ToString(),
                "Couldn't copy the plug-in. If Audition or Premiere is open, close it and try again.");
        }

        /// <summary>Removes the bundles this app put in the system VST3 folder (used by the uninstaller).</summary>
        public static string Uninstall(IList<string> bundles)
        {
            var present = bundles.Select(b => Path.Combine(SystemVst3Dir, Path.GetFileName(b)))
                .Where(p => Directory.Exists(p) || File.Exists(p)).ToList();
            if (present.Count == 0) return null;
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine("try {");
            foreach (var p in present)
                sb.AppendLine("  Remove-Item -LiteralPath " + Q(p) + " -Recurse -Force");
            sb.AppendLine("} catch { exit 1 }");
            return RunElevated(sb.ToString(), "Couldn't remove the plug-in from " + SystemVst3Dir + ".");
        }

        private static string RunElevated(string script, string failMessage)
        {
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            try
            {
                using (var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + encoded,
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                }))
                {
                    p.WaitForExit();
                    return p.ExitCode == 0 ? null : failMessage;
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return "The admin prompt was cancelled, so the plug-in wasn't installed.";
            }
        }

        private static string Q(string s) => "'" + s.Replace("'", "''") + "'";

        private static bool SameContent(string src, string dst)
        {
            try
            {
                if (File.Exists(src)) return File.Exists(dst) && SameFile(src, dst);
                if (!Directory.Exists(dst)) return false;
                foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
                {
                    var other = Path.Combine(dst, f.Substring(src.Length).TrimStart('\\', '/'));
                    if (!File.Exists(other) || !SameFile(f, other)) return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool SameFile(string a, string b)
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            using (var sha = SHA256.Create())
            {
                byte[] ha, hb;
                using (var fa = File.OpenRead(a)) ha = sha.ComputeHash(fa);
                using (var fb = File.OpenRead(b)) hb = sha.ComputeHash(fb);
                return ha.SequenceEqual(hb);
            }
        }
    }
}
