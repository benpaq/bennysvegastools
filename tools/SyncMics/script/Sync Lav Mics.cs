/**
 * Sync Lav Mics.cs  (Benny's VEGAS Tools)
 *
 * Lines up two or more microphones recorded at the same time (usually two lav
 * mics close to each other) so they sound clean when both are playing,
 * instead of hollow / phasey / "comb filtered".
 *
 * HOW TO USE
 *   1. Put each mic on its own audio track, roughly lined up (within the
 *      search range, 5 s by default).
 *   2. Select the mic events you want synced (at least one on each of two
 *      tracks). The reference track never moves; every other track is
 *      lined up to it.
 *   3. Tools > Scripting > Sync Lav Mics.
 *
 * WHAT IT DOES (per mic event, against the reference mic it overlaps)
 *   - Finds the exact offset between the two recordings (cross-correlation,
 *     accurate to a fraction of a sample) and slips the event's audio to
 *     match. Event positions on the timeline don't change, so anything
 *     grouped with them stays where it is.
 *   - Drift: recorders with separate clocks run at very slightly different
 *     speeds, so a take that's in sync at the start is milliseconds off an
 *     hour later. The script measures the offset all through the take and
 *     corrects the speed with the event's playback rate (resample, no
 *     time-stretch artefacts).
 *   - Polarity: if one mic is wired/recorded upside-down (summing cancels
 *     instead of adds), it turns on that event's Invert Phase.
 *   - Two talkers: when each person wears their own lav, your voice reaches
 *     the other person's lav a few milliseconds late (sound travels ~34 cm per
 *     millisecond). No single offset fixes that for both people. If the
 *     script finds this, it splits the synced mic's event at quiet moments
 *     between turns and lines up each part to whoever is talking, so the
 *     bleed adds up cleanly instead of phasing.
 *
 * Audio is read straight from the source files (WAV natively, anything else
 * with the ffmpeg bundled with Auto Switch Multicam), never rendered.
 * Everything is one undo step (Edit > Undo).
 */

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using ScriptPortal.Vegas;

public class EntryPoint
{
    private const string Title = "Sync Lav Mics";
    internal const int SR = 16000;            // analysis sample rate

    // ===================================================================
    // Settings
    // ===================================================================
    internal sealed class Options
    {
        public double SearchSeconds = 5.0;
        public bool FixDrift = true;
        public bool FixPolarity = true;
        public bool PerTalker = true;
        public string ReferenceTrackName = "";

