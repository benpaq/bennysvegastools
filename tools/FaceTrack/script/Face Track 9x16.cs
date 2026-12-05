// Face Track 9x16 - part of Benny's VEGAS Tools
//
// Select one video event that already has your Pan/Crop window set (the ~9:16
// box on the 16:9 footage), then run this script. It finds the face, keeps the
// window still while the face stays near the middle, and eases the window over
// when the face leaves it. Your window size is kept; only its position changes.
//
// Target: VEGAS Pro 14 and newer (ScriptPortal.Vegas, .NET Framework 4.8).
// Helper:  %LOCALAPPDATA%\BennysVegasTools\FaceTrack\facetrack.exe

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;
using ScriptPortal.Vegas;

public class EntryPoint
{
    const string ToolName = "Face Track 9x16";
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public void FromVegas(Vegas vegas)
    {
        try
        {
            Run(vegas);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void Run(Vegas vegas)
    {
        VideoEvent ev = FindSelectedVideoEvent(vegas);
        if (ev == null)
            throw new Exception("Select one video event first (the one with your 9:16 Pan/Crop window).");

        Take take = ev.ActiveTake;
        VideoStream stream = take == null ? null : take.MediaStream as VideoStream;
        if (stream == null)
            throw new Exception("The selected event has no video stream.");
        string mediaPath = take.Media.FilePath;
        if (!File.Exists(mediaPath))
            throw new Exception("Can't find the media file:\n" + mediaPath);

        // The first Pan/Crop keyframe defines the window size and starting spot.
        VideoMotionKeyframes kfs = ev.VideoMotion.Keyframes;
        VideoMotionKeyframe first = kfs[0];
        if (Math.Abs(first.Rotation) > 0.001)
            throw new Exception("The Pan/Crop window is rotated. Reset rotation to 0 and try again.");
        VideoMotionBounds b = first.Bounds;
        double winW = Dist(b.TopLeft, b.TopRight);
        double winH = Dist(b.TopLeft, b.BottomLeft);
        double initCx = (b.TopLeft.X + b.TopRight.X + b.BottomRight.X + b.BottomLeft.X) / 4.0;
        double initCy = (b.TopLeft.Y + b.TopRight.Y + b.BottomRight.Y + b.BottomLeft.Y) / 4.0;
        double frameW = stream.Width, frameH = stream.Height;

        if (winW >= frameW - 1 && winH >= frameH - 1)
            throw new Exception("The Pan/Crop window is the full frame, so there is nothing to move.\n" +
                                "Set your 9:16 crop on the first Pan/Crop keyframe, then run this again.");

        Settings s = Settings.Load();
        if (kfs.Count > 1)
            s.ReplaceNote = "This event already has " + kfs.Count + " Pan/Crop keyframes. All but the first will be replaced.";
        using (SettingsForm f = new SettingsForm(s))
        {
            if (f.ShowDialog() != DialogResult.OK) return;
        }
        s.Save();

        string helper = FindHelper();
        if (helper == null)
            throw new Exception("Face tracking helper not found. Expected:\n" + HelperDir() + "\\facetrack.exe\n\nRe-run the installer.");

        // Media time range covered by this event.
        double rate = ev.PlaybackRate <= 0 ? 1.0 : ev.PlaybackRate;
        double offset = take.Offset.ToMilliseconds() / 1000.0;
        double length = ev.Length.ToMilliseconds() / 1000.0;
        double mStart = offset, mEnd = offset + length * rate;

        string args = string.Format(Inv,
            "--input \"{0}\" --out \"{1}\" --start {2:0.####} --end {3:0.####} " +
            "--frame-w {4} --frame-h {5} --win-w {6:0.##} --win-h {7:0.##} --init-cx {8:0.##} --init-cy {9:0.##} " +
            "--sample-fps {10:0.##} --deadzone {11:0.###} --react {12:0.###} --recenter {13:0.###} " +
            "--min-move {14:0.###} --max-move {15:0.###}",
            mediaPath, Path.Combine(Path.GetTempPath(), "facetrack_last.json"), mStart, mEnd,
            frameW, frameH, winW, winH, initCx, initCy,
            s.SampleFps, s.Deadzone / 100m, s.React, s.Recenter / 100m, s.MinMove, s.MaxMove);

        List<Kf> plan;
        string summary;
        using (ProgressForm pf = new ProgressForm(helper, args))
        {
            pf.ShowDialog();
            if (pf.Cancelled) return;
            if (pf.Error != null) throw new Exception("Face tracking failed:\n" + pf.Error);
            plan = pf.Keyframes;
            summary = pf.Summary;
        }
        if (plan.Count == 0) throw new Exception("The helper returned no keyframes.");

        using (IDisposable undo = MakeUndo(vegas.Project))
        {
            // Wipe the old keyframes but keep the first one's look (size, etc.).
            kfs.Clear();
            if (kfs.Count == 0)
                kfs.Add(NewKeyframe(vegas.Project, 0));
            first = kfs[0];

            int written = 0;
            for (int i = 0; i < plan.Count; i++)
            {
                Kf k = plan[i];
                double evSec = (k.T - offset) / rate;   // media time -> event-relative time
                if (evSec > length) break;
                VideoMotionKeyframe kf;
                if (i == 0 || evSec <= 0.0005)
                    kf = first;
                else
                {
                    kf = NewKeyframe(vegas.Project, evSec);
                    kfs.Add(kf);
                }
                SetWindow(kf, k.Cx, k.Cy, winW, winH);
                kf.Type = k.Type == "smooth" ? VideoKeyframeType.Smooth : VideoKeyframeType.Hold;
                written++;
            }
            MessageBox.Show(summary + "\n\nWrote " + written + " Pan/Crop keyframes.", ToolName,
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    // The constructors for these changed across VEGAS versions (newer ones take the
    // Project). Pick whichever exists so one script works on 14 through 23.
    static IDisposable MakeUndo(Project project)
    {
        Type t = typeof(UndoBlock);
        if (t.GetConstructor(new Type[] { typeof(Project), typeof(string) }) != null)
            return (IDisposable)Activator.CreateInstance(t, project, ToolName);
        return (IDisposable)Activator.CreateInstance(t, ToolName);
    }

    static VideoMotionKeyframe NewKeyframe(Project project, double seconds)
    {
        Timecode pos = Timecode.FromMilliseconds(seconds * 1000.0);
        Type t = typeof(VideoMotionKeyframe);
        if (t.GetConstructor(new Type[] { typeof(Project), typeof(Timecode) }) != null)
            return (VideoMotionKeyframe)Activator.CreateInstance(t, project, pos);
        return (VideoMotionKeyframe)Activator.CreateInstance(t, pos);
    }

    static void SetWindow(VideoMotionKeyframe kf, double cx, double cy, double w, double h)
    {
        float l = (float)(cx - w / 2), r = (float)(cx + w / 2);
        float t = (float)(cy - h / 2), btm = (float)(cy + h / 2);
        kf.Bounds = new VideoMotionBounds(
            new VideoMotionVertex(l, t), new VideoMotionVertex(r, t),
            new VideoMotionVertex(r, btm), new VideoMotionVertex(l, btm));
        kf.Center = new VideoMotionVertex((float)cx, (float)cy);
    }

    static double Dist(VideoMotionVertex a, VideoMotionVertex b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    static VideoEvent FindSelectedVideoEvent(Vegas vegas)
    {
        VideoEvent found = null;
        foreach (Track tr in vegas.Project.Tracks)
        {
            if (!tr.IsVideo()) continue;
            foreach (TrackEvent te in tr.Events)
            {
                if (!te.Selected) continue;
                if (found != null)
                    throw new Exception("More than one video event is selected. Select just one.");
                found = (VideoEvent)te;
            }
        }
        return found;
    }

    internal static string HelperDir()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "BennysVegasTools\\FaceTrack");
    }

    static string FindHelper()
    {
        string exe = Path.Combine(HelperDir(), "facetrack.exe");
        if (File.Exists(exe)) return exe;
        // Dev fallback: run the Python source with the "py" launcher.
        string py = Path.Combine(HelperDir(), "facetrack.py");
        if (File.Exists(py)) return py;
        return null;
    }

    internal class Kf { public double T, Cx, Cy; public string Type; }

    // ------------------------------------------------------------ settings

    internal class Settings
    {
        public decimal Deadzone = 50;    // % of window the face can roam without moving
        public decimal React = 0.3m;     // s the face must stay out before moving
        public decimal Recenter = 100;   // % of the way back to centre
        public decimal MinMove = 0.35m;  // s
        public decimal MaxMove = 1.2m;   // s
        public decimal SampleFps = 8;
        public string ReplaceNote;

        static string FilePath() { return Path.Combine(HelperDir(), "settings.ini"); }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(FilePath())) return s;
                foreach (string line in File.ReadAllLines(FilePath()))
                {
                    string[] kv = line.Split('=');
                    if (kv.Length != 2) continue;
                    decimal v;
                    if (!decimal.TryParse(kv[1].Trim(), NumberStyles.Float, Inv, out v)) continue;
                    switch (kv[0].Trim())
                    {
                        case "Deadzone": s.Deadzone = v; break;
                        case "React": s.React = v; break;
                        case "Recenter": s.Recenter = v; break;
                        case "MinMove": s.MinMove = v; break;
                        case "MaxMove": s.MaxMove = v; break;
                        case "SampleFps": s.SampleFps = v; break;
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(HelperDir());
                File.WriteAllText(FilePath(), string.Format(Inv,
                    "Deadzone={0}\r\nReact={1}\r\nRecenter={2}\r\nMinMove={3}\r\nMaxMove={4}\r\nSampleFps={5}\r\n",
                    Deadzone, React, Recenter, MinMove, MaxMove, SampleFps));
            }
            catch { }
        }
    }

    internal class SettingsForm : Form
    {
        readonly Settings s;
        readonly NumericUpDown dz, react, recenter, minMove, maxMove, fps;

        public SettingsForm(Settings settings)
        {
            s = settings;
            Text = ToolName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(380, 300);

            int y = 12;
            dz = Row("Deadzone (% of window face can roam)", 10, 95, 0, s.Deadzone, ref y);
            react = Row("Wait before moving (seconds)", 0, 3, 2, s.React, ref y);
            recenter = Row("Recenter amount (%)", 20, 100, 0, s.Recenter, ref y);
            minMove = Row("Shortest move (seconds)", 0.1m, 3, 2, s.MinMove, ref y);
            maxMove = Row("Longest move (seconds)", 0.2m, 5, 2, s.MaxMove, ref y);
            fps = Row("Face checks per second", 2, 30, 0, s.SampleFps, ref y);

            if (!string.IsNullOrEmpty(s.ReplaceNote))
            {
                Label note = new Label { Text = s.ReplaceNote, Left = 12, Top = y + 4, Width = 356, Height = 34, ForeColor = Color.DarkRed };
                Controls.Add(note);
            }

            Button ok = new Button { Text = "Track face", DialogResult = DialogResult.OK, Left = 192, Top = 258, Width = 90 };
            Button cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 288, Top = 258, Width = 80 };
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
            ok.Click += delegate
            {
                s.Deadzone = dz.Value; s.React = react.Value; s.Recenter = recenter.Value;
                s.MinMove = minMove.Value; s.MaxMove = Math.Max(maxMove.Value, minMove.Value); s.SampleFps = fps.Value;
            };
        }

        NumericUpDown Row(string label, decimal min, decimal max, int decimals, decimal value, ref int y)
        {
            Controls.Add(new Label { Text = label, Left = 12, Top = y + 3, Width = 250 });
            NumericUpDown n = new NumericUpDown
            {
                Left = 278, Top = y, Width = 90, Minimum = min, Maximum = max, DecimalPlaces = decimals,
                Increment = decimals == 0 ? 1 : 0.05m,
                Value = Math.Min(max, Math.Max(min, value))
            };
            Controls.Add(n);
            y += 32;
            return n;
        }
    }

    // ------------------------------------------------------------ progress + helper process

    internal class ProgressForm : Form
    {
        readonly ProgressBar bar;
        readonly Label status;
        readonly Process proc;
        readonly StringBuilder errors = new StringBuilder();
        public readonly List<Kf> Keyframes = new List<Kf>();
        public string Error, Summary = "";
        public bool Cancelled;

        public ProgressForm(string helper, string args)
        {
            Text = ToolName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ControlBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(380, 110);
            status = new Label { Text = "Looking for the face...", Left = 12, Top = 12, Width = 356 };
            bar = new ProgressBar { Left = 12, Top = 38, Width = 356, Height = 20, Maximum = 1000 };
            Button cancel = new Button { Text = "Cancel", Left = 288, Top = 72, Width = 80 };
            cancel.Click += delegate { Cancelled = true; Kill(); Close(); };
            Controls.Add(status); Controls.Add(bar); Controls.Add(cancel);

            ProcessStartInfo psi;
            if (helper.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                psi = new ProcessStartInfo("py", "-3 \"" + helper + "\" " + args);
            else
                psi = new ProcessStartInfo(helper, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (o, e) => { if (e.Data != null) OnLine(e.Data); };
            proc.ErrorDataReceived += (o, e) => { if (e.Data != null) lock (errors) errors.AppendLine(e.Data); };
            Shown += delegate { Start(); };
        }

        void Start()
        {
            try
            {
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                proc.Exited += delegate { SafeInvoke(Finish); };
            }
            catch (Exception ex)
            {
                Error = "Could not start the helper: " + ex.Message;
                Close();
            }
        }

        void OnLine(string line)
        {
            if (line.StartsWith("PROGRESS "))
            {
                double p;
                if (double.TryParse(line.Substring(9), NumberStyles.Float, Inv, out p))
                    SafeInvoke(delegate
                    {
                        bar.Value = (int)Math.Max(0, Math.Min(1000, p * 1000));
                        status.Text = "Looking for the face... " + (int)(p * 100) + "%";
                    });
            }
            else if (line.StartsWith("KF "))
            {
                string[] f = line.Split(' ');
                if (f.Length >= 5)
                    lock (Keyframes)
                        Keyframes.Add(new Kf
                        {
                            T = double.Parse(f[1], Inv), Cx = double.Parse(f[2], Inv),
                            Cy = double.Parse(f[3], Inv), Type = f[4]
                        });
            }
            else if (line.StartsWith("ERROR ")) Error = line.Substring(6);
            else if (line.StartsWith("DONE ")) Summary = "Done: " + line.Substring(5) + ".";
        }

        // Output can still arrive after Cancel closed the form; never let that throw inside VEGAS.
        void SafeInvoke(MethodInvoker action)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(action); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        void Finish()
        {
            if (Cancelled) return;
            proc.WaitForExit(); // flush remaining output events
            if (!Cancelled && Error == null && proc.ExitCode != 0)
                lock (errors) Error = errors.Length > 0 ? errors.ToString() : "Helper exited with code " + proc.ExitCode;
            Close();
        }

        void Kill()
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
        }
    }
}
