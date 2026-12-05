// Facecam Layout - part of Benny's VEGAS Tools
//
// Builds the facecam + gameplay layout for the whole project in one go:
//   - Corner cam (16:9):    gameplay full screen, facecam in a corner box
//   - Side split (16:9):    facecam column on the left or right, gameplay in the rest
//   - Vertical stack (9:16): facecam on top or bottom, gameplay in the other part
//
// Wherever the facecam track has no clip (or you pick "no facecam"), the gameplay
// goes full screen automatically. The facecam crop keeps where you framed it, and
// Face Track 9x16 can still be run on the facecam clips afterwards.
//
// How it works: each clip's Pan/Crop picks the part of the footage to show (with
// the slot's shape), and the track's Track Motion puts it in its slot. Changes
// between "cam" and "no cam" parts use hold keyframes, so nothing gets split.
//
// Target: VEGAS Pro 14 and newer (ScriptPortal.Vegas, .NET Framework 4.8).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;
using ScriptPortal.Vegas;

public class EntryPoint
{
    const string ToolName = "Facecam Layout";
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

    // ------------------------------------------------------------ geometry

    internal struct Box
    {
        public double X, Y, W, H;   // top-left origin, y down, pixels
        public Box(double x, double y, double w, double h) { X = x; Y = y; W = w; H = h; }
        public double Cx { get { return X + W / 2; } }
        public double Cy { get { return Y + H / 2; } }
        public double Aspect { get { return W / H; } }
    }

    internal enum LayoutKind { Corner = 0, Split = 1, Stack = 2 }

    internal class Plan
    {
        public Box CamSlot;        // where the facecam goes
        public Box GameWithCam;    // gameplay slot while the facecam is showing
        public Box GameNoCam;      // gameplay slot when there is no facecam
        public bool TouchGameplay; // corner layout leaves gameplay alone
    }

    static Plan MakePlan(Settings s, double W, double H)
    {
        Plan p = new Plan();
        Box full = new Box(0, 0, W, H);
        double size = (double)s.Size / 100.0;
        p.GameNoCam = full;
        switch (s.Layout)
        {
            case LayoutKind.Corner:
            {
                double a = ShapeAspect(s.Shape);
                double cw = W * size, ch = cw / a;
                if (ch > H * 0.95) { ch = H * 0.95; cw = ch * a; }
                double m = (double)s.Margin;
                bool right = s.Position == 1 || s.Position == 3;
                bool bottom = s.Position == 2 || s.Position == 3;
                p.CamSlot = new Box(right ? W - m - cw : m, bottom ? H - m - ch : m, cw, ch);
                p.GameWithCam = full;
                p.TouchGameplay = false;
                break;
            }
            case LayoutKind.Split:
            {
                double cw = Math.Round(W * size);
                bool right = s.Position == 1;
                p.CamSlot = new Box(right ? W - cw : 0, 0, cw, H);
                p.GameWithCam = new Box(right ? 0 : cw, 0, W - cw, H);
                p.TouchGameplay = true;
                break;
            }
            default:
            {
                double ch = Math.Round(H * size);
                bool bottom = s.Position == 1;
                p.CamSlot = new Box(0, bottom ? H - ch : 0, W, ch);
                p.GameWithCam = new Box(0, bottom ? 0 : ch, W, H - ch);
                p.TouchGameplay = true;
                break;
            }
        }
        return p;
    }

    internal static readonly string[] Shapes = { "16:9", "4:3", "1:1", "9:16" };

    static double ShapeAspect(int i)
    {
        switch (i)
        {
            case 1: return 4.0 / 3.0;
            case 2: return 1.0;
            case 3: return 9.0 / 16.0;
            default: return 16.0 / 9.0;
        }
    }

    // Largest box of the given aspect that fits in w x h, centred.
    static Box FitAspect(double aspect, double w, double h)
    {
        double bw = w, bh = w / aspect;
        if (bh > h) { bh = h; bw = h * aspect; }
        return new Box((w - bw) / 2, (h - bh) / 2, bw, bh);
    }

