/**
 * AutoSwitchMulticam.cs
 *
 * VEGAS Pro 23 script. Reads a CSV switch list (time_seconds,camera_index)
 * produced by analyze_audio_switch.py and applies it to a multicam track:
 * at each switch time it splits the event and sets the active Take to the
 * given camera index.
 *
 * INSTALL
 *   Copy this file into your VEGAS script menu folder, e.g.:
 *     C:\Users\<you>\AppData\Roaming\VEGAS Pro\23.0\Script Menu\
 *   Then in VEGAS: Tools > Scripting > Rescan ScriptMenu Folder, then run it
 *   from Tools > Scripting > AutoSwitchMulticam.
 *
 * BEFORE RUNNING
 *   - Your multicam track must already exist as a single (or few) VideoEvent
 *     with multiple Takes on it (i.e. you already set it up with VEGAS's
 *     Multicam / "Add As Takes" workflow) — this script does not create the
 *     multicam group, it only switches within one that already exists.
 *   - Camera index N in the CSV must correspond to Takes[N] on that track's
 *     events (Take 0 = first take you added, etc). If you're not sure of the
 *     order, run the included "ListTakes" helper further down (see comment)
 *     or just test on a duplicated project first.
 *   - Always test on a COPY of your project. This script edits the timeline
 *     directly and there is no dedicated "undo group" API used here beyond
 *     VEGAS's normal per-script undo step, so Ctrl+Z should revert the whole
 *     run, but a backup costs nothing.
 *
 * NOTES / THINGS TO ADJUST FOR YOUR SYSTEM
 *   - Timecode parsing below builds a string like "01:02:03.456" and passes
 *     it to `new Timecode(...)`. If your Windows locale uses a comma instead
 *     of a period for the sub-second separator, change the format string in
 *     SecondsToTimecode() accordingly (some older VEGAS script examples use
 *     "00:00:20,00").
 *   - This targets the ScriptPortal.Vegas namespace, correct for VEGAS Pro
 *     14 through 23. If you're on VEGAS Pro 13 or earlier, change every
 *     "ScriptPortal.Vegas" below to "Sony.Vegas".
 */

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using ScriptPortal.Vegas;

public class EntryPoint
{
    private Vegas myVegas;

    public void FromVegas(Vegas vegas)
    {
        myVegas = vegas;
        try
        {
            VideoTrack track = ChooseMulticamTrack();
            if (track == null) return;

            string csvPath = ChooseCsvFile();
            if (csvPath == null) return;

            List<SwitchPoint> switches = LoadSwitchList(csvPath);
            if (switches.Count == 0)
            {
                MessageBox.Show("No valid rows found in that CSV.", "Auto Multicam Switch",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            int applied = ApplySwitches(track, switches);
            myVegas.UpdateUI();

            MessageBox.Show(
                string.Format("Done. Applied {0} of {1} switch points on track \"{2}\".",
                    applied, switches.Count, string.IsNullOrEmpty(track.Name) ? "(unnamed)" : track.Name),
                "Auto Multicam Switch", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Error: " + ex.Message + "\n\n" + ex.StackTrace,
                "Auto Multicam Switch", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ---------- Track / file selection ----------

    private VideoTrack ChooseMulticamTrack()
    {
        var candidates = new List<VideoTrack>();
        foreach (Track t in myVegas.Project.Tracks)
        {
            if (!t.IsVideo()) continue;
            VideoTrack vt = (VideoTrack)t;
            bool hasMultiTake = false;
            foreach (TrackEvent te in vt.Events)
            {
                if (te.Takes.Count > 1) { hasMultiTake = true; break; }
            }
            if (hasMultiTake) candidates.Add(vt);
        }

        if (candidates.Count == 0)
        {
            MessageBox.Show(
                "No video track found with multi-take events.\n" +
                "Set up your multicam group first (add the other camera angles as Takes on one event), then run this script.",
                "Auto Multicam Switch", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }

        if (candidates.Count == 1) return candidates[0];

        var names = new List<string>();
        for (int i = 0; i < candidates.Count; i++)
        {
            string label = string.IsNullOrEmpty(candidates[i].Name) ? "(unnamed track)" : candidates[i].Name;
            names.Add((i + 1) + ": " + label);
        }
        string prompt = "Multiple candidate multicam tracks found:\n\n" +
            string.Join("\n", names.ToArray()) + "\n\nEnter the number of the track to use:";
        string input = ShowTextInputDialog("Select Multicam Track", prompt, "1");

        int idx;
        if (!int.TryParse(input, out idx) || idx < 1 || idx > candidates.Count)
        {
            return null; // cancelled or invalid
        }
        return candidates[idx - 1];
    }

    // Small self-contained replacement for Microsoft.VisualBasic.Interaction.InputBox
    // (that assembly isn't guaranteed to be referenced by the VEGAS script host,
    // so we build the same thing out of plain System.Windows.Forms controls).
    private string ShowTextInputDialog(string title, string prompt, string defaultValue)
    {
        using (var form = new Form())
        {
            form.Text = title;
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.MaximizeBox = false;
            form.MinimizeBox = false;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.ClientSize = new Size(420, 150);

            var label = new Label { Text = prompt, Left = 10, Top = 10, Width = 400, Height = 80 };
            var textBox = new TextBox { Left = 10, Top = 95, Width = 120, Text = defaultValue };
            var okButton = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 230, Top = 92, Width = 80 };
            var cancelButton = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 320, Top = 92, Width = 80 };

            form.Controls.Add(label);
            form.Controls.Add(textBox);
            form.Controls.Add(okButton);
            form.Controls.Add(cancelButton);
            form.AcceptButton = okButton;
            form.CancelButton = cancelButton;

            return form.ShowDialog() == DialogResult.OK ? textBox.Text : null;
        }
    }

    private string ChooseCsvFile()
    {
        using (var ofd = new OpenFileDialog())
        {
            ofd.Title = "Select the switch list CSV (time_seconds,camera_index)";
            ofd.Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*";
            if (ofd.ShowDialog() != DialogResult.OK) return null;
            return ofd.FileName;
        }
    }

    // ---------- CSV parsing ----------

    private struct SwitchPoint
    {
        public double TimeSeconds;
        public int CameraIndex;
    }

    private List<SwitchPoint> LoadSwitchList(string path)
    {
        var result = new List<SwitchPoint>();
        var lines = File.ReadAllLines(path);
        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("time_seconds", StringComparison.OrdinalIgnoreCase)) continue; // header
            var parts = line.Split(',');
            if (parts.Length < 2) continue;

            double t;
            int cam;
            if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out t)) continue;
            if (!int.TryParse(parts[1].Trim(), out cam)) continue;

            result.Add(new SwitchPoint { TimeSeconds = t, CameraIndex = cam });
        }
        result.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        return result;
    }