        static string FilePath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "BennysVegasTools", "SyncMics", "settings.txt");
        }

        public static Options Load()
        {
            var o = new Options();
            try
            {
                if (!File.Exists(FilePath())) return o;
                foreach (string line in File.ReadAllLines(FilePath()))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    double d;
                    if (k == "search" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) o.SearchSeconds = d;
                    else if (k == "drift") o.FixDrift = v == "1";
                    else if (k == "polarity") o.FixPolarity = v == "1";
                    else if (k == "pertalker") o.PerTalker = v == "1";
                }
            }
            catch (Exception) { }
            return o;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath()));
                File.WriteAllLines(FilePath(), new string[] {
                    "search=" + SearchSeconds.ToString(CultureInfo.InvariantCulture),
                    "drift=" + (FixDrift ? "1" : "0"),
                    "polarity=" + (FixPolarity ? "1" : "0"),
                    "pertalker=" + (PerTalker ? "1" : "0") });
            }
            catch (Exception) { }
        }
    }

    // ===================================================================
    // Entry
    // ===================================================================
    public void FromVegas(Vegas vegas)
    {
        try { Run(vegas); }
        catch (Exception ex)
        {
            MessageBox.Show("Something went wrong:\n\n" + ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void Run(Vegas vegas)
    {
        var tracks = new List<Track>();
        var byTrack = new Dictionary<Track, List<AudioEvent>>();
        foreach (Track t in vegas.Project.Tracks)
        {
            if (!t.IsAudio()) continue;
            foreach (TrackEvent te in t.Events)
            {
                AudioEvent ae = te as AudioEvent;
                if (ae == null || !ae.Selected) continue;
                if (!byTrack.ContainsKey(t)) { byTrack[t] = new List<AudioEvent>(); tracks.Add(t); }
                byTrack[t].Add(ae);
            }
        }
        if (tracks.Count < 2)
        {
            MessageBox.Show("Select the mic events to sync: at least one audio event on each of two (or more) tracks.\n\n" +
                "The reference track stays put and the others are lined up to it.", Title,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Options opt = Options.Load();
        Track refTrack;
        if (!ShowDialog(tracks, opt, out refTrack)) return;
        opt.Save();

        string ffmpeg = FindFfmpeg();
        var report = new StringBuilder();
        var plans = new List<KeyValuePair<AudioEvent, Plan>>();

        using (var prog = new ProgressForm(Title))
        {
            prog.Show();
            int total = 0, done = 0;
            foreach (Track t in tracks) if (t != refTrack) total += byTrack[t].Count;

            foreach (Track t in tracks)
            {
                if (t == refTrack) continue;
                foreach (AudioEvent b in byTrack[t])
                {
                    string label = TrackLabel(t) + " @ " + FormatTime(b.Start);
                    prog.SetText("Analysing " + label + " (" + (done + 1) + " of " + total + ")");
                    AudioEvent a = BestOverlap(byTrack[refTrack], b, opt.SearchSeconds);
                    if (a == null)
                    {
                        report.AppendLine(label + ": skipped, no selected event on " + TrackLabel(refTrack) + " overlaps it.");
                    }
                    else
                    {
                        try
                        {
                            Plan p = Analyse(a, b, opt, ffmpeg, prog, done, total);
                            plans.Add(new KeyValuePair<AudioEvent, Plan>(b, p));
                            report.AppendLine(label + ": " + p.Summary);
                        }
                        catch (Exception ex)
                        {
                            report.AppendLine(label + ": not synced. " + ex.Message);
                        }
                    }
                    done++;
                }
            }
        }

        int applied = 0;
        if (plans.Count > 0)
        {
            using (new UndoBlock(Title))
            {
                foreach (var kv in plans)
                {
                    string warn = Apply(kv.Key, kv.Value);
                    if (warn != null) report.AppendLine("  Note: " + warn);
                    applied++;
                }
            }
            try { vegas.UpdateUI(); } catch (Exception) { }
        }

        MessageBox.Show((applied > 0 ? "Synced " + applied + " event" + (applied == 1 ? "" : "s") + " to " + TrackLabel(refTrack) + ".\n\n"
                                     : "Nothing was changed.\n\n") + report.ToString().TrimEnd() +
                        (applied > 0 ? "\n\nEdit > Undo puts everything back." : ""),
            Title, MessageBoxButtons.OK, applied > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private static string TrackLabel(Track t)
    {
        string n = null;
        try { n = t.Name; } catch (Exception) { }
        return string.IsNullOrEmpty(n) ? "track " + (t.Index + 1) : "\"" + n + "\"";
    }

    private static string FormatTime(Timecode tc)
    {
        double s = tc.ToMilliseconds() / 1000.0;
        int h = (int)(s / 3600), m = (int)(s / 60) % 60;
        double sec = s - h * 3600 - m * 60;
        return (h > 0 ? h + ":" + m.ToString("00") : m.ToString()) + ":" + sec.ToString("00.0", CultureInfo.InvariantCulture);
    }

    private static double Sec(Timecode t) { return t.ToMilliseconds() / 1000.0; }
    private static Timecode Tc(double sec) { return Timecode.FromMilliseconds(sec * 1000.0); }

    private static AudioEvent BestOverlap(List<AudioEvent> refs, AudioEvent b, double slack)
    {
        AudioEvent best = null;
        double bestOv = 0;
        double bs = Sec(b.Start) - slack, be = Sec(b.Start) + Sec(b.Length) + slack;
        foreach (AudioEvent a in refs)
        {
            double ov = Math.Min(be, Sec(a.Start) + Sec(a.Length)) - Math.Max(bs, Sec(a.Start));
            if (ov > bestOv) { bestOv = ov; best = a; }
        }
        return best;
    }

    // ===================================================================
    // Per-event analysis -> Plan (all in media time, so it's independent of
    // where the events currently sit)
    // ===================================================================

    // B's media time b that matches the reference's media time a is
    //   b = c + (1 + s) * (a - A0)        (c = cA or cB per talker segment)
    internal sealed class Plan
    {
        public double A0;              // reference media time the model is anchored at
        public double Slope;           // s (drift); 0 when not corrected
        public double C;               // single-offset intercept
        public bool Invert;            // B's final Invert Phase state
        public List<Segment> Segments; // null = single offset over the whole event
        public string Summary;
        // reference event mapping timeline <-> reference media
        public double RefStart, RefOffset, RefRate;
    }

    internal sealed class Segment
    {
        public double AStart, AEnd;    // reference media time
        public double C;
        public int Talker;             // 0 = reference mic's person, 1 = other
    }

    private Plan Analyse(AudioEvent a, AudioEvent b, Options opt, string ffmpeg, ProgressForm prog, int done, int total)
    {
        SourceInfo sa = Source(a, ffmpeg), sb = Source(b, ffmpeg);
        double as_ = Sec(a.Start), ae = as_ + Sec(a.Length), aOff = Sec(a.ActiveTake.Offset), rA = a.PlaybackRate;
        double bs = Sec(b.Start), be = bs + Sec(b.Length), bOff = Sec(b.ActiveTake.Offset), rB = b.PlaybackRate;
        if (rA <= 0) rA = 1; if (rB <= 0) rB = 1;

        double t0 = Math.Max(as_, bs), t1 = Math.Min(ae, be);
        if (t1 - t0 < 5.0) throw new Exception("it overlaps the reference mic by less than 5 seconds.");

        double aFrom = aOff + (t0 - as_) * rA, aTo = aOff + (t1 - as_) * rA;
        // where B's media currently sits for those reference times
        double g0 = bOff + (t0 - bs) * rB, gr = rB / rA;
        double margin = opt.SearchSeconds + 1.0 + 0.0003 * (aTo - aFrom);

        if (prog != null) prog.SetSub("Reading audio...");
        Sig A = ReadAudio(sa, aFrom, aTo - aFrom, ffmpeg);
        Sig B = ReadAudio(sb, g0 - margin, (aTo - aFrom) * gr + 2 * margin, ffmpeg);

        var res = Aligner.Analyse(A, B, aFrom, aTo, g0, gr, opt.SearchSeconds, opt.FixDrift, opt.PerTalker,
            delegate (double f) { if (prog != null) prog.SetSub("Measuring... " + (int)(f * 100) + "%"); });

        var plan = new Plan
        {
            A0 = res.A0, Slope = res.Slope, C = res.C, Segments = res.Segments,
            RefStart = as_, RefOffset = aOff, RefRate = rA
        };

        // the files' measured polarity relation is fixed; the events' Invert
        // Phase switches must differ exactly when the files are inverted
        plan.Invert = opt.FixPolarity ? (GetInvert(a) ^ res.Inverted) : GetInvert(b);

        double movedMs = ((bOff + (t0 - bs) * rB) - (aFrom + res.C)) * 1000.0;
        var sum = new StringBuilder();
        sum.AppendFormat(CultureInfo.InvariantCulture, "moved {0:0.00} ms {1}", Math.Abs(movedMs), movedMs >= 0 ? "later" : "earlier");
        if (res.Segments != null)
        {
            double gap = (res.CA - res.CB) * 1000.0;
            sum.AppendFormat(CultureInfo.InvariantCulture,
                "; two talkers found (each voice reaches the other lav about {0:0.00} ms late, ~{1:0} cm), lined up per talker with {2} cut{3} at quiet spots",
                Math.Abs(gap) / 2, Math.Abs(gap) / 2 * 34.3, Math.Max(0, res.Segments.Count - 1), res.Segments.Count == 2 ? "" : "s");
        }
        if (opt.FixDrift)
        {
            double driftMs = res.Slope * (aTo - aFrom) * 1000.0;
            if (res.Slope != 0)
                sum.AppendFormat(CultureInfo.InvariantCulture, "; drift {0:+0.0;-0.0} ppm ({1:0.0} ms over the take) corrected", res.Slope * 1e6, Math.Abs(driftMs));
            else sum.Append("; no drift");
        }
        if (res.Inverted) sum.Append(opt.FixPolarity ? "; polarity flipped" : "; polarity looks inverted (not changed)");
        sum.AppendFormat(CultureInfo.InvariantCulture, ". Locked on in {0} of {1} stretches, accuracy about {2:0.000} ms.",
            res.GoodWindows, res.TotalWindows, Math.Max(res.SpreadMs, 0.001));
        plan.Summary = sum.ToString();
        return plan;
    }

    private static bool GetInvert(AudioEvent e)
    {
        try
        {
            PropertyInfo p = e.GetType().GetProperty("InvertPhase");
            if (p != null) return (bool)p.GetValue(e, null);
        }
        catch (Exception) { }
        return false;
    }

    private static bool SetInvert(AudioEvent e, bool v)
    {
        try
        {
            PropertyInfo p = e.GetType().GetProperty("InvertPhase");
            if (p != null && p.CanWrite) { p.SetValue(e, v, null); return true; }
        }
        catch (Exception) { }
        return false;
    }

    // Resample-style rate change (no time stretch), so pitch moves by a
    // fraction of a cent and nothing is smeared.
    private static void SetResampleMethod(AudioEvent e)
    {
        try
        {
            PropertyInfo p = e.GetType().GetProperty("Method");
            if (p == null || !p.CanWrite || !p.PropertyType.IsEnum) return;
            foreach (string n in Enum.GetNames(p.PropertyType))
                if (n.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    p.SetValue(e, Enum.Parse(p.PropertyType, n), null);
                    return;
                }
        }
        catch (Exception) { }
    }

    // ===================================================================
    // Apply a plan to B (split at talker changes, slip, rate, polarity)
    // ===================================================================
    internal static string Apply(AudioEvent b, Plan p)
    {
        var warn = new List<string>();
        double rate = p.RefRate * (1 + p.Slope);
        double bs = Sec(b.Start), be = bs + Sec(b.Length);

        // timeline -> reference media
        Func<double, double> aOfT = delegate (double t) { return p.RefOffset + (t - p.RefStart) * p.RefRate; };
        Func<double, double> tOfA = delegate (double a) { return p.RefStart + (a - p.RefOffset) / p.RefRate; };

        var cuts = new List<double>();
        var cs = new List<double>();
        if (p.Segments == null) cs.Add(p.C);
        else
        {
            int first = -1;
            for (int i = 0; i < p.Segments.Count; i++)
            {
                double s0 = tOfA(p.Segments[i].AStart), s1 = tOfA(p.Segments[i].AEnd);
                if (i == p.Segments.Count - 1) s1 = double.MaxValue;
                if (i == 0) s0 = double.MinValue;
                if (s1 <= bs + 0.01 || s0 >= be - 0.01) continue;
                if (first < 0) { first = i; cs.Add(p.Segments[i].C); continue; }
                cuts.Add(s0);
                cs.Add(p.Segments[i].C);
            }
            if (cs.Count == 0) cs.Add(p.C);
        }

        // Split from the end so earlier cut positions stay valid on `b`.
        var pieces = new List<AudioEvent>();
        for (int i = cuts.Count - 1; i >= 0; i--)
        {
            TrackEvent right = b.Split(Tc(cuts[i] - Sec(b.Start)));
            pieces.Insert(0, (AudioEvent)right);
        }
        pieces.Insert(0, b);

        bool rateOk = true, invOk = true;
        for (int i = 0; i < pieces.Count; i++)
        {
            AudioEvent ev = pieces[i];
            double start = Sec(ev.Start), len = Sec(ev.Length), end = start + len;
            double c = cs[i];

            if (Math.Abs(rate - ev.PlaybackRate) > 1e-12)
            {
                SetResampleMethod(ev);
                try { ev.AdjustPlaybackRate(rate, false); } catch (Exception) { rateOk = false; }
                ev.Length = Tc(len);
                if (Math.Abs(ev.PlaybackRate - rate) * len > 0.0001) rateOk = false;
            }

            double off = p.A0 + c + (1 + p.Slope) * (aOfT(start) - p.A0);
            if (off < 0)
            {
                // B's recording starts later than this point: trim the event's head.
                double newStart = start - off / rate;
                if (newStart >= end - 0.001) { warn.Add("a part of this mic has no audio after syncing and was left as is."); continue; }
                ev.Start = Tc(newStart);
                ev.Length = Tc(end - newStart);
                off = 0;
            }
            ev.ActiveTake.Offset = Tc(off);
            if (GetInvert(ev) != p.Invert && !SetInvert(ev, p.Invert)) invOk = false;
        }
        if (!rateOk) warn.Add("VEGAS didn't take the exact playback rate for the drift fix, so the end of the take may be slightly off.");
        if (!invOk) warn.Add("couldn't set Invert Phase from the script; turn it on in the event's properties.");
        return warn.Count == 0 ? null : string.Join(" ", warn.ToArray());
    }

    // ===================================================================
    // Reading audio from the source files (mono, 16 kHz, 16-bit)
    // ===================================================================
    internal enum ChanPick { Mix, LeftOnly, RightOnly }

    internal sealed class SourceInfo
    {
        public string Path;
        public int AudioStreamIndex;
        public ChanPick Channels;
    }

    internal sealed class Sig
    {
        public short[] D;
        public double T0;            // media time (s) of D[0]
        public int Length { get { return D.Length; } }
    }

    private static SourceInfo Source(AudioEvent ae, string ffmpeg)
    {
        Take take = ae.ActiveTake;
        if (take == null || take.Media == null) throw new Exception("the event has no media.");
        Media media = take.Media;
        if (media.IsGenerated()) throw new Exception("the event uses generated media.");
        string path = media.FilePath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new Exception("its media file is missing or offline.");
        if (!IsWavFile(path) && ffmpeg == null)
            throw new Exception(System.IO.Path.GetFileName(path) + " isn't a WAV and ffmpeg wasn't found (it's installed with Auto Switch Multicam).");

        int audioIdx = 0, found = -1;
        foreach (MediaStream ms in media.Streams)
        {
            if (!(ms is AudioStream)) continue;
            if (ms == take.MediaStream) { found = audioIdx; break; }
            audioIdx++;
        }
        if (found < 0) found = GuessAudioStreamIndex(media, take.MediaStream);

        ChanPick pick;
        string remap = "None";
        try { remap = ae.Channels.ToString(); } catch (Exception) { }
        if (remap.IndexOf("DisableRight", StringComparison.OrdinalIgnoreCase) >= 0 ||
            remap.IndexOf("MuteRight", StringComparison.OrdinalIgnoreCase) >= 0) pick = ChanPick.LeftOnly;
        else if (remap.IndexOf("DisableLeft", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 remap.IndexOf("MuteLeft", StringComparison.OrdinalIgnoreCase) >= 0) pick = ChanPick.RightOnly;
        else pick = ChanPick.Mix;
        return new SourceInfo { Path = path, AudioStreamIndex = found, Channels = pick };
    }

    private static int GuessAudioStreamIndex(Media media, MediaStream wanted)
    {
        try
        {
            var prop = wanted.GetType().GetProperty("Index");
            if (prop == null) return 0;
            int wantedIdx = Convert.ToInt32(prop.GetValue(wanted, null));
            int audioIdx = 0;
            foreach (MediaStream ms in media.Streams)
            {
                if (!(ms is AudioStream)) continue;
                if (Convert.ToInt32(prop.GetValue(ms, null)) == wantedIdx) return audioIdx;
                audioIdx++;
            }
        }
        catch (Exception) { }
        return 0;
    }

    internal static bool IsWavFile(string path)
    {
        try
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length < 12) return false;
                var hdr = new byte[12];
                fs.Read(hdr, 0, 12);
                return hdr[0] == 'R' && hdr[1] == 'I' && hdr[2] == 'F' && hdr[3] == 'F' &&
                       hdr[8] == 'W' && hdr[9] == 'A' && hdr[10] == 'V' && hdr[11] == 'E';
            }
        }
        catch (Exception) { return false; }
    }

    internal static string FindFfmpeg()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BennysVegasTools");
        foreach (string sub in new string[] { "SyncMics", "AutoSwitchMulticam" })
        {
            string p = Path.Combine(Path.Combine(root, sub), "ffmpeg.exe");
            if (File.Exists(p)) return p;
        }
        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathVar.Split(Path.PathSeparator))
        {
            try
            {
                foreach (string name in new string[] { "ffmpeg.exe", "ffmpeg" })
                {
                    string p = Path.Combine(dir.Trim().Trim('"'), name);
                    if (File.Exists(p)) return p;
                }
            }
            catch (Exception) { }
        }
        return null;
    }

    // Reads [start, start+dur) of media time. Starts before 0 are padded with
    // silence so D[0] is always at media time `start`.
    internal static Sig ReadAudio(SourceInfo s, double start, double dur, string ffmpeg)
    {
        int pad = 0;
        if (start < 0) { pad = (int)Math.Round(-start * SR); dur += start; start = 0; }
        var buf = new ShortBuffer((int)Math.Min(int.MaxValue / 2, Math.Max(0, dur) * SR + SR + pad));
        for (int i = 0; i < pad; i++) buf.Add(0);
        if (dur > 0)
        {
            if (ffmpeg != null) ReadFfmpeg(s, start, dur, ffmpeg, buf);
            else ReadWav(s, start, dur, buf);
        }
        return new Sig { D = buf.ToArray(), T0 = start - pad / (double)SR };
    }

    internal sealed class ShortBuffer
    {
        short[] d; int n;
        public ShortBuffer(int cap) { d = new short[Math.Max(16, cap)]; }
        public void Add(short v)
        {
            if (n == d.Length) Array.Resize(ref d, d.Length * 2);
            d[n++] = v;
        }
        public short[] ToArray() { var r = new short[n]; Array.Copy(d, r, n); return r; }
    }

    private static void ReadFfmpeg(SourceInfo s, double start, double dur, string ffmpeg, ShortBuffer outBuf)
    {
        string chan = s.Channels == ChanPick.LeftOnly ? "-af pan=mono|c0=c0 "
                    : s.Channels == ChanPick.RightOnly ? "-af pan=mono|c0=c1 " : "-ac 1 ";
        string args = string.Format(CultureInfo.InvariantCulture,
            "-nostdin -v error -ss {0:0.######} -t {1:0.######} -i \"{2}\" -map 0:a:{3} -vn {4}-ar {5} -f s16le -",
            start, dur, s.Path, s.AudioStreamIndex, chan, SR);
        var psi = new System.Diagnostics.ProcessStartInfo(ffmpeg, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using (var proc = System.Diagnostics.Process.Start(psi))
        {
            var err = new StringBuilder();
            proc.ErrorDataReceived += delegate (object o, System.Diagnostics.DataReceivedEventArgs e)
            {
                if (e.Data != null) lock (err) { if (err.Length < 600) err.AppendLine(e.Data); }
            };
            proc.BeginErrorReadLine();
            Stream o2 = proc.StandardOutput.BaseStream;
            var buf = new byte[65536];
            int carry = 0;
            while (true)
            {
                int got = o2.Read(buf, carry, buf.Length - carry);
                if (got <= 0) break;
                int tot = carry + got, usable = tot - (tot % 2);
                for (int i = 0; i < usable; i += 2) outBuf.Add(BitConverter.ToInt16(buf, i));
                carry = tot - usable;
                if (carry > 0) buf[0] = buf[usable];
            }
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new Exception("ffmpeg couldn't read " + Path.GetFileName(s.Path) + ": " + err.ToString().Trim());
        }
    }

    // Native WAV reader (used when ffmpeg isn't available): decode, mix to
    // mono, and resample to 16 kHz with a windowed-sinc low-pass interpolator.
    private static void ReadWav(SourceInfo s, double start, double dur, ShortBuffer outBuf)
    {
        using (var fs = new FileStream(s.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
        {
            int channels, sr, bits, fmt; long dataStart, dataLen;
            ParseWavHeader(fs, out channels, out sr, out bits, out fmt, out dataStart, out dataLen);
            int bps = bits / 8, frameBytes = bps * channels;
            long totalFrames = dataLen / frameBytes;
            double ratio = sr / (double)SR;                   // input samples per output sample
            int half = (int)Math.Ceiling(12 * Math.Max(1.0, ratio));   // kernel half-width (input samples)
            double cutoff = 0.47 / Math.Max(1.0, ratio);       // cycles per input sample
            long first = (long)Math.Floor(start * sr) - half;
            long last = (long)Math.Ceiling((start + dur) * sr) + half;
            long n = last - first;
            if (n > int.MaxValue / 2) throw new Exception("this WAV is too long to read without ffmpeg.");
            var x = new float[n];
            int cFirst = 0, cLast = channels - 1;
            if (channels >= 2 && s.Channels == ChanPick.LeftOnly) cLast = 0;
            if (channels >= 2 && s.Channels == ChanPick.RightOnly) { cFirst = 1; cLast = 1; }
            double norm = 1.0 / (cLast - cFirst + 1);
            long from = Math.Max(0, first), to = Math.Min(totalFrames, last);
            if (to > from)
            {
                fs.Position = dataStart + from * frameBytes;
                var buf = new byte[16384 * frameBytes];
                long pos = from;
                while (pos < to)
                {
                    int want = (int)Math.Min(16384, to - pos);
                    int got = fs.Read(buf, 0, want * frameBytes) / frameBytes;
                    if (got <= 0) break;
                    for (int f = 0; f < got; f++)
                    {
                        double sum = 0;
                        for (int c = cFirst; c <= cLast; c++) sum += DecodeSample(buf, f * frameBytes + c * bps, bits, fmt);
                        x[pos - first + f] = (float)(sum * norm);
                    }
                    pos += got;
                }
            }
            // table of the windowed sinc, 512 phases per input sample
            const int Ph = 512;
            var table = new double[half * Ph + 2];
            for (int i = 0; i < table.Length; i++)
            {
                double t = i / (double)Ph;
                double sinc = t == 0 ? 1 : Math.Sin(2 * Math.PI * cutoff * t) / (2 * Math.PI * cutoff * t);
                double w = t >= half ? 0 : 0.5 + 0.5 * Math.Cos(Math.PI * t / half);
                table[i] = 2 * cutoff * sinc * w;
            }
            long outCount = (long)Math.Round(dur * SR);
            for (long j = 0; j < outCount; j++)
            {
                double xp = (start + j / (double)SR) * sr - first;   // position in x
                long ci = (long)Math.Floor(xp);
                double acc = 0;
                for (long k = ci - half + 1; k <= ci + half; k++)
                {
                    if (k < 0 || k >= n) continue;
                    double tt = Math.Abs(k - xp) * Ph;
                    int ti = (int)tt;
                    if (ti >= table.Length - 1) continue;
                    double fr = tt - ti;
                    acc += x[k] * (table[ti] + (table[ti + 1] - table[ti]) * fr);
                }
                int v = (int)Math.Round(acc * 32767.0);
                outBuf.Add((short)Math.Max(-32768, Math.Min(32767, v)));
            }
        }
    }

    private static void ParseWavHeader(FileStream fs, out int channels, out int sr, out int bits, out int fmt,
        out long dataStart, out long dataLen)
    {
        var br = new BinaryReader(fs);
        fs.Position = 12;
        channels = 0; sr = 0; bits = 0; fmt = 1; dataStart = -1; dataLen = 0;
        while (fs.Position + 8 <= fs.Length)
        {
            string id = new string(br.ReadChars(4));
            uint size = br.ReadUInt32();
            long start = fs.Position;
            if (id == "fmt ")
            {
                fmt = br.ReadUInt16();
                channels = br.ReadUInt16();
                sr = br.ReadInt32();
                br.ReadInt32(); br.ReadUInt16();
                bits = br.ReadUInt16();
                if (fmt == 0xFFFE && size >= 40) { br.ReadUInt16(); br.ReadUInt16(); br.ReadUInt32(); fmt = br.ReadUInt16(); }
            }
            else if (id == "data")
            {
                dataStart = start;
                dataLen = (size == 0xFFFFFFFF || start + size > fs.Length) ? fs.Length - start : size;
                break;
            }
            fs.Position = start + size + (size % 2);
        }
        if (dataStart < 0 || channels <= 0 || sr <= 0) throw new Exception("unreadable WAV file.");
        if (!(fmt == 1 && (bits == 16 || bits == 24 || bits == 32 || bits == 8)) && !(fmt == 3 && (bits == 32 || bits == 64)))
            throw new Exception("unsupported WAV format (" + fmt + ", " + bits + "-bit).");
    }

    private static double DecodeSample(byte[] d, int i, int bits, int fmt)
    {
        if (fmt == 3) return bits == 32 ? BitConverter.ToSingle(d, i) : BitConverter.ToDouble(d, i);
        switch (bits)
        {
            case 16: return BitConverter.ToInt16(d, i) / 32768.0;
            case 24:
                int v = d[i] | (d[i + 1] << 8) | (d[i + 2] << 16);
                if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                return v / 8388608.0;
            case 32: return BitConverter.ToInt32(d, i) / 2147483648.0;
            default: return (d[i] - 128) / 128.0;
        }
    }

    // ===================================================================
    // The alignment engine (no VEGAS types, so it can be tested on its own)
    // ===================================================================
    internal delegate void ProgressFn(double fraction);

    internal sealed class AlignResult
    {
        public double A0, Slope, C, CA, CB;
        public bool Inverted;
        public List<Segment> Segments;
        public int GoodWindows, TotalWindows;
        public double SpreadMs;
    }

    internal static class Aligner
    {
        sealed class Win
        {
            public double A;        // reference media time of the window centre
            public double D;        // b - a
            public bool Neg;
            public double Z;        // peak prominence
            public double DbA, DbB; // levels relative to each mic's speech level
            public int Label;       // 0 ref talks, 1 other talks, -1 unclear
            public bool Good;
        }

        // A covers [aFrom, aTo]; B is the other mic; g0 + gr*(a-aFrom) is the
        // current guess for the matching B time; search +-search seconds.
        public static AlignResult Analyse(Sig A, Sig B, double aFrom, double aTo, double g0, double gr,
            double search, bool fixDrift, bool perTalker, ProgressFn progress)
        {
            // ---- 1. coarse: a few long chunks at 2 kHz, full search range ----
            double dur = aTo - aFrom;
            int nChunks = dur < 120 ? 1 : dur < 600 ? 3 : 5;
            double chunk = Math.Min(30.0, nChunks == 1 ? dur : dur / (nChunks + 1));
            var ca = new List<double>(); var cd = new List<double>(); var cz = new List<double>();
            for (int i = 0; i < nChunks; i++)
            {
                double frac = nChunks == 1 ? 0.5 : 0.08 + 0.84 * i / (nChunks - 1);
                double c0 = aFrom + frac * (dur - chunk);
                double z, d;
                if (CoarseChunk(A, B, c0, chunk, g0 + gr * (c0 - aFrom), search, out d, out z))
                { ca.Add(c0 + chunk / 2); cd.Add(d); cz.Add(z); }
                if (progress != null) progress(0.15 * (i + 1) / nChunks);
            }
            if (ca.Count == 0)
                throw new Exception("couldn't find this mic in the reference within +-" + search.ToString("0.#", CultureInfo.InvariantCulture) +
                    " s. Line the two up roughly by hand (or raise the search range) and run it again.");

            // robust line through the chunk results (Theil-Sen)
            double cSlope = 0;
            if (ca.Count >= 2)
            {
                var slopes = new List<double>();
                for (int i = 0; i < ca.Count; i++)
                    for (int j = i + 1; j < ca.Count; j++)
                        slopes.Add((cd[j] - cd[i]) / (ca[j] - ca[i]));
                cSlope = Median(slopes);
                if (Math.Abs(cSlope) > 0.002) cSlope = 0;     // >2000 ppm is not clock drift
            }
            var icp = new List<double>();
            for (int i = 0; i < ca.Count; i++) icp.Add(cd[i] - cSlope * (ca[i] - aFrom));
            double cIcpt = Median(icp);
            double maxRes = 0;
            for (int i = 0; i < ca.Count; i++) maxRes = Math.Max(maxRes, Math.Abs(cd[i] - cIcpt - cSlope * (ca[i] - aFrom)));
            double M = Math.Min(0.25, 0.012 + 3 * maxRes + (ca.Count == 1 ? 0.0001 * dur : 0));

            // ---- 2. fine: ~1 s windows through the whole take, 16 kHz GCC-PHAT ----
            int Ms = (int)Math.Ceiling(M * SR);
            int N = 16384;
            while (N - 2 * Ms - 1 < 12000) N *= 2;
            int W = N - 2 * Ms - 1;
            var wins = new List<Win>();
            var fft = new Fft(N);
            var re = new double[N]; var im = new double[N];
            int nW = (int)((dur * SR) / W);
            int aBase = (int)Math.Round((aFrom - A.T0) * SR);
            bool tail = dur * SR - (double)nW * W > 0.3 * SR && dur * SR > W;
            if (tail) nW++;
            for (int w = 0; w < nW; w++)
            {
                int ai = tail && w == nW - 1 ? aBase + (int)(dur * SR) - W : aBase + w * W;
                if (ai < 0 || ai + W > A.Length) continue;
                double aStart = A.T0 + ai / (double)SR;
                double guess = aStart + cIcpt + cSlope * (aStart - aFrom);   // matching B time
                int bi = (int)Math.Round((guess - B.T0) * SR) - Ms;
                var win = new Win { A = aStart + W / 2.0 / SR };
                win.DbA = Db(A.D, ai, W);
                win.DbB = Db(B.D, bi + Ms, W);
                wins.Add(win);
                if (bi < 0 || bi + W + 2 * Ms > B.Length) continue;

                for (int k = 0; k < N; k++)
                {
                    re[k] = k < W ? A.D[ai + k] : 0;
                    im[k] = k < W + 2 * Ms ? B.D[bi + k] : 0;
                }
                double lag, z; bool neg;
                if (Gcc(fft, re, im, N, 2 * Ms, out lag, out z, out neg))
                {
                    win.D = (B.T0 + (bi + lag) / SR) - aStart;
                    win.Z = z; win.Neg = neg;
                    win.Good = z >= 7.0;
                }
                if (progress != null && (w & 31) == 0) progress(0.15 + 0.8 * w / Math.Max(1, nW));
            }

            // levels relative to each mic's speech level
            var la = new List<double>(); var lb = new List<double>();
            foreach (var w in wins) { la.Add(w.DbA); lb.Add(w.DbB); }
            double spA = Percentile(la, 0.9), spB = Percentile(lb, 0.9), flA = Percentile(la, 0.1), flB = Percentile(lb, 0.1);
            foreach (var w in wins)
            {
                double ra = w.DbA - spA, rb = w.DbB - spB;
                bool speech = (w.DbA > flA + 10 && ra > -25) || (w.DbB > flB + 10 && rb > -25);
                if (!speech) { w.Label = -1; w.Good = false; continue; }
                w.Label = ra - rb > 4 ? 0 : rb - ra > 4 ? 1 : -1;
            }

            var good = new List<Win>();
            foreach (var w in wins) if (w.Good) good.Add(w);
            if (good.Count < 3)
                throw new Exception("not enough clear speech in both mics to measure (" + good.Count + " usable seconds).");

            var res = new AlignResult { A0 = aFrom, TotalWindows = wins.Count, GoodWindows = good.Count };

            // polarity: majority sign of confident windows
            double negW = 0, allW = 0;
            foreach (var w in good) { allW += w.Z; if (w.Neg) negW += w.Z; }
            res.Inverted = negW > 0.7 * allW;

            // ---- 3. models ----
            double s1, c1, spread1;
            FitLine(good, aFrom, fixDrift, out s1, out c1, out spread1);
            res.Slope = s1; res.C = c1; res.CA = c1; res.CB = c1; res.SpreadMs = spread1 * 1000;

            if (perTalker)
            {
                double s2, cA, cB, madA, madB; int nA, nB;
                if (FitTwo(good, aFrom, fixDrift, out s2, out cA, out cB, out madA, out madB, out nA, out nB))
                {
                    double sep = Math.Abs(cA - cB);
                    if (nA >= 10 && nB >= 10 && sep >= 0.00006 && sep > 4 * Math.Max(madA, madB))
                    {
                        res.Slope = s2; res.CA = cA; res.CB = cB;
                        res.C = (nA * cA + nB * cB) / (nA + nB);
                        res.SpreadMs = Math.Max(madA, madB) * 1.4826 * 1000;
                        res.Segments = Segment(wins, A, B, aFrom, aTo, cA, cB, s2, W, spA, spB, flA, flB);
                    }
                }
            }
            if (Math.Abs(res.Slope) * dur < 0.00005) res.Slope = 0;   // < 0.05 ms over the take: leave the speed alone
            if (progress != null) progress(1.0);
            return res;
        }

        static double Db(short[] d, int start, int len)
        {
            double e = 0; int n = 0;
            int s = Math.Max(0, start), t = Math.Min(d.Length, start + len);
            for (int i = s; i < t; i++) { double v = d[i]; e += v * v; n++; }
            if (n == 0) return -200;
            return 10 * Math.Log10(Math.Max(e / n, 1e-3) / (32768.0 * 32768.0));
        }

        // Coarse search on 2 kHz box-averaged audio. d = matching B time - A time.
        static bool CoarseChunk(Sig A, Sig B, double a0, double len, double guess, double search, out double d, out double z)
        {
            d = 0; z = 0;
            const int Dec = 8; const double CR = SR / Dec;
            int ai = (int)Math.Round((a0 - A.T0) * SR);
            int an = (int)(len * CR);
            double b0 = guess - search;
            int bi = (int)Math.Round((b0 - B.T0) * SR);
            int bn = (int)((len + 2 * search) * CR);
            if (bi < 0) { bn -= (-bi + Dec - 1) / Dec; bi += ((-bi + Dec - 1) / Dec) * Dec; b0 = B.T0 + bi / (double)SR; }
            if (ai < 0 || an < CR || bn <= an) return false;
            var x = Decimate(A.D, ai, an, Dec); var y = Decimate(B.D, bi, bn, Dec);
            an = x.Length; bn = y.Length;
            if (bn <= an) return false;
            int N = 1; while (N < an + bn) N <<= 1;
            var re = new double[N]; var im = new double[N];
            for (int k = 0; k < an; k++) re[k] = x[k];
            for (int k = 0; k < bn; k++) im[k] = y[k];
            double lag; bool neg;
            if (!Gcc(new Fft(N), re, im, N, bn - an, out lag, out z, out neg, CR)) return false;
            if (z < 6.0) return false;
            d = (b0 + lag / CR) - a0;
            return true;
        }

        static double[] Decimate(short[] d, int start, int n, int dec)
        {
            int avail = Math.Max(0, Math.Min(n, (d.Length - start) / dec));
            var r = new double[avail];
            for (int i = 0; i < avail; i++)
            {
                double s = 0; int o = start + i * dec;
                for (int k = 0; k < dec; k++) s += d[o + k];
                r[i] = s / dec;
            }
            return r;
        }

        static bool Gcc(Fft fft, double[] re, double[] im, int N, int maxLag, out double lag, out double z, out bool neg)
        {
            return Gcc(fft, re, im, N, maxLag, out lag, out z, out neg, SR);
        }

        // re = x (reference window, zero padded), im = y (longer search
        // segment). Returns lag k in [0, maxLag] (fractional) maximising
        // sum y[n+k] x[n] with PHAT-style weighting, z = peak / rms of the
        // correlation over the searched lags, neg = the peak is negative.
        static bool Gcc(Fft fft, double[] re, double[] im, int N, int maxLag, out double lag, out double z, out bool neg, double rate)
        {
            lag = 0; z = 0; neg = false;
            fft.Transform(re, im, false);
            var cr = new double[N]; var ci = new double[N];
            int lo = (int)Math.Ceiling(70.0 * N / rate), hi = (int)Math.Floor(Math.Min(7600.0, rate * 0.475) * N / rate);
            for (int k = 0; k <= N / 2; k++)
            {
                int nk = (N - k) & (N - 1);
                // X = (Z[k] + conj Z[N-k]) / 2 ; Y = (Z[k] - conj Z[N-k]) / 2i
                double xr = 0.5 * (re[k] + re[nk]), xi = 0.5 * (im[k] - im[nk]);
                double yr = 0.5 * (im[k] + im[nk]), yi = -0.5 * (re[k] - re[nk]);
                // conj(X) * Y
                double pr = xr * yr + xi * yi, pi = xr * yi - xi * yr;
                double mag = Math.Sqrt(pr * pr + pi * pi);
                double wgt = (k < lo || k > hi) ? 0 : 1.0 / Math.Pow(mag + 1e-9, 0.85);
                cr[k] = pr * wgt; ci[k] = pi * wgt;
                if (k > 0 && k < N / 2) { cr[N - k] = cr[k]; ci[N - k] = -ci[k]; }
            }
            fft.Transform(cr, ci, true);
            int best = -1; double bv = 0, ss = 0;
            for (int k = 0; k <= maxLag; k++)
            {
                double v = cr[k];
                ss += v * v;
                if (Math.Abs(v) > bv) { bv = Math.Abs(v); best = k; }
            }
            if (best < 0 || bv <= 0) return false;
            double rms = Math.Sqrt(ss / (maxLag + 1));
            z = bv / Math.Max(rms, 1e-30);
            neg = cr[best] < 0;
            double frac = 0;
            if (best > 0 && best < maxLag)
            {
                double ym = Math.Abs(cr[best - 1]), y0 = bv, yp = Math.Abs(cr[best + 1]);
                double den = ym - 2 * y0 + yp;
                if (den < 0) frac = Math.Max(-0.5, Math.Min(0.5, 0.5 * (ym - yp) / den));
            }
            lag = best + frac;
            return true;
        }

        // Least squares of D on (A - a0) with iterative outlier trimming.
        static List<Win> FitLine(List<Win> ws, double a0, bool slope, out double s, out double c, out double spread)
        {
            var kept = new List<Win>(ws);
            s = 0; c = 0; spread = 0;
            for (int it = 0; it < 6; it++)
            {
                LineLS(kept, a0, slope, out s, out c);
                var r = new List<double>();
                foreach (var w in kept) r.Add(Math.Abs(w.D - c - s * (w.A - a0)));
                double mad = Median(r);
                spread = mad * 1.4826;
                double lim = Math.Max(4 * spread, 0.00002);
                var next = new List<Win>();
                foreach (var w in ws) if (Math.Abs(w.D - c - s * (w.A - a0)) <= lim) next.Add(w);
                if (next.Count < 3 || next.Count == kept.Count) { if (next.Count >= 3) kept = next; break; }
                kept = next;
            }
            LineLS(kept, a0, slope, out s, out c);
            return kept;
        }

        static void LineLS(List<Win> ws, double a0, bool slope, out double s, out double c)
        {
            double mx = 0, my = 0;
            foreach (var w in ws) { mx += w.A - a0; my += w.D; }
            mx /= ws.Count; my /= ws.Count;
            double sxx = 0, sxy = 0;
            foreach (var w in ws) { double dx = w.A - a0 - mx; sxx += dx * dx; sxy += dx * (w.D - my); }
            s = slope && sxx > 0 ? sxy / sxx : 0;
            c = my - s * mx;
        }

        // Common slope, one intercept per talker, with trimming.
        static bool FitTwo(List<Win> ws, double a0, bool slope, out double s, out double cA, out double cB,
            out double madA, out double madB, out int nA, out int nB)
        {
            s = 0; cA = cB = madA = madB = 0; nA = nB = 0;
            var g = new List<Win>[] { new List<Win>(), new List<Win>() };
            foreach (var w in ws) if (w.Label >= 0) g[w.Label].Add(w);
            if (g[0].Count < 5 || g[1].Count < 5) return false;
            // start each group from its median, trim, then joint fit
            var cur = new List<Win>[] { g[0], g[1] };
            double[] c = new double[2]; double[] mad = new double[2];
            for (int it = 0; it < 6; it++)
            {
                double sxx = 0, sxy = 0; double[] mx = new double[2], my = new double[2];
                for (int k = 0; k < 2; k++)
                {
                    foreach (var w in cur[k]) { mx[k] += w.A - a0; my[k] += w.D; }
                    mx[k] /= cur[k].Count; my[k] /= cur[k].Count;
                    foreach (var w in cur[k]) { double dx = w.A - a0 - mx[k]; sxx += dx * dx; sxy += dx * (w.D - my[k]); }
                }
                s = slope && sxx > 0 ? sxy / sxx : 0;
                for (int k = 0; k < 2; k++) c[k] = my[k] - s * mx[k];
                bool changed = false;
                for (int k = 0; k < 2; k++)
                {
                    var r = new List<double>();
                    foreach (var w in cur[k]) r.Add(Math.Abs(w.D - c[k] - s * (w.A - a0)));
                    mad[k] = Median(r);
                    double lim = Math.Max(4 * 1.4826 * mad[k], 0.00002);
                    var next = new List<Win>();
                    foreach (var w in g[k]) if (Math.Abs(w.D - c[k] - s * (w.A - a0)) <= lim) next.Add(w);
                    if (next.Count >= 5 && next.Count != cur[k].Count) { cur[k] = next; changed = true; }
                }
                if (!changed) break;
            }
            cA = c[0]; cB = c[1]; madA = mad[0]; madB = mad[1]; nA = cur[0].Count; nB = cur[1].Count;
            return true;
        }

        // Talker segments over the whole range, cut at the quietest 20 ms
        // near each change of talker.
        static List<Segment> Segment(List<Win> wins, Sig A, Sig B, double aFrom, double aTo,
            double cA, double cB, double s, int W, double spA, double spB, double flA, double flB)
        {
            int n = wins.Count;
            var lab = new int[n];
            int last = -1;
            for (int i = 0; i < n; i++) { lab[i] = wins[i].Label >= 0 ? wins[i].Label : last; if (lab[i] >= 0) last = lab[i]; }
            int firstKnown = -1;
            for (int i = 0; i < n; i++) if (lab[i] >= 0) { firstKnown = lab[i]; break; }
            for (int i = 0; i < n && lab[i] < 0; i++) lab[i] = firstKnown < 0 ? 0 : firstKnown;

            // runs; absorb runs shorter than 2 windows into the previous one
            bool changed = true;
            while (changed)
            {
                changed = false;
                int i = 0;
                while (i < n)
                {
                    int j = i; while (j < n && lab[j] == lab[i]) j++;
                    if (j - i < 2 && n > 2)
                    {
                        int to = i > 0 ? lab[i - 1] : (j < n ? lab[j] : lab[i]);
                        if (to != lab[i]) { for (int k = i; k < j; k++) lab[k] = to; changed = true; }
                    }
                    i = j;
                }
            }

            var segs = new List<Segment>();
            double winSec = W / (double)SR;
            double segStart = aFrom - 1e6;   // open ended at both sides
            for (int i = 1; i <= n; i++)
            {
                if (i < n && lab[i] == lab[i - 1]) continue;
                double end;
                if (i == n) end = aTo + 1e6;
                else
                {
                    double boundary = wins[i].A - winSec / 2;
                    end = TurnChange(A, B, boundary - 1.5 * winSec, boundary + 1.5 * winSec, lab[i - 1],
                        cA, cB, s, aFrom, spA, spB, flA, flB);
                }
                int l = lab[i - 1];
                segs.Add(new Segment { AStart = segStart, AEnd = end, C = l == 0 ? cA : cB, Talker = l });
                segStart = end;
            }
            if (segs.Count == 0) segs.Add(new Segment { AStart = aFrom - 1e6, AEnd = aTo + 1e6, C = cA, Talker = 0 });
            return segs;
        }

        // Finds where the talk passes from `from` talker to the other inside
        // [t0, t1]: the cut that best has `from` louder before it and the
        // other after it (20 ms blocks, levels relative to each mic's speech
        // level). Within the best-scoring stretch (usually the pause between
        // turns) it picks the quietest block.
        static double TurnChange(Sig A, Sig B, double t0, double t1, int fromTalker, double cA, double cB, double s, double a0,
            double spA, double spB, double flA, double flB)
        {
            const int Blk = SR / 50;   // 20 ms
            int nb = (int)((t1 - t0) / 0.02);
            if (nb < 2) return (t0 + t1) / 2;
            var v = new double[nb]; var en = new double[nb];
            for (int k = 0; k < nb; k++)
            {
                double t = t0 + k * 0.02;
                int ai = (int)Math.Round((t - A.T0) * SR);
                double bt = t + 0.5 * (cA + cB) + s * (t - a0);
                int bi = (int)Math.Round((bt - B.T0) * SR);
                double ea = Energy(A.D, ai, Blk), eb = Energy(B.D, bi, Blk);
                double da = 10 * Math.Log10(Math.Max(ea / Blk, 1e-3) / (32768.0 * 32768.0));
                double db = 10 * Math.Log10(Math.Max(eb / Blk, 1e-3) / (32768.0 * 32768.0));
                bool active = da > flA + 10 || db > flB + 10;
                double d = (da - spA) - (db - spB);
                v[k] = active ? Math.Max(-20, Math.Min(20, d)) * (fromTalker == 0 ? 1 : -1) : 0;
                en[k] = ea / Math.Pow(10, spA / 10) + eb / Math.Pow(10, spB / 10);
            }
            // score(c) = sum_{k<c} v - sum_{k>=c} v ; cut before block c
            double total = 0; foreach (double x in v) total += x;
            var score = new double[nb + 1];
            double pre = 0, best = double.MinValue;
            for (int c = 0; c <= nb; c++)
            {
                score[c] = pre - (total - pre);
                if (score[c] > best) best = score[c];
                if (c < nb) pre += v[c];
            }
            double tol = Math.Max(1.0, 0.02 * Math.Abs(best));
            int bc = -1; double be = double.MaxValue;
            for (int c = 1; c < nb; c++)
            {
                if (score[c] < best - tol) continue;
                double e = en[c - 1] + en[c];
                if (e < be) { be = e; bc = c; }
            }
            if (bc < 0) for (int c = 0; c <= nb; c++) if (score[c] == best) { bc = c; break; }
            return t0 + bc * 0.02;
        }

        static double Energy(short[] d, int start, int len)
        {
            double e = 0;
            for (int i = Math.Max(0, start); i < Math.Min(d.Length, start + len); i++) e += (double)d[i] * d[i];
            return e;
        }
    }

    internal static double Median(List<double> v)
    {
        if (v.Count == 0) return 0;
        var a = v.ToArray(); Array.Sort(a);
        int m = a.Length / 2;
        return a.Length % 2 == 1 ? a[m] : 0.5 * (a[m - 1] + a[m]);
    }

    internal static double Percentile(List<double> v, double q)
    {
        if (v.Count == 0) return 0;
        var a = v.ToArray(); Array.Sort(a);
        return a[(int)Math.Min(a.Length - 1, Math.Max(0, Math.Round(q * (a.Length - 1))))];
    }

    // Iterative radix-2 complex FFT with cached twiddles.
    internal sealed class Fft
    {
        readonly int n; readonly double[] cos, sin; readonly int[] rev;
        public Fft(int size)
        {
            n = size;
            cos = new double[n / 2]; sin = new double[n / 2];
            for (int i = 0; i < n / 2; i++) { cos[i] = Math.Cos(2 * Math.PI * i / n); sin[i] = Math.Sin(2 * Math.PI * i / n); }
            rev = new int[n];
            int bits = 0; while ((1 << bits) < n) bits++;
            for (int i = 0; i < n; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
                rev[i] = r;
            }
        }

        public void Transform(double[] re, double[] im, bool inverse)
        {
            for (int i = 0; i < n; i++)
            {
                int j = rev[i];
                if (j > i) { double t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            double sg = inverse ? 1 : -1;
            for (int len = 2; len <= n; len <<= 1)
            {
                int half = len >> 1, step = n / len;
                for (int i = 0; i < n; i += len)
                {
                    for (int k = 0; k < half; k++)
                    {
                        double wr = cos[k * step], wi = sg * sin[k * step];
                        int p = i + k, q = p + half;
                        double xr = re[q] * wr - im[q] * wi, xi = re[q] * wi + im[q] * wr;
                        re[q] = re[p] - xr; im[q] = im[p] - xi;
                        re[p] += xr; im[p] += xi;
                    }
                }
            }
            if (inverse) { for (int i = 0; i < n; i++) { re[i] /= n; im[i] /= n; } }
        }
    }

    // ===================================================================
    // UI
    // ===================================================================
    private static bool ShowDialog(List<Track> tracks, Options opt, out Track refTrack)
    {
        refTrack = null;
        var f = new Form
        {
            Text = Title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(430, 268), Font = new Font("Segoe UI", 9f)
        };
        int y = 14;
        f.Controls.Add(new Label { Text = "Reference mic (stays put; the others are lined up to it):", Left = 12, Top = y, Width = 400 });
        y += 22;
        var cb = new ComboBox { Left = 12, Top = y, Width = 404, DropDownStyle = ComboBoxStyle.DropDownList };
        foreach (Track t in tracks) cb.Items.Add(TrackLabel(t));
        cb.SelectedIndex = 0;
        f.Controls.Add(cb);
        y += 36;
        f.Controls.Add(new Label { Text = "Search range (seconds either way):", Left = 12, Top = y + 3, Width = 220 });
        var nud = new NumericUpDown { Left = 236, Top = y, Width = 70, Minimum = 0.1m, Maximum = 600m, DecimalPlaces = 1, Increment = 1m };
        nud.Value = (decimal)Math.Max(0.1, Math.Min(600, opt.SearchSeconds));
        f.Controls.Add(nud);
        y += 32;
        var chkDrift = new CheckBox { Text = "Fix drift (recorders running at slightly different speeds)", Left = 12, Top = y, Width = 404, Checked = opt.FixDrift };
        f.Controls.Add(chkDrift); y += 24;
        var chkPol = new CheckBox { Text = "Fix polarity (Invert Phase if a mic is upside-down)", Left = 12, Top = y, Width = 404, Checked = opt.FixPolarity };
        f.Controls.Add(chkPol); y += 24;
        var chkTalk = new CheckBox { Text = "Two people, one lav each: line up the bleed per talker", Left = 12, Top = y, Width = 404, Checked = opt.PerTalker };
        f.Controls.Add(chkTalk); y += 20;
        f.Controls.Add(new Label { Text = "(only splits the event if it actually finds two talkers)", Left = 30, Top = y, Width = 380, ForeColor = SystemColors.GrayText });
        y += 34;
        var ok = new Button { Text = "Sync", Left = 250, Top = y, Width = 80, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Left = 336, Top = y, Width = 80, DialogResult = DialogResult.Cancel };
        f.Controls.Add(ok); f.Controls.Add(cancel);
        f.AcceptButton = ok; f.CancelButton = cancel;
        if (f.ShowDialog() != DialogResult.OK) return false;
        refTrack = tracks[cb.SelectedIndex];
        opt.SearchSeconds = (double)nud.Value;
        opt.FixDrift = chkDrift.Checked; opt.FixPolarity = chkPol.Checked; opt.PerTalker = chkTalk.Checked;
        return true;
    }

    internal sealed class ProgressForm : Form
    {
        readonly Label main, sub;
        public ProgressForm(string title)
        {
            Text = title; FormBorderStyle = FormBorderStyle.FixedToolWindow; ControlBox = false;
            StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(420, 64); Font = new Font("Segoe UI", 9f);
            main = new Label { Left = 12, Top = 12, Width = 396 };
            sub = new Label { Left = 12, Top = 36, Width = 396, ForeColor = SystemColors.GrayText };
            Controls.Add(main); Controls.Add(sub);
        }
        public void SetText(string s) { main.Text = s; sub.Text = ""; Refresh(); Application.DoEvents(); }
        public void SetSub(string s) { sub.Text = s; sub.Refresh(); Application.DoEvents(); }
    }
}
