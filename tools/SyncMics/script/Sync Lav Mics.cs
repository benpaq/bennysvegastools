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
#if !SYNCMICS_APP
using ScriptPortal.Vegas;
#endif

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
        public bool Duck = true;
        public double DuckDb = 10;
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
                    else if (k == "duck") o.Duck = v == "1";
                    else if (k == "duckdb" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) o.DuckDb = d;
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
                    "pertalker=" + (PerTalker ? "1" : "0"),
                    "duck=" + (Duck ? "1" : "0"),
                    "duckdb=" + DuckDb.ToString(CultureInfo.InvariantCulture) });
            }
            catch (Exception) { }
        }
    }

#if !SYNCMICS_APP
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
                bool duckRef = opt.Duck && tracks.Count == 2;
                foreach (var kv in plans)
                {
                    Plan p = kv.Value;
                    double from = Sec(kv.Key.Start), to = from + Sec(kv.Key.Length);
                    Track bTrack = kv.Key.Track;
                    string warn = Apply(kv.Key, p);
                    if (warn != null) report.AppendLine("  Note: " + warn);
                    if (p.DuckB != null)
                    {
                        string w2 = ApplyDuck(bTrack, p.DuckB, p, from, to);
                        if (w2 == null && duckRef) w2 = ApplyDuck(refTrack, p.DuckA, p, from, to);
                        if (w2 != null) report.AppendLine("  Note: " + w2);
                    }
                    applied++;
                }
                if (opt.Duck && !duckRef)
                    report.AppendLine("Note: with more than two mic tracks only the synced mics are lowered, not the reference.");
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