    // ---------- Timeline editing ----------

    private Timecode SecondsToTimecode(double seconds)
    {
        if (seconds < 0) seconds = 0;
        TimeSpan ts = TimeSpan.FromSeconds(seconds);
        string s = string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}.{3:000}",
            (int)ts.TotalHours, ts.Minutes, ts.Seconds, ts.Milliseconds);
        return new Timecode(s);
    }

    private List<TrackEvent> SortedEvents(Track t)
    {
        var list = new List<TrackEvent>();
        foreach (TrackEvent te in t.Events) list.Add(te);
        list.Sort((a, b) =>
        {
            if (a.Start < b.Start) return -1;
            if (a.Start > b.Start) return 1;
            return 0;
        });
        return list;
    }

    private TrackEvent FindEventContaining(Track t, Timecode time)
    {
        foreach (TrackEvent te in SortedEvents(t))
        {
            Timecode end = te.Start + te.Length;
            if (time >= te.Start && time < end) return te;
        }
        return null;
    }

    private TrackEvent FindEventStartingAt(Track t, Timecode time, Timecode tolerance)
    {
        TrackEvent best = null;
        foreach (TrackEvent te in SortedEvents(t))
        {
            Timecode diff = te.Start > time ? te.Start - time : time - te.Start;
            if (diff <= tolerance)
            {
                best = te;
                break;
            }
        }
        return best;
    }

    private void SetActiveTakeSafe(TrackEvent evt, int cameraIndex)
    {
        if (cameraIndex < 0 || cameraIndex >= evt.Takes.Count)
        {
            // Camera index from the CSV doesn't exist as a Take on this
            // event (e.g. CSV was generated for a different / larger set of
            // cameras). Leave the take untouched rather than crash the run.
            return;
        }
        evt.ActiveTake = evt.Takes[cameraIndex];
    }

    private int ApplySwitches(VideoTrack track, List<SwitchPoint> switches)
    {
        int applied = 0;
        Timecode tinyTolerance = new Timecode("00:00:00.010"); // 10ms

        foreach (var sw in switches)
        {
            Timecode splitTime = SecondsToTimecode(sw.TimeSeconds);
            TrackEvent target = FindEventContaining(track, splitTime);
            if (target == null) continue; // switch point falls in a gap - nothing to switch

            Timecode offset = splitTime - target.Start;

            if (offset <= tinyTolerance)
            {
                // Switch point is essentially at the start of this event already.
                SetActiveTakeSafe(target, sw.CameraIndex);
                applied++;
                continue;
            }

            Timecode remaining = (target.Start + target.Length) - splitTime;
            if (remaining <= tinyTolerance)
            {
                // Switch point is essentially at the end of the event; nothing
                // meaningful to split off.
                continue;
            }

            target.Split(offset);

            TrackEvent newEvt = FindEventStartingAt(track, splitTime, tinyTolerance);
            if (newEvt != null)
            {
                SetActiveTakeSafe(newEvt, sw.CameraIndex);
                applied++;
            }
        }
        return applied;
    }
}

/*
 * OPTIONAL HELPER — ListTakes
 * -----------------------------------------------------------------------
 * If you're unsure which Take index corresponds to which camera, save the
 * block below as its own script (ListTakes.cs) and run it on your project;
 * it reports each multi-take event's Take order and media file names.
 *
 * using System;
 * using System.Text;
 * using System.Windows.Forms;
 * using ScriptPortal.Vegas;
 *
 * public class EntryPoint
 * {
 *     public void FromVegas(Vegas vegas)
 *     {
 *         var sb = new StringBuilder();
 *         foreach (Track t in vegas.Project.Tracks)
 *         {
 *             if (!t.IsVideo()) continue;
 *             foreach (TrackEvent te in t.Events)
 *             {
 *                 if (te.Takes.Count <= 1) continue;
 *                 sb.AppendLine("Track: " + t.Name + "  Event start: " + te.Start);
 *                 for (int i = 0; i < te.Takes.Count; i++)
 *                 {
 *                     sb.AppendLine("  Take " + i + ": " + te.Takes[i].MediaPath);
 *                 }
 *             }
 *         }
 *         MessageBox.Show(sb.Length > 0 ? sb.ToString() : "No multi-take events found.");
 *     }
 * }
 */
