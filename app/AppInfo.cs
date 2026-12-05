using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace BennysVegasTools
{
    /// <summary>Facts about this build and where things live on disk.</summary>
    internal static class AppInfo
    {
        public const string ProductName = "Benny's VEGAS Tools";

        /// <summary>Installer files on GitHub Releases must start with this.</summary>
        public const string SetupAssetPrefix = "BennysVegasToolsSetup";

        public static Version Version
        {
            get
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
                return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
            }
        }

        /// <summary>Releases are numbered by build: version 1.0.N is "build N".</summary>
        public static string Display(Version v) => v == null ? "?" : "build " + v.Build;

        public static string VersionText => Display(Version);

        /// <summary>"owner/repo" baked in at build time by the release workflow.</summary>
        public static string UpdateRepo
        {
            get
            {
                var attr = Assembly.GetExecutingAssembly()
                    .GetCustomAttributes<AssemblyMetadataAttribute>()
                    .FirstOrDefault(a => a.Key == "UpdateRepo");
                return attr?.Value ?? "";
            }
        }

        public static bool UpdatesConfigured =>
            !string.IsNullOrWhiteSpace(UpdateRepo) && UpdateRepo.Contains("/") && UpdateRepo != "OWNER/REPO";

        /// <summary>%LOCALAPPDATA%\BennysVegasTools (where the installer puts the app and tool helpers).</summary>
        public static string InstallDir => AppDomain.CurrentDomain.BaseDirectory;

        /// <summary>Documents\Vegas Script Menu: VEGAS lists scripts here under Tools &gt; Scripting.</summary>
        public static string ScriptMenuDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Vegas Script Menu");
    }
}