#endif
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
        // "lower the mic that isn't talking": gain in dB per DuckStep seconds of
        // reference media time from DuckT0, for the reference (DuckA) and this mic (DuckB)
        public double DuckT0, DuckStep;
        public double[] DuckA, DuckB;
        // reference event mapping timeline <-> reference media
        public double RefStart, RefOffset, RefRate;
        public double RefSeconds;      // file mode: length of the reference recording
    }

    internal sealed class Segment
    {
        public double AStart, AEnd;    // reference media time
        public double C;
        public int Talker;             // 0 = reference mic's person, 1 = other
    }

    internal static string Describe(AlignResult res, double movedMs, Options opt, double dur)
    {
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
            double driftMs = res.Slope * dur * 1000.0;
            if (res.Slope != 0)
                sum.AppendFormat(CultureInfo.InvariantCulture, "; drift {0:+0.0;-0.0} ppm ({1:0.0} ms over the take) corrected", res.Slope * 1e6, Math.Abs(driftMs));
            else sum.Append("; no drift");
        }
        if (res.Inverted) sum.Append(opt.FixPolarity ? "; polarity flipped" : "; polarity looks inverted (not changed)");
        if (opt.Duck && opt.DuckDb > 0)
            sum.AppendFormat(CultureInfo.InvariantCulture, "; whichever mic isn't being talked into is lowered {0:0} dB", opt.DuckDb);
        sum.AppendFormat(CultureInfo.InvariantCulture, ". Locked on in {0} of {1} stretches, accuracy about {2:0.000} ms.",
            res.GoodWindows, res.TotalWindows, Math.Max(res.SpreadMs, 0.001));
        return sum.ToString();
    }

    // ===================================================================
    // File mode (used by the companion app for Audition and other editors):
    // measure two WAV files that were recorded at the same time and write a
    // copy of the second one that lines up with the first from sample 0.
    // ===================================================================

    // Both files are assumed to start at roughly the same moment (within
    // opt.SearchSeconds).
    internal static Plan AnalyseFiles(string refPath, string otherPath, Options opt, string ffmpeg, ProgressFn progress)
    {
        foreach (string f in new string[] { refPath, otherPath })
            if (!IsWavFile(f)) throw new Exception(Path.GetFileName(f) + " isn't a WAV file.");
        double aDur, bDur;
        using (var fs = new FileStream(refPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) aDur = WavInfo.Read(fs).Seconds;
        using (var fs = new FileStream(otherPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) bDur = WavInfo.Read(fs).Seconds;
        if (aDur < 5 || bDur < 5) throw new Exception("both recordings need to be at least 5 seconds long.");

        var sa = new SourceInfo { Path = refPath, AudioStreamIndex = 0, Channels = ChanPick.Mix };
        var sb = new SourceInfo { Path = otherPath, AudioStreamIndex = 0, Channels = ChanPick.Mix };
        double margin = opt.SearchSeconds + 1.0 + 0.0003 * aDur;
        if (progress != null) progress(0);
        Sig A = ReadAudio(sa, 0, aDur, ffmpeg);
        Sig B = ReadAudio(sb, -margin, aDur + 2 * margin, ffmpeg);
        AlignResult res = Aligner.Analyse(A, B, 0, aDur, 0, 1, opt.SearchSeconds, opt.FixDrift, opt.PerTalker, progress);
        var plan = new Plan
        {
            A0 = res.A0, Slope = res.Slope, C = res.C, Segments = res.Segments,
            RefStart = 0, RefOffset = 0, RefRate = 1,
            Invert = opt.FixPolarity && res.Inverted,
            RefSeconds = aDur
        };
        if (opt.Duck && opt.DuckDb > 0)
        {
            Aligner.Duck(A, B, 0, aDur, res, opt.DuckDb, out plan.DuckA, out plan.DuckB);
            plan.DuckT0 = 0; plan.DuckStep = 0.01;
        }
        plan.Summary = Describe(res, -res.C * 1000.0, opt, aDur);
        return plan;
    }

    // Writes otherPath re-timed by the plan: output sample n is the reference's
    // time n / rate. Same sample rate, channels and format as the input (8-bit
    // becomes 16-bit), as long as the reference. Talker changes get a 20 ms
    // crossfade; drift is fixed by high-quality resampling.
    internal static void WriteSynced(string otherPath, string outPath, Plan p, ProgressFn progress)
    {
        using (var fs = new FileStream(otherPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
        {
            WavInfo w = WavInfo.Read(fs);
            int sr = w.SampleRate, nch = w.Channels;
            int bits = w.Format == 3 ? w.Bits : Math.Max(16, w.Bits);
            int fmt = w.Format == 3 ? 3 : 1;
            long outFrames = (long)Math.Round(p.RefSeconds * sr);
            long dataBytes = outFrames * nch * (bits / 8);
            if (dataBytes > uint.MaxValue - 100) throw new Exception("the synced file would be over 4 GB.");

            const int Ph = 1024, Half = 24;
            double[] table = SincTable(Half, 0.48, Ph);
            const double Xf = 0.02;   // crossfade length (s)
            double sign = p.Invert ? -1 : 1;
            var segs = p.Segments;

            using (var os = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var bw = new BinaryWriter(os);
                bw.Write(Encoding.ASCII.GetBytes("RIFF")); bw.Write((uint)(36 + dataBytes)); bw.Write(Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(Encoding.ASCII.GetBytes("fmt ")); bw.Write(16u); bw.Write((ushort)fmt); bw.Write((ushort)nch);
                bw.Write(sr); bw.Write(sr * nch * (bits / 8)); bw.Write((ushort)(nch * (bits / 8))); bw.Write((ushort)bits);
                bw.Write(Encoding.ASCII.GetBytes("data")); bw.Write((uint)dataBytes);

                const int Block = 16384;
                var outBuf = new byte[Block * nch * (bits / 8)];
                int si = 0;
                for (long n0 = 0; n0 < outFrames; n0 += Block)
                {
                    int cnt = (int)Math.Min(Block, outFrames - n0);
                    double t0 = n0 / (double)sr, t1 = (n0 + cnt) / (double)sr;
                    // B range needed for this block, over every offset in use nearby
                    double cMin = p.C, cMax = p.C;
                    if (segs != null) { cMin = double.MaxValue; cMax = double.MinValue; foreach (var sg in segs) { cMin = Math.Min(cMin, sg.C); cMax = Math.Max(cMax, sg.C); } }
                    double bLo = p.A0 + cMin + (1 + p.Slope) * (t0 - p.A0), bHi = p.A0 + cMax + (1 + p.Slope) * (t1 - p.A0);
                    long first = (long)Math.Floor(bLo * sr) - Half - 2;
                    long last = (long)Math.Ceiling(bHi * sr) + Half + 2;
                    float[] x = w.ReadFrames(fs, first, (int)(last - first), -4);
                    int o = 0;
                    for (int k = 0; k < cnt; k++)
                    {
                        double t = (n0 + k) / (double)sr;
                        // offset(s) at t, with a crossfade around talker changes
                        double c1 = p.C, c2 = p.C, mix = 0;
                        if (segs != null)
                        {
                            while (si < segs.Count - 1 && t >= segs[si].AEnd + Xf / 2) si++;
                            c1 = segs[si].C; c2 = c1;
                            if (si < segs.Count - 1 && t > segs[si].AEnd - Xf / 2)
                            {
                                c2 = segs[si + 1].C;
                                mix = (t - (segs[si].AEnd - Xf / 2)) / Xf;
                            }
                        }
                        double gain = Aligner.DuckGain(p.DuckB, p.DuckT0, p.DuckStep, t);
                        double xp1 = (p.A0 + c1 + (1 + p.Slope) * (t - p.A0)) * sr - first;
                        double xp2 = (p.A0 + c2 + (1 + p.Slope) * (t - p.A0)) * sr - first;
                        for (int ch = 0; ch < nch; ch++)
                        {
                            double v = Interp(x, nch, ch, xp1, Half, table, Ph);
                            if (mix > 0) v = v * (1 - mix) + Interp(x, nch, ch, xp2, Half, table, Ph) * mix;
                            v *= sign * gain;
                            o = PutSample(outBuf, o, v, bits, fmt);
                        }
                    }
                    os.Write(outBuf, 0, o);
                    if (progress != null) progress((n0 + cnt) / (double)outFrames);
                }
            }
        }
    }

    // The reference with only the "lower when not talking" gain applied.
    internal static void WriteDuckedReference(string refPath, string outPath, Plan p, ProgressFn progress)
    {
        var id = new Plan { A0 = 0, C = 0, Slope = 0, Invert = false, RefSeconds = p.RefSeconds,
                            DuckB = p.DuckA, DuckT0 = p.DuckT0, DuckStep = p.DuckStep };
        WriteSynced(refPath, outPath, id, progress);
    }

    private static int PutSample(byte[] b, int o, double v, int bits, int fmt)
    {
        if (fmt == 3)
        {
            byte[] d = bits == 32 ? BitConverter.GetBytes((float)v) : BitConverter.GetBytes(v);
            Array.Copy(d, 0, b, o, d.Length);
            return o + d.Length;
        }
        v = Math.Max(-1.0, Math.Min(1.0, v));
        if (bits == 16) { int s = (int)Math.Round(v * 32767); b[o] = (byte)s; b[o + 1] = (byte)(s >> 8); return o + 2; }
        if (bits == 24) { int s = (int)Math.Round(v * 8388607); b[o] = (byte)s; b[o + 1] = (byte)(s >> 8); b[o + 2] = (byte)(s >> 16); return o + 3; }
        int s32 = (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, Math.Round(v * 2147483647.0)));
        b[o] = (byte)s32; b[o + 1] = (byte)(s32 >> 8); b[o + 2] = (byte)(s32 >> 16); b[o + 3] = (byte)(s32 >> 24);
        return o + 4;
    }

#if !SYNCMICS_APP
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
        if (opt.Duck && opt.DuckDb > 0)
        {
            Aligner.Duck(A, B, aFrom, aTo, res, opt.DuckDb, out plan.DuckA, out plan.DuckB);
            plan.DuckT0 = aFrom; plan.DuckStep = 0.01;
        }

        // the files' measured polarity relation is fixed; the events' Invert
        // Phase switches must differ exactly when the files are inverted
        plan.Invert = opt.FixPolarity ? (GetInvert(a) ^ res.Inverted) : GetInvert(b);

        double movedMs = ((bOff + (t0 - bs) * rB) - (aFrom + res.C)) * 1000.0;
        plan.Summary = Describe(res, movedMs, opt, aTo - aFrom);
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

#endif
#if !SYNCMICS_APP
    // Writes the "lower the mic that isn't talking" gain as volume envelope
    // points on the track over [from, to] (timeline seconds). Points the
    // track's volume envelope already had in that range are replaced.
    internal static string ApplyDuck(Track track, double[] db, Plan p, double from, double to)
    {
        try
        {
            Envelope env = null;
            foreach (Envelope e in track.Envelopes) if (e.Type == EnvelopeType.Volume) { env = e; break; }
            if (env == null) { env = new Envelope(EnvelopeType.Volume); track.Envelopes.Add(env); }
            double baseGain = 1.0;
            try
            {
                MethodInfo va = env.GetType().GetMethod("ValueAt", new Type[] { typeof(Timecode) });
                if (va != null) baseGain = Convert.ToDouble(va.Invoke(env, new object[] { Tc(from) }));
            }
            catch (Exception) { }
            if (baseGain <= 0 || double.IsNaN(baseGain)) baseGain = 1.0;

            var old = new List<EnvelopePoint>();
            foreach (EnvelopePoint pt in env.Points)
            {
                double x = Sec(pt.X);
                if (x >= from - 1e-6 && x <= to + 1e-6) old.Add(pt);
            }
            foreach (EnvelopePoint pt in old) { try { env.Points.Remove(pt); } catch (Exception) { } }

            // breakpoints of the piecewise-linear gain curve, mapped to the timeline
            var xs = new List<double>(); var ys = new List<double>();
            xs.Add(from); ys.Add(baseGain * Aligner.DuckGain(db, p.DuckT0, p.DuckStep, p.RefOffset + (from - p.RefStart) * p.RefRate));
            for (int i = 1; i < db.Length - 1; i++)
            {
                double d1 = db[i] - db[i - 1], d2 = db[i + 1] - db[i];
                if (Math.Abs(d1 - d2) < 1e-9) continue;
                double t = p.RefStart + (p.DuckT0 + i * p.DuckStep - p.RefOffset) / p.RefRate;
                if (t <= from + 0.001 || t >= to - 0.001) continue;
                xs.Add(t); ys.Add(baseGain * Math.Pow(10, db[i] / 20));
            }
            xs.Add(to); ys.Add(baseGain);
            int failed = 0;
            for (int i = 0; i < xs.Count; i++)
            {
                try
                {
                    var pt = new EnvelopePoint(Tc(xs[i]), ys[i]);
                    env.Points.Add(pt);
                    pt.Curve = CurveType.Linear;
                }
                catch (Exception) { failed++; }
            }
            return failed > 2 ? "some volume envelope points couldn't be added on " + TrackLabel(track) + "." : null;
        }
        catch (Exception ex)
        {
            return "couldn't lower the quiet mic on " + TrackLabel(track) + " (" + ex.Message + ").";
        }
    }
#endif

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

#if !SYNCMICS_APP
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

#endif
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
    // mono, and resample to 16 kHz with a windowed-sinc low-pass interpolator,
    // a block at a time so long takes don't need gigabytes of memory.
    private static void ReadWav(SourceInfo s, double start, double dur, ShortBuffer outBuf)
    {
        using (var fs = new FileStream(s.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
        {
            WavInfo w = WavInfo.Read(fs);
            int sr = w.SampleRate;
            double ratio = sr / (double)SR;                            // input samples per output sample
            int half = (int)Math.Ceiling(12 * Math.Max(1.0, ratio));  // kernel half-width (input samples)
            double cutoff = 0.47 / Math.Max(1.0, ratio);              // cycles per input sample
            const int Ph = 512;
            var table = SincTable(half, cutoff, Ph);
            int pick = s.Channels == ChanPick.LeftOnly ? -2 : s.Channels == ChanPick.RightOnly ? -3 : -1;
            long outCount = (long)Math.Round(dur * SR);
            const int Block = 32768;
            for (long j0 = 0; j0 < outCount; j0 += Block)
            {
                long j1 = Math.Min(outCount, j0 + Block);
                long first = (long)Math.Floor((start + j0 / (double)SR) * sr) - half - 1;
                long last = (long)Math.Ceiling((start + j1 / (double)SR) * sr) + half + 1;
                float[] x = w.ReadFrames(fs, first, (int)(last - first), pick);
                for (long j = j0; j < j1; j++)
                {
                    double xp = (start + j / (double)SR) * sr - first;
                    double acc = Interp(x, 1, 0, xp, half, table, Ph);
                    int v = (int)Math.Round(acc * 32767.0);
                    outBuf.Add((short)Math.Max(-32768, Math.Min(32767, v)));
                }
            }
        }
    }

    // Hann-windowed sinc, sampled at Ph points per input sample.
    internal static double[] SincTable(int half, double cutoff, int Ph)
    {
        var table = new double[half * Ph + 2];
        for (int i = 0; i < table.Length; i++)
        {
            double t = i / (double)Ph;
            double sinc = t == 0 ? 1 : Math.Sin(2 * Math.PI * cutoff * t) / (2 * Math.PI * cutoff * t);
            double win = t >= half ? 0 : 0.5 + 0.5 * Math.Cos(Math.PI * t / half);
            table[i] = 2 * cutoff * sinc * win;
        }
        return table;
    }

    // Value of interleaved signal x (channel ch of nch) at fractional frame xp.
    internal static double Interp(float[] x, int nch, int ch, double xp, int half, double[] table, int Ph)
    {
        long ci = (long)Math.Floor(xp);
        long frames = x.Length / nch;
        double acc = 0;
        for (long k = ci - half + 1; k <= ci + half; k++)
        {
            if (k < 0 || k >= frames) continue;
            double tt = Math.Abs(k - xp) * Ph;
            int ti = (int)tt;
            if (ti >= table.Length - 1) continue;
            double fr = tt - ti;
            acc += x[k * nch + ch] * (table[ti] + (table[ti + 1] - table[ti]) * fr);
        }
        return acc;
    }

    internal sealed class WavInfo
    {
        public int Channels, SampleRate, Bits, Format;
        public long DataStart, DataLen;
        public long Frames { get { return DataLen / (Bits / 8 * Channels); } }
        public double Seconds { get { return Frames / (double)SampleRate; } }

        public static WavInfo Read(FileStream fs)
        {
            var w = new WavInfo();
            ParseWavHeader(fs, out w.Channels, out w.SampleRate, out w.Bits, out w.Format, out w.DataStart, out w.DataLen);
            return w;
        }

        // Frames [from, from+count) as floats; outside the file is silence.
        // pick: -1 = mix to mono, -2 = left, -3 = right, -4 = all channels interleaved.
        public float[] ReadFrames(FileStream fs, long from, int count, int pick)
        {
            int bps = Bits / 8, fb = bps * Channels;
            int outCh = pick == -4 ? Channels : 1;
            var r = new float[(long)count * outCh];
            long a = Math.Max(0, from), b = Math.Min(Frames, from + count);
            if (b <= a) return r;
            int cFirst = 0, cLast = Channels - 1;
            if (Channels >= 2 && pick == -2) cLast = 0;
            if (Channels >= 2 && pick == -3) { cFirst = 1; cLast = 1; }
            double norm = 1.0 / (cLast - cFirst + 1);
            fs.Position = DataStart + a * fb;
            var buf = new byte[16384 * fb];
            long pos = a;
            while (pos < b)
            {
                int want = (int)Math.Min(16384, b - pos);
                int got = fs.Read(buf, 0, want * fb) / fb;
                if (got <= 0) break;
                for (int f = 0; f < got; f++)
                {
                    long o = pos - from + f;
                    if (pick == -4)
                        for (int c = 0; c < Channels; c++) r[o * outCh + c] = (float)DecodeSample(buf, f * fb + c * bps, Bits, Format);
                    else
                    {
                        double sum = 0;
                        for (int c = cFirst; c <= cLast; c++) sum += DecodeSample(buf, f * fb + c * bps, Bits, Format);
                        r[o] = (float)(sum * norm);
                    }
                }
                pos += got;
            }
            return r;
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
        public double SpA, SpB, FlA, FlB;   // speech level / floor (dBFS) per mic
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
            // (digital silence, e.g. where one recorder hadn't started yet, is left out)
            var la = new List<double>(); var lb = new List<double>();
            foreach (var w in wins) { if (w.DbA > -100) la.Add(w.DbA); if (w.DbB > -100) lb.Add(w.DbB); }
            double spA = Percentile(la, 0.9), spB = Percentile(lb, 0.9), flA = Percentile(la, 0.1), flB = Percentile(lb, 0.1);
            foreach (var w in wins)
            {
                double ra = w.DbA - spA, rb = w.DbB - spB;
                bool speech = w.DbA > -100 && w.DbB > -100 &&
                              ((w.DbA > flA + 10 && ra > -25) || (w.DbB > flB + 10 && rb > -25));
                if (!speech) { w.Label = -1; w.Good = false; continue; }
                w.Label = ra - rb > 4 ? 0 : rb - ra > 4 ? 1 : -1;
            }

            var good = new List<Win>();
            foreach (var w in wins) if (w.Good) good.Add(w);
            if (good.Count < 3)
                throw new Exception("not enough clear speech in both mics to measure (" + good.Count + " usable seconds).");

            var res = new AlignResult { A0 = aFrom, TotalWindows = wins.Count, GoodWindows = good.Count, SpA = spA, SpB = spB, FlA = flA, FlB = flB };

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

        // "Lower the mic that isn't talking": per 10 ms, a mic counts as only
        // carrying bleed when it's 8 dB+ quieter (relative to its own speech
        // level) than the other mic while the other is talking. After 150 ms of
        // that it fades down by duckDb over 150 ms; it opens again (with 30 ms
        // look-ahead, 20 ms fade) as soon as its own person talks. In pauses it
        // keeps its state, and when both people talk both stay open.
        public static void Duck(Sig A, Sig B, double aFrom, double aTo, AlignResult r, double duckDb,
            out double[] dA, out double[] dB)
        {
            const double Step = 0.01;
            int blk = SR / 100;
            int n = Math.Max(1, (int)((aTo - aFrom) / Step));
            var la = new double[n]; var lb = new double[n];
            double cMid = r.Segments == null ? r.C : 0.5 * (r.CA + r.CB);
            for (int i = 0; i < n; i++)
            {
                double t = aFrom + i * Step;
                int ai = (int)Math.Round((t - A.T0) * SR) - 2 * blk;
                double bt = t + cMid + r.Slope * (t - aFrom);
                int bi = (int)Math.Round((bt - B.T0) * SR) - 2 * blk;
                la[i] = Db(A.D, ai, 5 * blk);   // 50 ms around the block
                lb[i] = Db(B.D, bi, 5 * blk);
            }
            dA = DuckOne(la, lb, r.SpA, r.SpB, r.FlA, r.FlB, duckDb);
            dB = DuckOne(lb, la, r.SpB, r.SpA, r.FlB, r.FlA, duckDb);
        }

        static double[] DuckOne(double[] me, double[] other, double spMe, double spOther, double flMe, double flOther, double duckDb)
        {
            int n = me.Length;
            var target = new double[n];
            bool ducked = false; int run = 0;
            for (int i = 0; i < n; i++)
            {
                double rm = me[i] - spMe, ro = other[i] - spOther;
                bool otherTalks = other[i] > flOther + 10 && ro > -30;
                bool meTalks = me[i] > flMe + 10 && rm > -30;
                bool bleed = otherTalks && rm < ro - 8;
                if (bleed) run++; else run = 0;
                if (!ducked && run >= 15)
                {
                    ducked = true;
                    for (int k = i - 14; k < i; k++) target[k] = -duckDb;
                }
                else if (ducked && meTalks && !bleed)
                {
                    ducked = false;
                    for (int k = Math.Max(0, i - 3); k < i; k++) target[k] = 0;   // look-ahead
                }
                target[i] = ducked ? -duckDb : 0;
            }
            // fades: down over 150 ms, up over 20 ms
            var g = new double[n];
            double cur = 0, down = duckDb / 15.0, up = duckDb / 2.0;
            for (int i = 0; i < n; i++)
            {
                if (target[i] < cur) cur = Math.Max(target[i], cur - down);
                else if (target[i] > cur) cur = Math.Min(target[i], cur + up);
                g[i] = cur;
            }
            return g;
        }

        internal static double DuckGain(double[] db, double t0, double step, double t)
        {
            if (db == null) return 1.0;
            double x = (t - t0) / step;
            if (x <= 0) return Math.Pow(10, db[0] / 20);
            int i = (int)x;
            if (i >= db.Length - 1) return Math.Pow(10, db[db.Length - 1] / 20);
            double v = db[i] + (db[i + 1] - db[i]) * (x - i);
            return Math.Pow(10, v / 20);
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

#if !SYNCMICS_APP
    // ===================================================================
    // UI
    // ===================================================================
    private static bool ShowDialog(List<Track> tracks, Options opt, out Track refTrack)
    {
        refTrack = null;
        var f = new Form
        {
            Text = Title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(430, 312), Font = new Font("Segoe UI", 9f)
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
        y += 24;
        var chkDuck = new CheckBox { Text = "Lower the mic that isn't being talked into by", Left = 12, Top = y, Width = 290, Checked = opt.Duck };
        var nudDuck = new NumericUpDown { Left = 304, Top = y - 2, Width = 50, Minimum = 1m, Maximum = 40m, DecimalPlaces = 0 };
        nudDuck.Value = (decimal)Math.Max(1, Math.Min(40, opt.DuckDb));
        f.Controls.Add(chkDuck); f.Controls.Add(nudDuck);
        f.Controls.Add(new Label { Text = "dB", Left = 358, Top = y + 2, Width = 30 });
        y += 20;
        f.Controls.Add(new Label { Text = "(volume envelope; both stay up when you talk at the same time)", Left = 30, Top = y, Width = 380, ForeColor = SystemColors.GrayText });
        y += 34;
        var ok = new Button { Text = "Sync", Left = 250, Top = y, Width = 80, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Left = 336, Top = y, Width = 80, DialogResult = DialogResult.Cancel };
        f.Controls.Add(ok); f.Controls.Add(cancel);
        f.AcceptButton = ok; f.CancelButton = cancel;
        if (f.ShowDialog() != DialogResult.OK) return false;
        refTrack = tracks[cb.SelectedIndex];
        opt.SearchSeconds = (double)nud.Value;
        opt.FixDrift = chkDrift.Checked; opt.FixPolarity = chkPol.Checked; opt.PerTalker = chkTalk.Checked;
        opt.Duck = chkDuck.Checked; opt.DuckDb = (double)nudDuck.Value;
        return true;
    }

#endif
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