    // A Pan/Crop window of the given aspect shows letterboxed (transparent bars)
    // inside the output frame. Track Motion then scales/moves the whole track frame
    // so that picture lands inside the slot (exactly fills it if aspects match).
    static void SlotMotion(double cropAspect, Box slot, double W, double H,
                           out double posX, out double posY, out double width, out double height)
    {
        Box f = FitAspect(cropAspect, W, H);
        double k = Math.Min(slot.W / f.W, slot.H / f.H);
        width = W * k;
        height = H * k;
        posX = slot.Cx - W / 2;   // Track Motion: origin at frame centre, y up
        posY = H / 2 - slot.Cy;
    }

    // ------------------------------------------------------------ main

    void Run(Vegas vegas)
    {
        Project proj = vegas.Project;
        List<VideoTrack> videoTracks = new List<VideoTrack>();
        foreach (Track t in proj.Tracks)
            if (t.IsVideo()) videoTracks.Add((VideoTrack)t);
        if (videoTracks.Count == 0)
            throw new Exception("This project has no video tracks.");

        Settings s = Settings.Load();
        VideoTrack camTrack;
        List<VideoTrack> gameTracks;
        using (LayoutForm f = new LayoutForm(s, videoTracks, proj.Video.Width, proj.Video.Height))
        {
            if (f.ShowDialog() != DialogResult.OK) return;
            camTrack = f.CamTrack;
            gameTracks = f.GameTracks;
        }
        s.Save();

        if (camTrack == null && gameTracks.Count == 0)
            throw new Exception("Pick a facecam track or at least one gameplay track.");

        bool vertical = s.Layout == LayoutKind.Stack;
        List<string> notes = new List<string>();

        double fps = proj.Video.FrameRate > 0 ? proj.Video.FrameRate : 30.0;
        double tol = 0.5 / fps;

        // Count gameplay Pan/Crop animation we are about to replace, and ask first.
        Plan dummy = MakePlan(s, 100, 100);
        if (dummy.TouchGameplay)
        {
            int animated = 0;
            foreach (VideoTrack gt in gameTracks)
                foreach (TrackEvent te in gt.Events)
                {
                    VideoEvent ve = te as VideoEvent;
                    if (ve != null && ve.VideoMotion.Keyframes.Count > 1) animated++;
                }
            if (animated > 0 && MessageBox.Show(
                    animated + " gameplay clip(s) have Pan/Crop animation (zooms or moves). " +
                    "The layout replaces it with the slot framing.\n\nContinue? (Ctrl+Z undoes the whole layout.)",
                    ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;
        }

        using (IDisposable undo = MakeUndo(proj))
        {
            if (s.SetProjectSize)
            {
                int w = vertical ? 1080 : 1920, h = vertical ? 1920 : 1080;
                if (proj.Video.Width != w || proj.Video.Height != h)
                {
                    proj.Video.Width = w;
                    proj.Video.Height = h;
                    notes.Add("Project frame size set to " + w + "x" + h + ".");
                }
            }
            double W = proj.Video.Width, H = proj.Video.Height;
            Plan plan = MakePlan(s, W, H);

            // When is the facecam showing? (union of unmuted clips on the cam track)
            List<double[]> camSpans = new List<double[]>();
            int camClips = 0, skipped = 0;
            if (camTrack != null)
            {
                foreach (TrackEvent te in camTrack.Events)
                {
                    VideoEvent ve = te as VideoEvent;
                    if (ve == null || ve.Mute) continue;
                    camSpans.Add(new double[] { Sec(ve.Start), Sec(ve.End) });
                    if (ApplyCamCrop(ve, plan.CamSlot.Aspect, s)) camClips++;
                    else skipped++;
                }
                camSpans = Merge(camSpans, tol);
                SetStaticMotion(proj, camTrack, plan.CamSlot.Aspect, plan.CamSlot, W, H);

                foreach (VideoTrack gt in gameTracks)
                    if (gt.Index < camTrack.Index)
                    {
                        notes.Add("Track " + (gt.Index + 1) + " is above the facecam track, so it will cover the cam. " +
                                  "Drag the facecam track to the top.");
                        break;
                    }
            }

            int gameClips = 0;
            if (plan.TouchGameplay)
            {
                List<double> changes = ChangePoints(camSpans);
                foreach (VideoTrack gt in gameTracks)
                {
                    foreach (TrackEvent te in gt.Events)
                    {
                        VideoEvent ve = te as VideoEvent;
                        if (ve == null) continue;
                        if (ApplyGameCrop(proj, ve, plan, s.FillGameplay, camSpans, changes, tol)) gameClips++;
                        else skipped++;
                    }
                    SetGameMotion(proj, gt, plan, s.FillGameplay, camSpans, changes, W, H, tol);
                }
            }

            StringBuilder msg = new StringBuilder();
            msg.Append("Layout done.\n\n");
            if (camTrack != null)
                msg.Append("Facecam: " + camClips + " clip(s) framed, showing for " + FormatSecs(Total(camSpans)) + ".\n");
            else
                msg.Append("No facecam: gameplay is full screen.\n");
            if (plan.TouchGameplay)
                msg.Append("Gameplay: " + gameClips + " clip(s) on " + gameTracks.Count + " track(s) " +
                           (s.FillGameplay ? "cropped to fill" : "fitted") + " their slot.\n");
            else
                msg.Append("Gameplay left as it was (full screen under the corner cam).\n");
            if (skipped > 0)
                msg.Append(skipped + " clip(s) skipped (no video, or rotated Pan/Crop).\n");
            foreach (string n in notes) msg.Append("\n" + n);
            msg.Append("\n\nTip: run Face Track 9x16 on a facecam clip to keep the crop on your face.");
            MessageBox.Show(msg.ToString(), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    // ------------------------------------------------------------ facecam

    // Reshape every Pan/Crop keyframe to the slot's aspect around its own centre,
    // so earlier framing (and any Face Track motion) is kept.
    static bool ApplyCamCrop(VideoEvent ev, double aspect, Settings s)
    {
        Size src;
        if (!SourceSize(ev, out src)) return false;
        VideoMotionKeyframes kfs = ev.VideoMotion.Keyframes;
        foreach (VideoMotionKeyframe k in kfs)
            if (Math.Abs(k.Rotation) > 0.001) return false;

        Box full = FitAspect(aspect, src.Width, src.Height);
        double zoom = Math.Max(1.0, (double)s.CamZoom / 100.0);
        foreach (VideoMotionKeyframe k in kfs)
        {
            Box cur = BoundsBox(k.Bounds);
            bool isFull = cur.W >= src.Width - 1 && cur.H >= src.Height - 1;
            double h;
            if (s.KeepCamZoom && !isFull)
                h = cur.H;                       // keep how far you had zoomed in
            else
                h = full.H / zoom;
            double w = h * aspect;
            if (w > full.W) { w = full.W; h = w / aspect; }
            if (h > full.H) { h = full.H; w = h * aspect; }
            double cx = isFull ? src.Width / 2.0 : cur.Cx;
            double cy = isFull ? src.Height / 2.0 : cur.Cy;
            SetWindow(k, Clamp(cx, w / 2, src.Width - w / 2), Clamp(cy, h / 2, src.Height - h / 2), w, h);
        }
        ev.MaintainAspectRatio = true;
        return true;
    }

    // ------------------------------------------------------------ gameplay

    static bool ApplyGameCrop(Project proj, VideoEvent ev, Plan plan, bool fill,
                              List<double[]> camSpans, List<double> changes, double tol)
    {
        Size src;
        if (!SourceSize(ev, out src)) return false;
        VideoMotionKeyframes kfs = ev.VideoMotion.Keyframes;
        VideoMotionKeyframe first = kfs[0];
        if (Math.Abs(first.Rotation) > 0.001) return false;

        // Keep the centre of any framing you already had.
        Box cur = BoundsBox(first.Bounds);
        bool isFull = cur.W >= src.Width - 1 && cur.H >= src.Height - 1;
        double cx = isFull ? src.Width / 2.0 : cur.Cx;
        double cy = isFull ? src.Height / 2.0 : cur.Cy;

        kfs.Clear();
        if (kfs.Count == 0) kfs.Add(NewKeyframe(proj, 0));
        first = kfs[0];
        ev.MaintainAspectRatio = true;

        double start = Sec(ev.Start), end = Sec(ev.End);
        List<double> times = new List<double>();
        times.Add(start);
        foreach (double c in changes)
            if (c > start + tol && c < end - tol) times.Add(c);

        for (int i = 0; i < times.Count; i++)
        {
            bool cam = CamAt(camSpans, times[i] + tol);
            Box slot = cam ? plan.GameWithCam : plan.GameNoCam;
            double w = src.Width, h = src.Height;
            if (fill)
            {
                Box b = FitAspect(slot.Aspect, src.Width, src.Height);
                w = b.W; h = b.H;
            }
            VideoMotionKeyframe k = i == 0 ? first : NewKeyframe(proj, times[i] - start);
            if (i > 0) kfs.Add(k);
            SetWindow(k, Clamp(cx, w / 2, src.Width - w / 2), Clamp(cy, h / 2, src.Height - h / 2), w, h);
            k.Type = VideoKeyframeType.Hold;
        }
        return true;
    }

    // Gameplay track motion switches between the two slots with hold keyframes.
    static void SetGameMotion(Project proj, VideoTrack track, Plan plan, bool fill,
                              List<double[]> camSpans, List<double> changes, double W, double H, double tol)
    {
        // In fit mode the picture keeps the footage's shape; use the most common one.
        double srcAspect = CommonAspect(track, W / H);
        TrackMotionKeyframe first = ResetMotion(track);
        List<double> times = new List<double>();
        times.Add(0);
        foreach (double c in changes) if (c > tol) times.Add(c);

        for (int i = 0; i < times.Count; i++)
        {
            bool cam = CamAt(camSpans, times[i] + tol);
            Box slot = cam ? plan.GameWithCam : plan.GameNoCam;
            TrackMotionKeyframe k = i == 0 ? first : track.TrackMotion.InsertMotionKeyframe(TC(times[i]));
            SetMotion(k, fill ? slot.Aspect : srcAspect, slot, W, H);
            k.Type = VideoKeyframeType.Hold;
        }
    }

    static void SetStaticMotion(Project proj, VideoTrack track, double cropAspect, Box slot, double W, double H)
    {
        TrackMotionKeyframe k = ResetMotion(track);
        SetMotion(k, cropAspect, slot, W, H);
    }

    static TrackMotionKeyframe ResetMotion(VideoTrack track)
    {
        TrackMotionKeyframes mk = track.TrackMotion.MotionKeyframes;
        mk.Clear();
        if (mk.Count == 0 || mk[0].Position.ToMilliseconds() > 0.5)
            return track.TrackMotion.InsertMotionKeyframe(TC(0));
        return mk[0];
    }

    static void SetMotion(TrackMotionKeyframe k, double cropAspect, Box slot, double W, double H)
    {
        double x, y, w, h;
        SlotMotion(cropAspect, slot, W, H, out x, out y, out w, out h);
        k.PositionX = x;
        k.PositionY = y;
        k.Width = w;
        k.Height = h;
    }

    static double CommonAspect(VideoTrack track, double fallback)
    {
        Dictionary<long, int> counts = new Dictionary<long, int>();
        long best = 0; int bestN = 0;
        foreach (TrackEvent te in track.Events)
        {
            Size sz;
            VideoEvent ve = te as VideoEvent;
            if (ve == null || !SourceSize(ve, out sz)) continue;
            long key = (long)Math.Round(1000.0 * sz.Width / sz.Height);
            int n;
            counts.TryGetValue(key, out n);
            counts[key] = ++n;
            if (n > bestN) { bestN = n; best = key; }
        }
        return bestN > 0 ? best / 1000.0 : fallback;
    }

    // ------------------------------------------------------------ time spans

    static List<double[]> Merge(List<double[]> spans, double tol)
    {
        spans.Sort((a, b) => a[0].CompareTo(b[0]));
        List<double[]> outp = new List<double[]>();
        foreach (double[] s in spans)
        {
            if (outp.Count > 0 && s[0] <= outp[outp.Count - 1][1] + tol)
                outp[outp.Count - 1][1] = Math.Max(outp[outp.Count - 1][1], s[1]);
            else
                outp.Add(new double[] { s[0], s[1] });
        }
        return outp;
    }

    static List<double> ChangePoints(List<double[]> spans)
    {
        List<double> c = new List<double>();
        foreach (double[] s in spans) { c.Add(s[0]); c.Add(s[1]); }
        return c;
    }

    static bool CamAt(List<double[]> spans, double t)
    {
        foreach (double[] s in spans)
            if (t >= s[0] && t < s[1]) return true;
        return false;
    }

    static double Total(List<double[]> spans)
    {
        double t = 0;
        foreach (double[] s in spans) t += s[1] - s[0];
        return t;
    }

    static string FormatSecs(double s)
    {
        TimeSpan ts = TimeSpan.FromSeconds(s);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }

    // ------------------------------------------------------------ VEGAS helpers

    static double Sec(Timecode t) { return t.ToMilliseconds() / 1000.0; }
    static Timecode TC(double seconds) { return Timecode.FromMilliseconds(seconds * 1000.0); }
    static double Clamp(double v, double lo, double hi) { return lo > hi ? (lo + hi) / 2 : Math.Max(lo, Math.Min(hi, v)); }

    static bool SourceSize(VideoEvent ev, out Size size)
    {
        size = Size.Empty;
        Take take = ev.ActiveTake;
        VideoStream vs = take == null ? null : take.MediaStream as VideoStream;
        if (vs == null || vs.Width <= 0 || vs.Height <= 0) return false;
        size = new Size(vs.Width, vs.Height);
        return true;
    }

    static Box BoundsBox(VideoMotionBounds b)
    {
        double w = Dist(b.TopLeft, b.TopRight), h = Dist(b.TopLeft, b.BottomLeft);
        double cx = (b.TopLeft.X + b.TopRight.X + b.BottomRight.X + b.BottomLeft.X) / 4.0;
        double cy = (b.TopLeft.Y + b.TopRight.Y + b.BottomRight.Y + b.BottomLeft.Y) / 4.0;
        return new Box(cx - w / 2, cy - h / 2, w, h);
    }

    static double Dist(VideoMotionVertex a, VideoMotionVertex b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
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

    // Constructors changed across VEGAS versions (newer ones take the Project).
    static IDisposable MakeUndo(Project project)
    {
        Type t = typeof(UndoBlock);
        if (t.GetConstructor(new Type[] { typeof(Project), typeof(string) }) != null)
            return (IDisposable)Activator.CreateInstance(t, project, ToolName);
        return (IDisposable)Activator.CreateInstance(t, ToolName);
    }

    static VideoMotionKeyframe NewKeyframe(Project project, double seconds)
    {
        Timecode pos = TC(seconds);
        Type t = typeof(VideoMotionKeyframe);
        if (t.GetConstructor(new Type[] { typeof(Project), typeof(Timecode) }) != null)
            return (VideoMotionKeyframe)Activator.CreateInstance(t, project, pos);
        return (VideoMotionKeyframe)Activator.CreateInstance(t, pos);
    }

    // ------------------------------------------------------------ settings

    internal class Settings
    {
        public LayoutKind Layout = LayoutKind.Stack;
        public int Position = 0;            // meaning depends on layout
        public decimal CornerSize = 28, SplitSize = 35, StackSize = 40;
        public int Shape = 0;               // corner box shape
        public decimal Margin = 30;
        public bool FillGameplay = true;
        public bool KeepCamZoom = true;
        public decimal CamZoom = 100;
        public bool SetProjectSize = true;
        public string CamTrackName = "";

        public decimal Size
        {
            get { return Layout == LayoutKind.Corner ? CornerSize : Layout == LayoutKind.Split ? SplitSize : StackSize; }
        }

        static string Dir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                "BennysVegasTools\\FacecamLayout");
        }

        static string FilePath() { return Path.Combine(Dir(), "settings.ini"); }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(FilePath())) return s;
                foreach (string line in File.ReadAllLines(FilePath()))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    decimal d;
                    bool isNum = decimal.TryParse(v, NumberStyles.Float, Inv, out d);
                    switch (k)
                    {
                        case "Layout": if (isNum && d >= 0 && d <= 2) s.Layout = (LayoutKind)(int)d; break;
                        case "Position": if (isNum) s.Position = (int)d; break;
                        case "CornerSize": if (isNum) s.CornerSize = d; break;
                        case "SplitSize": if (isNum) s.SplitSize = d; break;
                        case "StackSize": if (isNum) s.StackSize = d; break;
                        case "Shape": if (isNum) s.Shape = (int)d; break;
                        case "Margin": if (isNum) s.Margin = d; break;
                        case "FillGameplay": s.FillGameplay = v == "1"; break;
                        case "KeepCamZoom": s.KeepCamZoom = v == "1"; break;
                        case "CamZoom": if (isNum) s.CamZoom = d; break;
                        case "SetProjectSize": s.SetProjectSize = v == "1"; break;
                        case "CamTrackName": s.CamTrackName = v; break;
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
                Directory.CreateDirectory(Dir());
                File.WriteAllText(FilePath(), string.Format(Inv,
                    "Layout={0}\r\nPosition={1}\r\nCornerSize={2}\r\nSplitSize={3}\r\nStackSize={4}\r\n" +
                    "Shape={5}\r\nMargin={6}\r\nFillGameplay={7}\r\nKeepCamZoom={8}\r\nCamZoom={9}\r\n" +
                    "SetProjectSize={10}\r\nCamTrackName={11}\r\n",
                    (int)Layout, Position, CornerSize, SplitSize, StackSize, Shape, Margin,
                    FillGameplay ? 1 : 0, KeepCamZoom ? 1 : 0, CamZoom, SetProjectSize ? 1 : 0,
                    (CamTrackName ?? "").Replace("\r", " ").Replace("\n", " ")));
            }
            catch { }
        }
    }

    // ------------------------------------------------------------ dialog

    internal class LayoutForm : Form
    {
        readonly Settings s;
        readonly List<VideoTrack> tracks;
        readonly int projW, projH;
        readonly ComboBox camCombo, layoutCombo, posCombo, shapeCombo, gameMode;
        readonly CheckedListBox gameList;
        readonly NumericUpDown size, margin, zoom;
        readonly CheckBox keepZoom, setSize;
        readonly Label sizeLabel, shapeLabel, marginLabel;
        bool loading;

        public VideoTrack CamTrack;
        public List<VideoTrack> GameTracks = new List<VideoTrack>();

        public LayoutForm(Settings settings, List<VideoTrack> videoTracks, int w, int h)
        {
            s = settings; tracks = videoTracks; projW = w; projH = h;
            Text = ToolName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(420, 500);

            int y = 12;
            Controls.Add(new Label { Text = "Facecam track", Left = 12, Top = y + 3, Width = 130 });
            camCombo = new ComboBox { Left = 150, Top = y, Width = 258, DropDownStyle = ComboBoxStyle.DropDownList };
            camCombo.Items.Add("(none: this video has no facecam)");
            foreach (VideoTrack t in tracks) camCombo.Items.Add(TrackLabel(t));
            Controls.Add(camCombo);
            y += 32;

            Controls.Add(new Label { Text = "Gameplay / other angles", Left = 12, Top = y + 3, Width = 135 });
            gameList = new CheckedListBox { Left = 150, Top = y, Width = 258, Height = 84, CheckOnClick = true };
            foreach (VideoTrack t in tracks) gameList.Items.Add(TrackLabel(t));
            Controls.Add(gameList);
            y += 94;

            Controls.Add(new Label { Text = "Layout", Left = 12, Top = y + 3, Width = 130 });
            layoutCombo = new ComboBox { Left = 150, Top = y, Width = 258, DropDownStyle = ComboBoxStyle.DropDownList };
            layoutCombo.Items.AddRange(new object[] { "Corner cam (16:9)", "Side split (16:9)", "Vertical stack (9:16)" });
            Controls.Add(layoutCombo);
            y += 32;

            Controls.Add(new Label { Text = "Cam position", Left = 12, Top = y + 3, Width = 130 });
            posCombo = new ComboBox { Left = 150, Top = y, Width = 160, DropDownStyle = ComboBoxStyle.DropDownList };
            Controls.Add(posCombo);
            y += 32;

            sizeLabel = new Label { Left = 12, Top = y + 3, Width = 200 };
            Controls.Add(sizeLabel);
            size = new NumericUpDown { Left = 318, Top = y, Width = 90, Minimum = 10, Maximum = 70 };
            Controls.Add(size);
            y += 32;

            shapeLabel = new Label { Text = "Cam box shape", Left = 12, Top = y + 3, Width = 130 };
            shapeCombo = new ComboBox { Left = 318, Top = y, Width = 90, DropDownStyle = ComboBoxStyle.DropDownList };
            shapeCombo.Items.AddRange(Shapes);
            Controls.Add(shapeLabel); Controls.Add(shapeCombo);
            y += 32;

            marginLabel = new Label { Text = "Gap from edge (pixels)", Left = 12, Top = y + 3, Width = 200 };
            margin = new NumericUpDown { Left = 318, Top = y, Width = 90, Minimum = 0, Maximum = 400 };
            Controls.Add(marginLabel); Controls.Add(margin);
            y += 32;

            Controls.Add(new Label { Text = "Gameplay in its slot", Left = 12, Top = y + 3, Width = 200 });
            gameMode = new ComboBox { Left = 238, Top = y, Width = 170, DropDownStyle = ComboBoxStyle.DropDownList };
            gameMode.Items.AddRange(new object[] { "Fill (crop the sides)", "Fit (show it all)" });
            Controls.Add(gameMode);
            y += 32;

            keepZoom = new CheckBox { Text = "Keep my facecam zoom if I already cropped it", Left = 12, Top = y, Width = 396 };
            Controls.Add(keepZoom);
            y += 28;
            Controls.Add(new Label { Text = "Otherwise zoom the facecam in (%)", Left = 12, Top = y + 3, Width = 250 });
            zoom = new NumericUpDown { Left = 318, Top = y, Width = 90, Minimum = 100, Maximum = 400, Increment = 10 };
            Controls.Add(zoom);
            y += 32;

            setSize = new CheckBox { Left = 12, Top = y, Width = 396 };
            Controls.Add(setSize);

            Button ok = new Button { Text = "Build layout", DialogResult = DialogResult.OK, Left = 222, Top = 460, Width = 100 };
            Button cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 328, Top = 460, Width = 80 };
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;

            // initial values
            loading = true;
            int camIdx = GuessCamTrack();
            camCombo.SelectedIndex = camIdx;
            for (int i = 0; i < tracks.Count; i++) gameList.SetItemChecked(i, i + 1 != camIdx);
            layoutCombo.SelectedIndex = (int)s.Layout;
            FillPositions();
            posCombo.SelectedIndex = Math.Max(0, Math.Min(posCombo.Items.Count - 1, s.Position));
            size.Value = Math.Max(size.Minimum, Math.Min(size.Maximum, s.Size));
            shapeCombo.SelectedIndex = Math.Max(0, Math.Min(Shapes.Length - 1, s.Shape));
            margin.Value = Math.Max(margin.Minimum, Math.Min(margin.Maximum, s.Margin));
            gameMode.SelectedIndex = s.FillGameplay ? 0 : 1;
            keepZoom.Checked = s.KeepCamZoom;
            zoom.Value = Math.Max(zoom.Minimum, Math.Min(zoom.Maximum, s.CamZoom));
            setSize.Checked = s.SetProjectSize;
            loading = false;
            UpdateVisibility();

            camCombo.SelectedIndexChanged += delegate
            {
                // Keep the cam track out of the gameplay list.
                int ci = camCombo.SelectedIndex;
                for (int i = 0; i < tracks.Count; i++)
                    if (i + 1 == ci) gameList.SetItemChecked(i, false);
            };
            layoutCombo.SelectedIndexChanged += delegate
            {
                if (loading) return;
                StoreSize();
                s.Layout = (LayoutKind)layoutCombo.SelectedIndex;
                FillPositions();
                posCombo.SelectedIndex = 0;
                size.Value = Math.Max(size.Minimum, Math.Min(size.Maximum, s.Size));
                UpdateVisibility();
            };
            ok.Click += delegate
            {
                StoreSize();
                s.Layout = (LayoutKind)layoutCombo.SelectedIndex;
                s.Position = posCombo.SelectedIndex;
                s.Shape = shapeCombo.SelectedIndex;
                s.Margin = margin.Value;
                s.FillGameplay = gameMode.SelectedIndex == 0;
                s.KeepCamZoom = keepZoom.Checked;
                s.CamZoom = zoom.Value;
                s.SetProjectSize = setSize.Checked;
                int ci = camCombo.SelectedIndex;
                CamTrack = ci > 0 ? tracks[ci - 1] : null;
                s.CamTrackName = CamTrack == null ? "" : CamTrack.Name ?? "";
                GameTracks.Clear();
                for (int i = 0; i < tracks.Count; i++)
                    if (gameList.GetItemChecked(i) && tracks[i] != CamTrack) GameTracks.Add(tracks[i]);
            };
        }

        void StoreSize()
        {
            switch (s.Layout)
            {
                case LayoutKind.Corner: s.CornerSize = size.Value; break;
                case LayoutKind.Split: s.SplitSize = size.Value; break;
                default: s.StackSize = size.Value; break;
            }
        }

        void FillPositions()
        {
            posCombo.Items.Clear();
            switch ((LayoutKind)layoutCombo.SelectedIndex)
            {
                case LayoutKind.Corner:
                    posCombo.Items.AddRange(new object[] { "Top left", "Top right", "Bottom left", "Bottom right" });
                    break;
                case LayoutKind.Split:
                    posCombo.Items.AddRange(new object[] { "Left", "Right" });
                    break;
                default:
                    posCombo.Items.AddRange(new object[] { "Top", "Bottom" });
                    break;
            }
        }

        void UpdateVisibility()
        {
            LayoutKind k = (LayoutKind)layoutCombo.SelectedIndex;
            bool corner = k == LayoutKind.Corner;
            shapeLabel.Enabled = shapeCombo.Enabled = corner;
            marginLabel.Enabled = margin.Enabled = corner;
            gameMode.Enabled = !corner;
            sizeLabel.Text = corner ? "Cam width (% of frame width)"
                           : k == LayoutKind.Split ? "Cam column width (% of frame)"
                           : "Cam height (% of frame height)";
            bool vertical = k == LayoutKind.Stack;
            string target = vertical ? "1080x1920" : "1920x1080";
            bool mismatch = vertical ? projW > projH : projH > projW;
            setSize.Text = "Set project to " + target + (mismatch ? "  (it is " + projW + "x" + projH + " now)" : "");
        }

        int GuessCamTrack()
        {
            for (int i = 0; i < tracks.Count; i++)
                if (!string.IsNullOrEmpty(s.CamTrackName) && tracks[i].Name == s.CamTrackName) return i + 1;
            for (int i = 0; i < tracks.Count; i++)
            {
                string n = (tracks[i].Name ?? "").ToLowerInvariant();
                if (n.Contains("cam") || n.Contains("face")) return i + 1;
            }
            return 0;
        }

        static string TrackLabel(VideoTrack t)
        {
            string n = string.IsNullOrEmpty(t.Name) ? "(no name)" : t.Name;
            return "Track " + (t.Index + 1) + ": " + n;
        }
    }
}
