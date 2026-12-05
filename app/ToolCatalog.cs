using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace BennysVegasTools
{
    internal sealed class ToolInfo
    {
        public string Id = "";
        public string Name = "";
        public string Version = "";
        public string Description = "";
        public List<string> Scripts = new List<string>();
        public string Folder = "";
        /// <summary>Subfolder of Folder holding .vst3 bundles for the system VST3 folder, or null.</summary>
        public string Vst3;
    }

    /// <summary>Lists installed tools by reading each &lt;InstallDir&gt;\&lt;ToolId&gt;\tool.json the installer copied.</summary>
    internal static class ToolCatalog
    {
        public static List<ToolInfo> LoadInstalled()
        {
            var result = new List<ToolInfo>();
            if (!Directory.Exists(AppInfo.InstallDir)) return result;

            foreach (var dir in Directory.GetDirectories(AppInfo.InstallDir))
            {
                var manifest = Path.Combine(dir, "tool.json");
                if (!File.Exists(manifest)) continue;
                try
                {
                    var json = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(manifest))
                        as Dictionary<string, object>;
                    if (json == null) continue;
                    var tool = new ToolInfo
                    {
                        Id = Str(json, "id") ?? Path.GetFileName(dir),
                        Name = Str(json, "name") ?? Path.GetFileName(dir),
                        Version = Str(json, "version") ?? "",
                        Description = Str(json, "description") ?? "",
                        Folder = dir,
                        Vst3 = Str(json, "vst3"),
                    };
                    if (json.TryGetValue("scripts", out var s) && s is IEnumerable list && !(s is string))
                        tool.Scripts = list.Cast<object>().Select(o => Path.GetFileName(Convert.ToString(o))).ToList();
                    result.Add(tool);
                }
                catch
                {
                    // A broken manifest should not stop the app from opening.
                }
            }
            return result.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string Str(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v) : null;
    }
}
