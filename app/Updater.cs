using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace BennysVegasTools
{
    internal sealed class ReleaseInfo
    {
        public string Tag = "";
        public Version Version;
        public string Notes = "";
        public string PageUrl = "";
        public string AssetName = "";
        public string AssetUrl = "";
        public long AssetSize;
        /// <summary>Lowercase hex SHA-256 from GitHub's asset digest, when GitHub provides one.</summary>
        public string Sha256;
    }

    internal enum UpdateState { UpToDate, UpdateAvailable, NoReleases, NotConfigured }

    internal sealed class UpdateCheckResult
    {
        public UpdateState State;
        public ReleaseInfo Latest;
    }

    /// <summary>Checks GitHub Releases for a newer installer and runs it.</summary>
    internal static class Updater
    {
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("BennysVegasTools/" + AppInfo.VersionText);
            return c;
        }

        public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
        {
            if (!AppInfo.UpdatesConfigured)
                return new UpdateCheckResult { State = UpdateState.NotConfigured };

            // /releases/latest skips drafts and pre-releases, so tag a pre-release to test without shipping it.
            var url = "https://api.github.com/repos/" + AppInfo.UpdateRepo + "/releases/latest";
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.Accept.ParseAdd("application/vnd.github+json");
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    if (resp.StatusCode == HttpStatusCode.NotFound)
                        return new UpdateCheckResult { State = UpdateState.NoReleases };
                    if (!resp.IsSuccessStatusCode)
                        throw new Exception("GitHub answered " + (int)resp.StatusCode + " " + resp.ReasonPhrase);

                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var latest = Parse(body);
                    if (latest == null || latest.Version == null || string.IsNullOrEmpty(latest.AssetUrl))
                        return new UpdateCheckResult { State = UpdateState.NoReleases };

                    return new UpdateCheckResult
                    {
                        State = latest.Version > AppInfo.Version ? UpdateState.UpdateAvailable : UpdateState.UpToDate,
                        Latest = latest,
                    };
                }
            }
        }

        private static ReleaseInfo Parse(string json)
        {
            var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                .DeserializeObject(json) as Dictionary<string, object>;
            if (root == null) return null;

            var info = new ReleaseInfo
            {
                Tag = Str(root, "tag_name") ?? "",
                Notes = Str(root, "body") ?? "",
                PageUrl = Str(root, "html_url") ?? "",
            };
            info.Version = ParseVersion(info.Tag);

            if (root.TryGetValue("assets", out var a) && a is IEnumerable assets)
            {
                foreach (var item in assets.OfType<Dictionary<string, object>>())
                {
                    var name = Str(item, "name") ?? "";
                    if (!name.StartsWith(AppInfo.SetupAssetPrefix, StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    info.AssetName = name;
                    info.AssetUrl = Str(item, "browser_download_url") ?? "";
                    long.TryParse(Str(item, "size"), out info.AssetSize);
                    var digest = Str(item, "digest");
                    if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        info.Sha256 = digest.Substring(7).ToLowerInvariant();
                    break;
                }
            }
            return info;
        }

        /// <summary>"build-12" (= 1.0.12), or "v1.2.3" / "1.2" / "v1.2.3-beta"; null if it isn't one.</summary>
        public static Version ParseVersion(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;
            var t = tag.Trim();
            if (t.StartsWith("build-", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(t.Substring(6), out var n) ? new Version(1, 0, n) : null;
            var s = t.TrimStart('v', 'V');
            var cut = s.IndexOfAny(new[] { '-', '+', ' ' });
            if (cut >= 0) s = s.Substring(0, cut);
            if (!s.Contains(".")) s += ".0";
            if (!Version.TryParse(s, out var v)) return null;
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }

        /// <summary>Downloads the installer to %TEMP% and checks its hash. Returns the file path.</summary>
        public static async Task<string> DownloadAsync(ReleaseInfo release, IProgress<double> progress, CancellationToken ct = default)
        {
            var dir = Path.Combine(Path.GetTempPath(), "BennysVegasToolsUpdate");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, Path.GetFileName(release.AssetName));

            using (var resp = await Http.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? release.AssetSize;
                using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[81920];
                    long done = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                        done += n;
                        if (total > 0) progress?.Report((double)done / total);
                    }
                }
            }

            if (!string.IsNullOrEmpty(release.Sha256))
            {
                string actual;
                using (var sha = SHA256.Create())
                using (var f = File.OpenRead(path))
                    actual = string.Concat(sha.ComputeHash(f).Select(b => b.ToString("x2")));
                if (actual != release.Sha256)
                {
                    try { File.Delete(path); } catch { }
                    throw new Exception("The downloaded installer didn't match GitHub's checksum. Try again.");
                }
            }
            return path;
        }

        /// <summary>
        /// Starts the installer silently. It closes this app, installs over the top, and reopens the app.
        /// The caller should exit right after.
        /// </summary>
        public static void RunInstaller(string installerPath)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
                UseShellExecute = true,
            });
        }

        private static string Str(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;
    }
}
