/**
 * AutoSwitchMulticamUI.cs
 *
 * All-in-one VEGAS Pro 23 script:
 *   1. Detects your multicam track.
 *   2. Shows a small dialog letting you assign each camera/Take slot to one
 *      of the audio tracks already on your timeline (e.g. each camera's own
 *      mic track sitting below the multicam video track), plus the tuning
 *      knobs (window size, switch threshold, min hold, pre-roll).
 *   3. Internally solos + renders each assigned audio track to a temp WAV,
 *      analyzes loudness over time in C# (no external tools needed), and
 *      applies the resulting cuts to the multicam track (split + set
 *      ActiveTake), including pulling each cut slightly earlier than the
 *      volume trigger (pre-roll) so it feels anticipatory rather than
 *      reactive.
 *   4. Restores every track's original Mute state and deletes the temp WAVs
 *      when done.
 *
 * v1.2 (Dec 2026): reads mic audio straight from source files (WAV natively,
 *   other formats via the bundled ffmpeg) instead of rendering each track;
 *   split screen on "Split screen N" tracks when 2+ people talk at once.
 * v1.1: "Balance mic levels" (per-mic noise floor / speech level + smoothing).
 *
 * INSTALL
 *   Copy into your VEGAS script folder, e.g.:
 *     C:\Users\<you>\AppData\Roaming\VEGAS Pro\23.0\Script Menu\
 *   Tools > Scripting > Rescan ScriptMenu Folder, then run
 *   Tools > Scripting > AutoSwitchMulticamUI.
 *
 * BEFORE RUNNING
 *   - Your multicam group must already exist (one track, events with
 *     multiple Takes — Take 0, Take 1, ... set up via VEGAS's normal
 *     Multicam / "Add As Takes" workflow).
 *   - Each camera's own audio should already be on its own track on the
 *     timeline (that's what you'll be pointing the dialog at).
 *   - WORK ON A COPY OF YOUR PROJECT. This script mutes/unmutes tracks and
 *     performs an internal render as part of its normal operation; if it's
 *     interrupted mid-run (e.g. VEGAS crashes) your tracks could be left
 *     muted from the analysis step — check track Mute states after.
 *
 * HONESTY NOTE ON API RISK
 *   The timeline-editing half of this script (Split / ActiveTake) is built
 *   on the same well-documented calls as AutoSwitchMulticam.cs. The
 *   render-automation half (Vegas.Render, Renderers/Templates, RenderArgs)
 *   is based on community script examples rather than official docs I can
 *   fully verify, and I have not been able to test this against a real
 *   VEGAS Pro 23 install. The two spots most likely to need a tweak on your
 *   system are marked FRAGILE below. If the render step throws, the CSV
 *   workflow in AutoSwitchMulticam.cs + analyze_audio_switch.py is the
 *   fallback that avoids VEGAS's render API entirely.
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
    private bool balanceMics = true;   // v1.1: per-mic level balancing + smoothing
    private double splitMinSeconds = 1.0; // v1.2: split screen when 2+ talk this long (0 = off)

    public void FromVegas(Vegas vegas)
    {
        myVegas = vegas;
        Dictionary<Track, bool> savedMuteStates = null;
        List<string> tempFiles = new List<string>();

        try
        {
            VideoTrack multicamTrack = ChooseMulticamTrack();
            if (multicamTrack == null) return;

            Track companionAudioTrack = FindCompanionAudioTrack();

            int takeCount = MaxTakeCount(multicamTrack);
            List<Track> audioTracks = new List<Track>();
            foreach (Track t in myVegas.Project.Tracks)
                if (t.IsAudio()) audioTracks.Add(t);

            if (audioTracks.Count == 0)
            {
                MessageBox.Show("No audio tracks found in this project.", "Auto Multicam Switch",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            Dictionary<int, Track> mapping;
            double windowSeconds, hysteresisDb, minHoldSeconds, leadSeconds, silenceFloorDb, sustainSeconds;
            if (!ShowMappingDialog(takeCount, audioTracks, out mapping,
                    out windowSeconds, out hysteresisDb, out minHoldSeconds, out leadSeconds, out silenceFloorDb,
                    out sustainSeconds))
                return; // user cancelled

            Timecode rangeStart, rangeLength;
            GetTrackRange(multicamTrack, out rangeStart, out rangeLength);

            // ---- Measure loudness per camera (v1.2: straight from source files when possible) ----
            double rangeSec = rangeLength.ToMilliseconds() / 1000.0;
            int nWindows = Math.Max(1, (int)Math.Floor(rangeSec / windowSeconds));
            string ffmpeg = FindFfmpeg();
            var dbByCam = new Dictionary<int, double[]>();
            var needRender = new Dictionary<int, Track>();
            var notes = new System.Text.StringBuilder();
            int directCount = 0;

            foreach (var kv in mapping)
            {
                string why;
                List<SourcePiece> pieces = PlanDirectRead(kv.Value, rangeStart, rangeLength, out why);
                if (pieces != null && CanReadDirect(pieces, ffmpeg, out why))
                {
                    try
                    {
                        var bins = new LevelBins(nWindows, windowSeconds);
                        foreach (var piece in pieces) ReadPiece(piece, bins, ffmpeg);
                        dbByCam[kv.Key] = bins.ToDb();
                        directCount++;
                        continue;
                    }
                    catch (Exception ex) { why = ex.Message; }
                }
                needRender[kv.Key] = kv.Value;
                notes.Append("\nTrack \"" + kv.Value.Name + "\" was rendered (slower) because " + why + ".");
            }

            if (needRender.Count > 0)
            {
                savedMuteStates = new Dictionary<Track, bool>();
                foreach (Track t in myVegas.Project.Tracks) savedMuteStates[t] = t.Mute;
                foreach (var kv in needRender)
                {
                    string wavPath = Path.Combine(Path.GetTempPath(),
                        "vegas_autoswitch_cam" + kv.Key + "_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".wav");
                    tempFiles.Add(wavPath);
                    RenderTrackSolo(kv.Value, rangeStart, rangeLength, wavPath);
                    dbByCam[kv.Key] = ReadRenderedWavDb(wavPath, nWindows, windowSeconds);
                }
                // Restore tracks right after rendering.
                RestoreMuteStates(savedMuteStates);
                savedMuteStates = null;
            }

            var balanced = BalanceAndSmooth(dbByCam, windowSeconds, silenceFloorDb);
            double decideFloor = silenceFloorDb;
            var decideLevels = dbByCam;
            if (balanceMics)
            {
                decideLevels = balanced;
                decideFloor = SilentLevel + 1; // silence is already marked inside the balanced levels
            }
            var switches = DecideSwitches(decideLevels, windowSeconds, hysteresisDb, minHoldSeconds, decideFloor, leadSeconds, sustainSeconds);

            // ---- Apply to the timeline ----
            int applied = ApplySwitches(multicamTrack, companionAudioTrack, switches, rangeStart);

            int splitEvents = 0, splitCount = 0;
            if (splitMinSeconds > 0)
            {
                var segs = FindOverlaps(balanced, windowSeconds, splitMinSeconds, leadSeconds, nWindows * windowSeconds);
                splitCount = segs.Count;
                splitEvents = ApplySplits(multicamTrack, segs, rangeStart, rangeLength, notes);
            }
            myVegas.UpdateUI();

            string audioNote = companionAudioTrack != null
                ? "\nAlso synced audio track \"" + (string.IsNullOrEmpty(companionAudioTrack.Name) ? "(unnamed)" : companionAudioTrack.Name) + "\"."
                : "";
            MessageBox.Show(
                string.Format("Done. Applied {0} of {1} switch points on track \"{2}\".{3}\n" +
                    "Split screens: {4} (where people talked over each other).\n" +
                    "Mic tracks read directly: {5} of {6}.{7}",
                    applied, switches.Count, string.IsNullOrEmpty(multicamTrack.Name) ? "(unnamed)" : multicamTrack.Name,
                    audioNote, splitCount, directCount, mapping.Count, notes.ToString()),
                "Auto Multicam Switch", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Error: " + ex.Message + "\n\n" + ex.StackTrace,
                "Auto Multicam Switch", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            // Safety net: if we threw between muting and restoring, undo it.
            if (savedMuteStates != null) RestoreMuteStates(savedMuteStates);
            foreach (var f in tempFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { /* best-effort cleanup */ }
            }
        }
    }

    // ================= Track / take discovery =================

    private VideoTrack ChooseMulticamTrack()
    {
        var candidates = new List<VideoTrack>();
        foreach (Track t in myVegas.Project.Tracks)
        {
            if (!t.IsVideo()) continue;
            VideoTrack vt = (VideoTrack)t;
            foreach (TrackEvent te in vt.Events)
            {
                if (te.Takes.Count > 1) { candidates.Add(vt); break; }
            }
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
        if (!int.TryParse(input, out idx) || idx < 1 || idx > candidates.Count) return null;
        return candidates[idx - 1];
    }

    // Looks for an AUDIO track that also has multi-take events (mirroring
    // the video track's camera takes) — the standard way a multicam group's
    // audio is linked to its video in VEGAS. If your camera audio is set up
    // this way, this track needs the exact same Split + ActiveTake
    // treatment as the video track, in lockstep, or its audio never
    // switches even though the video does.
    private Track FindCompanionAudioTrack()
    {
        var candidates = new List<Track>();
        foreach (Track t in myVegas.Project.Tracks)
        {
            if (!t.IsAudio()) continue;
            foreach (TrackEvent te in t.Events)
            {
                if (te.Takes.Count > 1) { candidates.Add(t); break; }
            }
        }

        if (candidates.Count == 0) return null; // no parallel-take audio track found - nothing to sync
        if (candidates.Count == 1) return candidates[0];

        var names = new List<string> { "0: (none - don't auto-switch any audio track)" };
        for (int i = 0; i < candidates.Count; i++)
        {
            string label = string.IsNullOrEmpty(candidates[i].Name) ? "(unnamed track)" : candidates[i].Name;
            names.Add((i + 1) + ": " + label);
        }
        string prompt = "Found multiple audio tracks with multi-take events (possible multicam audio):\n\n" +
            string.Join("\n", names.ToArray()) + "\n\nEnter the number to switch alongside video (or 0 for none):";
        string input = ShowTextInputDialog("Select Multicam Audio Track", prompt, "0");
        int idx;
        if (!int.TryParse(input, out idx) || idx < 0 || idx > candidates.Count) return null;
        return idx == 0 ? null : candidates[idx - 1];
    }

    // Small self-contained replacement for Microsoft.VisualBasic.Interaction.InputBox
    // (that assembly isn't guaranteed to be referenced by the VEGAS script host).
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

    private int MaxTakeCount(VideoTrack track)
    {
        int max = 0;
        foreach (TrackEvent te in track.Events)
            if (te.Takes.Count > max) max = te.Takes.Count;
        return max;
    }

    private void GetTrackRange(Track track, out Timecode start, out Timecode length)
    {
        Timecode minStart = null, maxEnd = null;
        foreach (TrackEvent te in track.Events)
        {
            if (minStart == null || te.Start < minStart) minStart = te.Start;
            Timecode end = te.Start + te.Length;
            if (maxEnd == null || end > maxEnd) maxEnd = end;
        }
        if (minStart == null) throw new Exception("Multicam track has no events.");
        start = minStart;
        length = maxEnd - minStart;
    }

    // ================= Mapping / settings dialog (the "light UI") =================

    // ================= Presets =================

    private struct Preset
    {
        public string Name;
        public double Window, Hysteresis, MinHold, Lead, SilenceFloor, Sustain;
        public bool BuiltIn;
    }

    private static readonly Preset[] BuiltInPresets = new Preset[]
    {
        new Preset { Name = "Default", Window = 0.5, Hysteresis = 3.0, MinHold = 1.5, Lead = 0.3, SilenceFloor = -50.0, Sustain = 0.15, BuiltIn = true },
        new Preset { Name = "Podcast (quiet room)", Window = 0.5, Hysteresis = 2.0, MinHold = 1.0, Lead = 0.2, SilenceFloor = -55.0, Sustain = 0.10, BuiltIn = true },
        new Preset { Name = "Loud room / crosstalk", Window = 0.5, Hysteresis = 5.0, MinHold = 2.0, Lead = 0.3, SilenceFloor = -45.0, Sustain = 0.25, BuiltIn = true },
        new Preset { Name = "Fast cuts", Window = 0.25, Hysteresis = 2.0, MinHold = 0.5, Lead = 0.15, SilenceFloor = -50.0, Sustain = 0.10, BuiltIn = true },
    };

    private string PresetsFilePath()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VEGAS Pro Scripts");
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        return Path.Combine(dir, "AutoSwitchMulticamUI_presets.txt");
    }

    private List<Preset> LoadUserPresets()
    {
        var list = new List<Preset>();
        string path = PresetsFilePath();
        if (!File.Exists(path)) return list;

        foreach (var rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split('|');
            if (parts.Length < 7) continue;

            double w, h, m, l, f, s;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out w)) continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out h)) continue;
            if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out m)) continue;
            if (!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out l)) continue;
            if (!double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out f)) continue;
            if (!double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out s)) continue;

            list.Add(new Preset { Name = parts[0], Window = w, Hysteresis = h, MinHold = m, Lead = l, SilenceFloor = f, Sustain = s, BuiltIn = false });
        }
        return list;
    }

    private void SaveUserPresets(List<Preset> presets)
    {
        var lines = new List<string>();
        foreach (var p in presets)
        {
            lines.Add(string.Join("|", new string[]
            {
                p.Name,
                p.Window.ToString(CultureInfo.InvariantCulture),
                p.Hysteresis.ToString(CultureInfo.InvariantCulture),
                p.MinHold.ToString(CultureInfo.InvariantCulture),
                p.Lead.ToString(CultureInfo.InvariantCulture),
                p.SilenceFloor.ToString(CultureInfo.InvariantCulture),
                p.Sustain.ToString(CultureInfo.InvariantCulture)
            }));
        }
        File.WriteAllLines(PresetsFilePath(), lines.ToArray());
    }

    private void ApplyPreset(Preset p, NumericUpDown numWindow, NumericUpDown numHyst, NumericUpDown numHold,
        NumericUpDown numLead, NumericUpDown numFloor, NumericUpDown numSustain)
    {
        numWindow.Value = (decimal)p.Window;
        numHyst.Value = (decimal)p.Hysteresis;
        numHold.Value = (decimal)p.MinHold;
        numLead.Value = (decimal)p.Lead;
        numFloor.Value = (decimal)p.SilenceFloor;
        numSustain.Value = (decimal)p.Sustain;
    }

    private bool ShowMappingDialog(int takeCount, List<Track> audioTracks, out Dictionary<int, Track> mapping,
        out double windowSeconds, out double hysteresisDb, out double minHoldSeconds, out double leadSeconds,
        out double silenceFloorDb, out double sustainSeconds)
    {
        mapping = new Dictionary<int, Track>();
        windowSeconds = 0.5; hysteresisDb = 3.0; minHoldSeconds = 1.5; leadSeconds = 0.3; silenceFloorDb = -50.0;
        sustainSeconds = 0.15;

        using (var form = new Form())
        {
            form.Text = "Assign Cameras to Audio Tracks";
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.MaximizeBox = false;
            form.MinimizeBox = false;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.AutoScaleMode = AutoScaleMode.Font;

            int y = 12;
            var header = new Label { Text = "Camera (Take) -> Audio track", Left = 12, Top = y, Width = 400, Font = new Font(form.Font, FontStyle.Bold) };
            form.Controls.Add(header);
            y += 24;

            var combos = new ComboBox[takeCount];
            for (int i = 0; i < takeCount; i++)
            {
                var lbl = new Label { Text = "Take " + i + ":", Left = 12, Top = y + 3, Width = 140 };
                var combo = new ComboBox { Left = 160, Top = y, Width = 300, DropDownStyle = ComboBoxStyle.DropDownList };
                combo.Items.Add("(none - never switch to this camera)");
                foreach (var t in audioTracks)
                    combo.Items.Add(string.IsNullOrEmpty(t.Name) ? "(unnamed audio track)" : t.Name);
                combo.SelectedIndex = (i + 1 < combo.Items.Count) ? i + 1 : 0; // best-effort default order
                combos[i] = combo;
                form.Controls.Add(lbl);
                form.Controls.Add(combo);
                y += 28;
            }

            y += 10;
            var sep = new Label { Text = "Tuning", Left = 12, Top = y, Width = 400, Font = new Font(form.Font, FontStyle.Bold) };
            form.Controls.Add(sep);
            y += 22;

            // Reserve this row's vertical spot for the preset controls, but
            // build them *after* the numeric fields below so the event
            // handlers can reference numWindow/numHyst/etc. (C# requires a
            // local variable to be declared before a lambda can capture it).
            int presetRowY = y;
            y += 28;

            var numWindow = AddNumeric(form, "Analysis window (sec)", ref y, 0.5m, 0.1m, 5.0m, 0.1m);
            var numHyst = AddNumeric(form, "Switch threshold (dB)", ref y, 3.0m, 0m, 24m, 0.5m);
            var numHold = AddNumeric(form, "Min hold time (sec)", ref y, 1.5m, 0m, 10m, 0.1m);
            var numLead = AddNumeric(form, "Pre-roll / lead (sec)", ref y, 0.3m, 0m, 3m, 0.05m);
            var numFloor = AddNumeric(form, "Silence floor (dBFS)", ref y, -50m, -80m, -10m, 1m);
            var numSustain = AddNumeric(form, "Click/keystroke guard (sec)", ref y, 0.15m, 0m, 2m, 0.05m);
            var chkBalance = new CheckBox
            {
                Text = "Balance mic levels (stops a hotter mic or bleed from stealing the shot)",
                Left = 12, Top = y, Width = 460, Checked = true
            };
            form.Controls.Add(chkBalance);
            y += 26;
            var numSplit = AddNumeric(form, "Split screen on overlap (sec, 0 = off)", ref y, 1.0m, 0m, 10m, 0.25m);

            // ---- Preset row (label + dropdown + Save As.../Delete) ----
            var allPresets = new List<Preset>(BuiltInPresets);
            allPresets.AddRange(LoadUserPresets());

            var presetLabel = new Label { Text = "Preset:", Left = 12, Top = presetRowY + 3, Width = 55 };
            var presetCombo = new ComboBox { Left = 70, Top = presetRowY, Width = 220, DropDownStyle = ComboBoxStyle.DropDownList };
            foreach (var p in allPresets) presetCombo.Items.Add(p.Name);
            presetCombo.SelectedIndex = 0; // "Default"

            var savePresetButton = new Button { Text = "Save As...", Left = 300, Top = presetRowY - 1, Width = 85 };
            var deletePresetButton = new Button { Text = "Delete", Left = 390, Top = presetRowY - 1, Width = 70 };

            presetCombo.SelectedIndexChanged += delegate
            {
                int idx = presetCombo.SelectedIndex;
                if (idx < 0 || idx >= allPresets.Count) return;
                ApplyPreset(allPresets[idx], numWindow, numHyst, numHold, numLead, numFloor, numSustain);
            };

            savePresetButton.Click += delegate
            {
                string name = ShowTextInputDialog("Save Preset", "Preset name:", "My Preset");
                if (string.IsNullOrEmpty(name)) return;

                var userPresets = LoadUserPresets();
                userPresets.RemoveAll(delegate(Preset up) { return string.Equals(up.Name, name, StringComparison.OrdinalIgnoreCase); });
                userPresets.Add(new Preset
                {
                    Name = name,
                    Window = (double)numWindow.Value,
                    Hysteresis = (double)numHyst.Value,
                    MinHold = (double)numHold.Value,
                    Lead = (double)numLead.Value,
                    SilenceFloor = (double)numFloor.Value,
                    Sustain = (double)numSustain.Value,
                    BuiltIn = false
                });
                SaveUserPresets(userPresets);

                allPresets.Clear();
                allPresets.AddRange(BuiltInPresets);
                allPresets.AddRange(userPresets);
                presetCombo.Items.Clear();
                foreach (var p in allPresets) presetCombo.Items.Add(p.Name);
                presetCombo.SelectedIndex = allPresets.Count - 1;

                MessageBox.Show("Preset \"" + name + "\" saved. It'll show up in this list next time too.",
                    "Auto Multicam Switch", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            deletePresetButton.Click += delegate
            {
                int idx = presetCombo.SelectedIndex;
                if (idx < 0 || idx >= allPresets.Count) return;
                var p = allPresets[idx];
                if (p.BuiltIn)
                {
                    MessageBox.Show("Built-in presets can't be deleted.", "Auto Multicam Switch",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var userPresets = LoadUserPresets();
                userPresets.RemoveAll(delegate(Preset up) { return string.Equals(up.Name, p.Name, StringComparison.OrdinalIgnoreCase); });
                SaveUserPresets(userPresets);

                allPresets.Clear();
                allPresets.AddRange(BuiltInPresets);
                allPresets.AddRange(userPresets);
                presetCombo.Items.Clear();
                foreach (var pr in allPresets) presetCombo.Items.Add(pr.Name);
                presetCombo.SelectedIndex = 0;
                ApplyPreset(allPresets[0], numWindow, numHyst, numHold, numLead, numFloor, numSustain);

                MessageBox.Show("Preset \"" + p.Name + "\" deleted.", "Auto Multicam Switch",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            form.Controls.Add(presetLabel);
            form.Controls.Add(presetCombo);
            form.Controls.Add(savePresetButton);
            form.Controls.Add(deletePresetButton);

            y += 12;
            var okButton = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 300, Top = y, Width = 75 };
            var cancelButton = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 385, Top = y, Width = 75 };
            form.Controls.Add(okButton);
            form.Controls.Add(cancelButton);
            form.AcceptButton = okButton;
            form.CancelButton = cancelButton;
            form.ClientSize = new Size(480, y + 45);

            if (form.ShowDialog() != DialogResult.OK) return false;

            for (int i = 0; i < takeCount; i++)
            {
                int sel = combos[i].SelectedIndex;
                if (sel > 0) mapping[i] = audioTracks[sel - 1];
            }
            windowSeconds = (double)numWindow.Value;
            hysteresisDb = (double)numHyst.Value;
            minHoldSeconds = (double)numHold.Value;
            leadSeconds = (double)numLead.Value;
            silenceFloorDb = (double)numFloor.Value;
            sustainSeconds = (double)numSustain.Value;
            balanceMics = chkBalance.Checked;
            splitMinSeconds = (double)numSplit.Value;

            if (mapping.Count < 2)
            {
                MessageBox.Show("Assign at least 2 camera slots to audio tracks.", "Auto Multicam Switch",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            return true;
        }
    }

    private NumericUpDown AddNumeric(Form form, string label, ref int y, decimal value, decimal min, decimal max, decimal increment)
    {
        var lbl = new Label { Text = label, Left = 12, Top = y + 3, Width = 220 };
        var num = new NumericUpDown
        {
            Left = 240, Top = y, Width = 100, DecimalPlaces = 2,
            Minimum = min, Maximum = max, Increment = increment, Value = value
        };
        form.Controls.Add(lbl);
        form.Controls.Add(num);
        y += 26;
        return num;
    }


    // ================= Rendering (FRAGILE — see header note) =================

    private void RestoreMuteStates(Dictionary<Track, bool> states)
    {
        foreach (var kv in states) kv.Key.Mute = kv.Value;
    }

    private void RenderTrackSolo(Track track, Timecode start, Timecode length, string outPath)
    {
        foreach (Track t in myVegas.Project.Tracks) t.Mute = (t != track);

        // FRAGILE: locating a usable WAV render template. This walks all
        // registered renderers looking for one whose file type mentions
        // "wave", and takes its first valid template. If your VEGAS build
        // reports this differently, replace this block with an explicit
        // lookup, e.g. myVegas.Renderers.FindByRendererID(<id>) for the
        // "Wave (Microsoft)" renderer on your system.
        Renderer waveRenderer = null;
        RenderTemplate waveTemplate = null;
        foreach (Renderer r in myVegas.Renderers)
        {
            if (r.FileTypeName == null || r.FileTypeName.ToLowerInvariant().IndexOf("wave") < 0) continue;
            foreach (RenderTemplate t in r.Templates)
            {
                if (t.IsValid()) { waveRenderer = r; waveTemplate = t; break; }
            }
            if (waveTemplate != null) break;
        }
        GC.KeepAlive(waveRenderer); // kept for readability/debugging; not otherwise used
        if (waveTemplate == null)
            throw new Exception("Couldn't find a valid WAV render template on this system. " +
                "Try the manual CSV workflow (analyze_audio_switch.py) instead.");

        // FRAGILE: the RenderArgs property that accepts a RenderTemplate has
        // been referred to as both `RenderTemplate` and `Template` in
        // different VEGAS scripting eras. If this line fails to compile,
        // try `args.Template = waveTemplate;` instead.
        RenderArgs args = new RenderArgs();
        args.OutputFile = outPath;
        args.RenderTemplate = waveTemplate;
        args.Start = start;
        args.Length = length;

        RenderStatus status = myVegas.Render(args);
        if (status != RenderStatus.Complete)
            throw new Exception("Render did not complete for track \"" + track.Name + "\" (status: " + status + ").");
    }

    // ================= WAV reading + loudness analysis =================

    private float[] ReadWavMono(string path, out int sampleRate)
    {
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
        using (var br = new BinaryReader(fs))
        {
            if (new string(br.ReadChars(4)) != "RIFF") throw new Exception("Not a RIFF file: " + path);
            br.ReadInt32();
            if (new string(br.ReadChars(4)) != "WAVE") throw new Exception("Not a WAVE file: " + path);

            int channels = 0, sr = 0, bitsPerSample = 0, audioFormat = 1;
            byte[] data = null;

            while (fs.Position < fs.Length - 8)
            {
                string chunkId = new string(br.ReadChars(4));
                int chunkSize = br.ReadInt32();
                long chunkStart = fs.Position;

                if (chunkId == "fmt ")
                {
                    audioFormat = br.ReadInt16();
                    channels = br.ReadInt16();
                    sr = br.ReadInt32();
                    br.ReadInt32();
                    br.ReadInt16();
                    bitsPerSample = br.ReadInt16();
                }
                else if (chunkId == "data")
                {
                    data = br.ReadBytes(chunkSize);
                }

                fs.Position = chunkStart + chunkSize + (chunkSize % 2);
            }

            if (data == null) throw new Exception("No data chunk found in " + path);

            sampleRate = sr;
            int bytesPerSample = bitsPerSample / 8;
            int frameCount = data.Length / bytesPerSample / channels;
            var mono = new float[frameCount];
            int idx = 0;
            for (int f = 0; f < frameCount; f++)
            {
                double sum = 0;
                for (int c = 0; c < channels; c++)
                {
                    double v;
                    if (audioFormat == 3 && bitsPerSample == 32)
                    {
                        v = BitConverter.ToSingle(data, idx); idx += 4;
                    }
                    else if (bitsPerSample == 16)
                    {
                        v = BitConverter.ToInt16(data, idx) / 32768.0; idx += 2;
                    }
                    else if (bitsPerSample == 24)
                    {
                        int b0 = data[idx], b1 = data[idx + 1], b2 = data[idx + 2];
                        int val = (b2 << 16) | (b1 << 8) | b0;
                        if ((val & 0x800000) != 0) val |= unchecked((int)0xFF000000);
                        v = val / 8388608.0; idx += 3;
                    }
                    else if (bitsPerSample == 32)
                    {
                        v = BitConverter.ToInt32(data, idx) / 2147483648.0; idx += 4;
                    }
                    else
                    {
                        throw new Exception("Unsupported WAV bit depth: " + bitsPerSample);
                    }
                    sum += v;
                }
                mono[f] = (float)(sum / channels);
            }
            return mono;
        }
    }

    private double[] RmsDbWindows(float[] samples, int sampleRate, double windowSeconds)
    {
        int win = Math.Max(1, (int)Math.Round(windowSeconds * sampleRate));
        int nWindows = samples.Length / win;
        var result = new double[nWindows];
        for (int w = 0; w < nWindows; w++)
        {
            double sumSq = 0;
            int baseIdx = w * win;
            for (int i = 0; i < win; i++)
            {
                double s = samples[baseIdx + i];
                sumSq += s * s;
            }
            double rms = Math.Sqrt(sumSq / win);
            result[w] = 20.0 * Math.Log10(Math.Max(rms, 1e-9));
        }
        return result;
    }

    // ================= Mic balancing (v1.1) =================
    //
    // Raw "loudest mic wins" breaks when mics have different gains, or when a
    // quiet talker's voice bleeds into a louder neighbour's mic. Each mic is
    // instead measured against ITSELF:
    //   - its noise floor  = 10th percentile of its window levels
    //   - its speech level = 90th percentile of the windows clearly above that floor
    // A window counts as "talking" only if it is >= 8 dB over the mic's own
    // floor (and over the absolute silence floor); levels are then re-expressed
    // relative to that mic's speech level, so every person's normal talking
    // volume sits around 0 dB. Bleed from someone else lands well below 0.
    // Levels are also smoothed (power average over ~0.3 s) so a single "uh-huh",
    // laugh or click can't outweigh sustained speech.
    private const double SilentLevel = -1000.0;

    private Dictionary<int, double[]> BalanceAndSmooth(Dictionary<int, double[]> dbByCam, double windowSeconds, double silenceFloorDb)
    {
        var result = new Dictionary<int, double[]>();
        int half = Math.Max(0, (int)Math.Round(0.15 / windowSeconds)); // ~0.3 s total span
        foreach (var kv in dbByCam)
        {
            double[] db = kv.Value;
            int n = db.Length;
            var smooth = new double[n];
            for (int i = 0; i < n; i++)
            {
                double sum = 0; int cnt = 0;
                for (int j = i - half; j <= i + half; j++)
                {
                    if (j < 0 || j >= n) continue;
                    sum += Math.Pow(10.0, db[j] / 10.0); cnt++;
                }
                smooth[i] = 10.0 * Math.Log10(Math.Max(sum / Math.Max(1, cnt), 1e-18));
            }

            double floor = Percentile(smooth, 0.10);
            double talkGate = Math.Max(floor + 8.0, silenceFloorDb);
            var talking = new List<double>();
            foreach (double v in smooth) if (v >= talkGate) talking.Add(v);
            double speech = talking.Count >= 5 ? Percentile(talking.ToArray(), 0.90) : Percentile(smooth, 0.99);
            if (speech <= talkGate) speech = talkGate + 6.0;

            var rel = new double[n];
            for (int i = 0; i < n; i++)
                rel[i] = smooth[i] >= talkGate ? smooth[i] - speech : SilentLevel;
            result[kv.Key] = rel;
        }
        return result;
    }

    private static double Percentile(double[] values, double q)
    {
        if (values.Length == 0) return -120.0;
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        int idx = (int)Math.Round(q * (copy.Length - 1));
        if (idx < 0) idx = 0;
        if (idx >= copy.Length) idx = copy.Length - 1;
        return copy[idx];
    }

    private List<Tuple<double, int>> DecideSwitches(Dictionary<int, double[]> dbByCam, double windowSeconds,
        double hysteresisDb, double minHoldSeconds, double silenceFloorDb, double leadSeconds, double sustainSeconds)
    {
        var camIndices = new List<int>(dbByCam.Keys);
        camIndices.Sort();

        int nWindows = int.MaxValue;
        foreach (var arr in dbByCam.Values)
            if (arr.Length < nWindows) nWindows = arr.Length;

        int minHoldWindows = Math.Max(1, (int)Math.Round(minHoldSeconds / windowSeconds));
        // Click/keystroke guard: a candidate must win this many *consecutive*
        // windows before it's allowed to take over. Any positive sustain
        // value forces at least 2 windows, since "1 consecutive window" is
        // the same as no guard at all (a single loud window would still
        // pass immediately).
        int sustainWindows = sustainSeconds > 0
            ? Math.Max(2, (int)Math.Ceiling(sustainSeconds / windowSeconds))
            : 1;

        var rawSwitches = new List<Tuple<int, int>>(); // (windowIndex, camIndex)
        int currentCam = -1;
        int windowsSinceSwitch = 0;
        int pendingCandidate = -1;
        int pendingCount = 0;

        for (int w = 0; w < nWindows; w++)
        {
            int candidate = camIndices[0];
            double candidateLevel = double.NegativeInfinity;
            foreach (var c in camIndices)
            {
                double lvl = dbByCam[c][w];
                if (lvl > candidateLevel) { candidateLevel = lvl; candidate = c; }
            }

            if (currentCam == -1)
            {
                currentCam = candidateLevel > silenceFloorDb ? candidate : camIndices[0];
                rawSwitches.Add(Tuple.Create(0, currentCam));
                windowsSinceSwitch = 0;
                pendingCandidate = -1;
                pendingCount = 0;
                continue;
            }

            windowsSinceSwitch++;

            if (candidate == currentCam)
            {
                pendingCandidate = -1;
                pendingCount = 0;
                continue;
            }

            // Track how many consecutive windows this same candidate has
            // been winning. A single-window spike (click, keystroke) never
            // builds a streak, because the next window falls back to
            // whoever's actually talking.
            if (candidate == pendingCandidate) pendingCount++;
            else { pendingCandidate = candidate; pendingCount = 1; }

            double currentLevel = dbByCam[currentCam][w];
            bool loudEnough = candidateLevel > silenceFloorDb;
            bool clearlyLouder = (candidateLevel - currentLevel) >= hysteresisDb;
            bool heldLongEnough = windowsSinceSwitch >= minHoldWindows;
            bool sustainedEnough = pendingCount >= sustainWindows;

            if (loudEnough && clearlyLouder && heldLongEnough && sustainedEnough)
            {
                rawSwitches.Add(Tuple.Create(w, candidate));
                currentCam = candidate;
                windowsSinceSwitch = 0;
                pendingCandidate = -1;
                pendingCount = 0;
            }
        }

        var result = new List<Tuple<double, int>>();
        double lastTime = double.NegativeInfinity;
        for (int i = 0; i < rawSwitches.Count; i++)
        {
            double t = rawSwitches[i].Item1 * windowSeconds;
            if (i > 0) t -= leadSeconds; // pre-roll; the very first switch stays at the start
            if (t < 0) t = 0;
            if (t <= lastTime) t = lastTime + 0.01;
            result.Add(Tuple.Create(t, rawSwitches[i].Item2));
            lastTime = t;
        }

        // Final safety net: guarantee no resulting segment is shorter than
        // minHoldSeconds, full stop. The window-by-window logic above
        // already tries to enforce this, but the pre-roll shift treats the
        // very first switch differently from the rest (deliberately not
        // shifted), which can compress just that one boundary — and this
        // catches any other edge case too, rather than enumerating them.
        if (result.Count > 1)
        {
            var filtered = new List<Tuple<double, int>> { result[0] };
            for (int i = 1; i < result.Count; i++)
            {
                if (result[i].Item1 - filtered[filtered.Count - 1].Item1 < minHoldSeconds) continue;
                filtered.Add(result[i]);
            }
            result = filtered;
        }

        // The check above only guards gaps BETWEEN switches - it never
        // checked the very last segment, which runs from the final switch
        // to the end of the analyzed range rather than to a "next switch".
        // That's a real, confirmed gap (found via fuzz testing): if the
        // last speaker change happens shortly before the range ends, that
        // final segment could be shorter than minHoldSeconds with nothing
        // catching it. Trim trailing switches until the final segment is
        // long enough too (falling back to whichever camera was active
        // before it).
        double totalDuration = nWindows * windowSeconds;
        while (result.Count > 1)
        {
            double lastGap = totalDuration - result[result.Count - 1].Item1;
            if (lastGap < minHoldSeconds) result.RemoveAt(result.Count - 1);
            else break;
        }

        return result;
    }

    // ================= Timeline editing =================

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
        list.Sort((a, b) => a.Start < b.Start ? -1 : (a.Start > b.Start ? 1 : 0));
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
        foreach (TrackEvent te in SortedEvents(t))
        {
            Timecode diff = te.Start > time ? te.Start - time : time - te.Start;
            if (diff <= tolerance) return te;
        }
        return null;
    }

    private void SetActiveTakeSafe(TrackEvent evt, int cameraIndex)
    {
        if (cameraIndex < 0 || cameraIndex >= evt.Takes.Count) return;
        evt.ActiveTake = evt.Takes[cameraIndex];
    }

    private int ApplySwitches(Track videoTrack, Track companionAudioTrack, List<Tuple<double, int>> switches, Timecode rangeStart)
    {
        int applied = 0;
        Timecode tinyTolerance = new Timecode("00:00:00.010");

        foreach (var sw in switches)
        {
            Timecode splitTime = rangeStart + SecondsToTimecode(sw.Item1);

            if (ApplySwitchToTrack(videoTrack, splitTime, sw.Item2, tinyTolerance)) applied++;

            // Apply the identical cut to the companion audio track too, so
            // its audio switches in lockstep with the video. Take index N
            // is assumed to correspond to the same camera on both tracks.
            if (companionAudioTrack != null)
                ApplySwitchToTrack(companionAudioTrack, splitTime, sw.Item2, tinyTolerance);
        }
        return applied;
    }

    private bool ApplySwitchToTrack(Track track, Timecode splitTime, int cameraIndex, Timecode tinyTolerance)
    {
        TrackEvent target = FindEventContaining(track, splitTime);
        if (target == null) return false;

        Timecode offset = splitTime - target.Start;

        if (offset <= tinyTolerance)
        {
            SetActiveTakeSafe(target, cameraIndex);
            return true;
        }

        Timecode remaining = (target.Start + target.Length) - splitTime;
        if (remaining <= tinyTolerance) return false;

        target.Split(offset);

        TrackEvent newEvt = FindEventStartingAt(track, splitTime, tinyTolerance);
        if (newEvt != null)
        {
            SetActiveTakeSafe(newEvt, cameraIndex);
            return true;
        }
        return false;
    }
    // =====================================================================
    // v1.2: FAST ANALYSIS - read each mic's audio straight from its source
    // files instead of rendering the track.
    // =====================================================================
    //
    // For every audio event on a mic track the script finds the media file and
    // the part of it the event plays, then measures loudness from that file
    // directly:
    //   - .wav files are read natively (no tools needed, very fast);
    //   - anything else (camera .mp4/.mov audio, .mp3, ...) is decoded with
    //     ffmpeg, bundled in %LOCALAPPDATA%\BennysVegasTools\AutoSwitchMulticam\
    //     (or found on PATH), at 16 kHz mono, which is far quicker than a render.
    // Event Channels settings (left only / right only) are honoured, so two mics
    // recorded onto the L/R channels of one file still count as two mics.
    // Volume envelopes, fades and track FX are ignored on purpose: the mic
    // balancing already copes with gain differences.
    // If a track has anything this can't follow (changed playback rate,
    // generated media, missing file, no ffmpeg for a non-WAV file), just that
    // track falls back to the old solo-render method.

    private const int AnalysisRate = 16000;

    // energy[w] accumulates sum(sample^2)/sampleRate for timeline window w.
    private sealed class LevelBins
    {
        public readonly double[] Energy;
        public readonly double Win;
        public LevelBins(int n, double win) { Energy = new double[n]; Win = win; }

        public double[] ToDb()
        {
            var db = new double[Energy.Length];
            for (int i = 0; i < db.Length; i++)
                db[i] = 10.0 * Math.Log10(Math.Max(Energy[i] / Win, 1e-18));
            return db;
        }
    }

    // Feeds a block of mono samples that start at timeline second t0 (relative
    // to the analysis range) into the bins.
    private sealed class BinFeeder
    {
        private readonly LevelBins bins;
        private readonly double t0;
        private readonly int sr;
        private long frame;
        private int bin = -2;
        private long nextBoundary;
        public BinFeeder(LevelBins b, double startSec, int sampleRate) { bins = b; t0 = startSec; sr = sampleRate; }

        public void Add(double s)
        {
            if (frame >= nextBoundary || bin == -2)
            {
                double t = t0 + (double)frame / sr;
                bin = (int)Math.Floor(t / bins.Win);
                nextBoundary = (long)Math.Ceiling(((bin + 1) * bins.Win - t0) * sr);
                if (nextBoundary <= frame) nextBoundary = frame + 1;
            }
            if (bin >= 0 && bin < bins.Energy.Length) bins.Energy[bin] += s * s / sr;
            frame++;
        }
    }

    private enum ChanPick { Mix, LeftOnly, RightOnly }

    private sealed class SourcePiece
    {
        public string Path;
        public int AudioStreamIndex;   // among the file's audio streams
        public double MediaStartSec;   // where in the file the piece starts
        public double DurationSec;
        public double TimelineSec;     // where it lands, relative to the range start
        public ChanPick Channels;
    }

    // Works out which file pieces a mic track plays over the range. Returns
    // null (with a reason) if the track can't be read directly.
    private List<SourcePiece> PlanDirectRead(Track track, Timecode rangeStart, Timecode rangeLength, out string reason)
    {
        reason = null;
        var pieces = new List<SourcePiece>();
        double rs = rangeStart.ToMilliseconds() / 1000.0;
        double re = rs + rangeLength.ToMilliseconds() / 1000.0;

        foreach (TrackEvent te in track.Events)
        {
            AudioEvent ae = te as AudioEvent;
            if (ae == null || ae.Mute) continue;
            double es = ae.Start.ToMilliseconds() / 1000.0;
            double ee = es + ae.Length.ToMilliseconds() / 1000.0;
            double a = Math.Max(es, rs), b = Math.Min(ee, re);
            if (b - a < 0.001) continue;

            if (Math.Abs(ae.PlaybackRate - 1.0) > 0.0001) { reason = "an event has a changed playback rate"; return null; }
            Take take = ae.ActiveTake;
            if (take == null || take.Media == null) continue;
            Media media = take.Media;
            if (media.IsGenerated()) { reason = "an event uses generated media"; return null; }
            string path = media.FilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) { reason = "a media file is missing or offline"; return null; }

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
            if (remap == "None" || remap == "Mono" || remap == "Swap") pick = ChanPick.Mix;
            else if (remap.IndexOf("DisableRight", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     remap.IndexOf("MuteRight", StringComparison.OrdinalIgnoreCase) >= 0) pick = ChanPick.LeftOnly;
            else if (remap.IndexOf("DisableLeft", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     remap.IndexOf("MuteLeft", StringComparison.OrdinalIgnoreCase) >= 0) pick = ChanPick.RightOnly;
            else { reason = "an event uses channel setting \"" + remap + "\""; return null; }

            pieces.Add(new SourcePiece
            {
                Path = path,
                AudioStreamIndex = found,
                MediaStartSec = take.Offset.ToMilliseconds() / 1000.0 + (a - es),
                DurationSec = b - a,
                TimelineSec = a - rs,
                Channels = pick
            });
        }
        return pieces;
    }

    private static int GuessAudioStreamIndex(Media media, MediaStream wanted)
    {
        // Wrapper objects may not compare equal by reference; fall back to the
        // stream's own Index property (via reflection, in case it's absent).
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

    private static bool IsWavFile(string path)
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

    private static string FindFfmpeg()
    {
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BennysVegasTools", "AutoSwitchMulticam", "ffmpeg.exe");
        if (File.Exists(local)) return local;
        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathVar.Split(';'))
        {
            try
            {
                string p = Path.Combine(dir.Trim().Trim('"'), "ffmpeg.exe");
                if (File.Exists(p)) return p;
            }
            catch (Exception) { }
        }
        return null;
    }

    private static bool CanReadDirect(List<SourcePiece> pieces, string ffmpeg, out string reason)
    {
        reason = null;
        foreach (var p in pieces)
            if (!IsWavFile(p.Path) && ffmpeg == null)
            {
                reason = Path.GetFileName(p.Path) + " isn't a WAV and ffmpeg wasn't found";
                return false;
            }
        return true;
    }

    private void ReadPiece(SourcePiece p, LevelBins bins, string ffmpeg)
    {
        if (IsWavFile(p.Path)) ReadWavPiece(p, bins);
        else ReadFfmpegPiece(p, bins, ffmpeg);
    }

    // Streams the needed part of a WAV file straight into the bins (no
    // whole-file buffering, so long episodes don't eat gigabytes of memory).
    private static void ReadWavPiece(SourcePiece p, LevelBins bins)
    {
        int channels, sr, bits, fmt;
        long dataStart, dataLen;
        using (var fs = new FileStream(p.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
        {
            ParseWavHeader(fs, out channels, out sr, out bits, out fmt, out dataStart, out dataLen);
            StreamWavData(fs, channels, sr, bits, fmt, dataStart, dataLen, p.MediaStartSec, p.DurationSec,
                p.Channels, new BinFeeder(bins, p.TimelineSec, sr));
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
                if (fmt == 0xFFFE && size >= 40)   // WAVE_FORMAT_EXTENSIBLE: real format is in the sub-format GUID
                {
                    br.ReadUInt16(); br.ReadUInt16(); br.ReadUInt32();
                    fmt = br.ReadUInt16();
                }
            }
            else if (id == "data")
            {
                dataStart = start;
                dataLen = (size == 0xFFFFFFFF || start + size > fs.Length) ? fs.Length - start : size;
                break;
            }
            fs.Position = start + size + (size % 2);
        }
        if (dataStart < 0 || channels <= 0 || sr <= 0) throw new Exception("Unreadable WAV file");
        if (!(fmt == 1 && (bits == 16 || bits == 24 || bits == 32 || bits == 8)) && !(fmt == 3 && (bits == 32 || bits == 64)))
            throw new Exception("Unsupported WAV format (" + fmt + ", " + bits + "-bit)");
    }

    private static void StreamWavData(FileStream fs, int channels, int sr, int bits, int fmt, long dataStart, long dataLen,
        double startSec, double durSec, ChanPick pick, BinFeeder feeder)
    {
        int bps = bits / 8, frameBytes = bps * channels;
        long totalFrames = dataLen / frameBytes;
        long first = Math.Max(0, (long)Math.Round(startSec * sr));
        long count = Math.Min(totalFrames - first, (long)Math.Round(durSec * sr));
        if (count <= 0) return;
        fs.Position = dataStart + first * frameBytes;

        int chunkFrames = 16384;
        var buf = new byte[chunkFrames * frameBytes];
        int cFirst = 0, cLast = channels - 1;
        if (channels >= 2 && pick == ChanPick.LeftOnly) { cFirst = 0; cLast = 0; }
        if (channels >= 2 && pick == ChanPick.RightOnly) { cFirst = 1; cLast = 1; }
        double norm = 1.0 / (cLast - cFirst + 1);

        long done = 0;
        while (done < count)
        {
            int want = (int)Math.Min(chunkFrames, count - done);
            int got = fs.Read(buf, 0, want * frameBytes);
            int frames = got / frameBytes;
            if (frames <= 0) break;
            for (int f = 0; f < frames; f++)
            {
                double sum = 0;
                int fb = f * frameBytes;
                for (int c = cFirst; c <= cLast; c++)
                    sum += DecodeSample(buf, fb + c * bps, bits, fmt);
                feeder.Add(sum * norm);
            }
            done += frames;
        }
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
            default: return (d[i] - 128) / 128.0;   // 8-bit is unsigned
        }
    }

    private static void ReadFfmpegPiece(SourcePiece p, LevelBins bins, string ffmpeg)
    {
        string chan = p.Channels == ChanPick.LeftOnly ? "-af pan=mono|c0=c0 "
                    : p.Channels == ChanPick.RightOnly ? "-af pan=mono|c0=c1 " : "-ac 1 ";
        string args = string.Format(CultureInfo.InvariantCulture,
            "-nostdin -v error -ss {0:0.###} -t {1:0.###} -i \"{2}\" -map 0:a:{3} -vn {4}-ar {5} -f s16le -",
            p.MediaStartSec, p.DurationSec, p.Path, p.AudioStreamIndex, chan, AnalysisRate);
        var psi = new System.Diagnostics.ProcessStartInfo(ffmpeg, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using (var proc = System.Diagnostics.Process.Start(psi))
        {
            var err = new StringBuilderHolder();
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) err.Append(e.Data); };
            proc.BeginErrorReadLine();
            var feeder = new BinFeeder(bins, p.TimelineSec, AnalysisRate);
            Stream o = proc.StandardOutput.BaseStream;
            var buf = new byte[65536];
            int carry = 0;
            while (true)
            {
                int got = o.Read(buf, carry, buf.Length - carry);
                if (got <= 0) break;
                int total = carry + got;
                int usable = total - (total % 2);
                for (int i = 0; i < usable; i += 2) feeder.Add(BitConverter.ToInt16(buf, i) / 32768.0);
                carry = total - usable;
                if (carry > 0) buf[0] = buf[usable];
            }
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new Exception("ffmpeg couldn't read " + Path.GetFileName(p.Path) + ": " + err.Text);
        }
    }

    private sealed class StringBuilderHolder
    {
        private readonly System.Text.StringBuilder sb = new System.Text.StringBuilder();
        public void Append(string s) { lock (sb) { if (sb.Length < 600) sb.AppendLine(s); } }
        public string Text { get { lock (sb) return sb.ToString().Trim(); } }
    }

    // The fallback path's rendered WAV goes through the same streaming reader.
    private static double[] ReadRenderedWavDb(string path, int nWindows, double win)
    {
        var bins = new LevelBins(nWindows, win);
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
        {
            int channels, sr, bits, fmt; long ds, dl;
            ParseWavHeader(fs, out channels, out sr, out bits, out fmt, out ds, out dl);
            StreamWavData(fs, channels, sr, bits, fmt, ds, dl, 0, nWindows * win + 1, ChanPick.Mix,
                new BinFeeder(bins, 0, sr));
        }
        return bins.ToDb();
    }

    // =====================================================================
    // v1.2: SPLIT SCREEN when two or more people talk at once
    // =====================================================================
    //
    // Uses the balanced per-mic levels (each mic relative to its own normal
    // talking level). A mic counts as "talking" when it is within
    // OverlapActiveDb of its own speech level. Wherever 2+ mics talk together
    // for at least the chosen time, the people involved are shown side by side
    // (or stacked, for a vertical project; 2x2 for four) on "Split screen N"
    // tracks placed directly above the multicam track. Those events are plain
    // video events built from the same camera takes, so the multicam cuts
    // underneath stay untouched and you can delete/trim splits freely.
    // Each split event is framed with Pan/Crop alone (zoomed-out window, the
    // area outside the source is transparent), so no Track Motion is used.

    private const double OverlapActiveDb = -9.0;
    private const string SplitTrackPrefix = "Split screen ";

    private sealed class SplitSeg
    {
        public double Start, End;   // seconds relative to the range start
        public List<int> Cams = new List<int>();
    }

    private List<SplitSeg> FindOverlaps(Dictionary<int, double[]> rel, double win, double minOverlapSec,
        double leadSec, double totalSec)
    {
        var segs = new List<SplitSeg>();
        if (minOverlapSec <= 0 || rel.Count < 2) return segs;
        var cams = new List<int>(rel.Keys);
        cams.Sort();
        int n = int.MaxValue;
        foreach (var arr in rel.Values) n = Math.Min(n, arr.Length);

        var overlap = new bool[n];
        for (int w = 0; w < n; w++)
        {
            int c = 0;
            foreach (int cam in cams) if (rel[cam][w] >= OverlapActiveDb) c++;
            overlap[w] = c >= 2;
        }
        // Bridge short gaps (people breathe; a back-and-forth argument is one overlap).
        int gap = Math.Max(1, (int)Math.Round(0.6 / win));
        int lastOn = -1;
        for (int w = 0; w < n; w++)
        {
            if (!overlap[w]) continue;
            if (lastOn >= 0 && w - lastOn - 1 > 0 && w - lastOn - 1 <= gap)
                for (int k = lastOn + 1; k < w; k++) overlap[k] = true;
            lastOn = w;
        }

        int minWin = Math.Max(1, (int)Math.Round(minOverlapSec / win));
        int i = 0;
        while (i < n)
        {
            if (!overlap[i]) { i++; continue; }
            int j = i;
            while (j < n && overlap[j]) j++;
            if (j - i >= minWin)
            {
                var counts = new List<KeyValuePair<int, int>>();
                foreach (int cam in cams)
                {
                    int cnt = 0;
                    for (int w = i; w < j; w++) if (rel[cam][w] >= OverlapActiveDb) cnt++;
                    if (cnt >= 0.3 * (j - i)) counts.Add(new KeyValuePair<int, int>(cam, cnt));
                }
                counts.Sort((x, y) => y.Value.CompareTo(x.Value));
                if (counts.Count >= 2)
                {
                    var seg = new SplitSeg();
                    for (int k = 0; k < counts.Count && k < 4; k++) seg.Cams.Add(counts[k].Key);
                    seg.Cams.Sort();
                    seg.Start = Math.Max(0, i * win - leadSec);
                    seg.End = Math.Min(totalSec, j * win + 0.25);
                    if (segs.Count > 0 && seg.Start < segs[segs.Count - 1].End)
                    {
                        var prev = segs[segs.Count - 1];
                        if (SameCams(prev.Cams, seg.Cams)) { prev.End = seg.End; seg = null; }
                        else seg.Start = prev.End;
                    }
                    if (seg != null && seg.End - seg.Start >= minOverlapSec * 0.5) segs.Add(seg);
                }
            }
            i = j;
        }
        return segs;
    }

    private static bool SameCams(List<int> a, List<int> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
        return true;
    }

    // Output-frame slots (pixels, y down) for k people.
    private static List<RectangleF> SplitSlots(int k, double W, double H)
    {
        var r = new List<RectangleF>();
        bool portrait = H > W;
        if (k == 4)
        {
            float hw = (float)(W / 2), hh = (float)(H / 2);
            r.Add(new RectangleF(0, 0, hw, hh)); r.Add(new RectangleF(hw, 0, hw, hh));
            r.Add(new RectangleF(0, hh, hw, hh)); r.Add(new RectangleF(hw, hh, hw, hh));
            return r;
        }
        for (int i = 0; i < k; i++)
        {
            if (portrait) r.Add(new RectangleF(0, (float)(H * i / k), (float)W, (float)(H / k)));
            else r.Add(new RectangleF((float)(W * i / k), 0, (float)(W / k), (float)H));
        }
        return r;
    }

    private VideoTrack GetOrCreateSplitTrack(int number, VideoTrack multicamTrack)
    {
        string name = SplitTrackPrefix + number;
        foreach (Track t in myVegas.Project.Tracks)
            if (t.IsVideo() && t.Name == name) return (VideoTrack)t;

        VideoTrack track = null;
        int index = multicamTrack.Index;   // insert ABOVE the multicam track so it covers it
        try
        {
            var ctor = typeof(VideoTrack).GetConstructor(new Type[] { typeof(Project), typeof(int), typeof(string) });
            if (ctor != null) track = (VideoTrack)ctor.Invoke(new object[] { myVegas.Project, index, name });
            else
            {
                ctor = typeof(VideoTrack).GetConstructor(new Type[] { typeof(int), typeof(string) });
                if (ctor != null) track = (VideoTrack)ctor.Invoke(new object[] { index, name });
            }
            if (track != null) myVegas.Project.Tracks.Add(track);
        }
        catch (Exception) { track = null; }
        if (track == null)
        {
            track = myVegas.Project.AddVideoTrack();
            try { track.Name = name; } catch (Exception) { }
        }
        return track;
    }

    private static void ClearEventsInRange(Track t, Timecode start, Timecode end)
    {
        var doomed = new List<TrackEvent>();
        foreach (TrackEvent te in t.Events)
            if (te.Start < end && te.Start + te.Length > start) doomed.Add(te);
        foreach (TrackEvent te in doomed) t.Events.Remove(te);
    }

    private int ApplySplits(VideoTrack multicamTrack, List<SplitSeg> segs, Timecode rangeStart, Timecode rangeLength,
        System.Text.StringBuilder notes)
    {
        if (segs.Count == 0) return 0;
        int maxK = 0;
        foreach (var s in segs) maxK = Math.Max(maxK, s.Cams.Count);
        double W = myVegas.Project.Video.Width, H = myVegas.Project.Video.Height;

        // Top track holds slot 0 so tracks read left-to-right / top-to-bottom.
        var tracks = new List<VideoTrack>();
        for (int k = maxK; k >= 1; k--) tracks.Insert(0, GetOrCreateSplitTrack(k, multicamTrack));
        foreach (var t in tracks) ClearEventsInRange(t, rangeStart, rangeStart + rangeLength);

        bool belowWarned = false;
        foreach (var t in tracks)
            if (t.Index > multicamTrack.Index && !belowWarned)
            {
                belowWarned = true;
                notes.Append("\nThe \"Split screen\" tracks ended up below the multicam track - drag them above it.");
            }

        int made = 0;
        foreach (var seg in segs)
        {
            Timecode segStart = rangeStart + SecondsToTimecode(seg.Start);
            TrackEvent mc = FindEventContaining(multicamTrack, segStart);
            if (mc == null) continue;
            Timecode segEnd = rangeStart + SecondsToTimecode(seg.End);
            Timecode mcEnd = mc.Start + mc.Length;
            // The switcher splits the multicam event, so walk forward while the
            // following events continue the same source (same takes, contiguous).
            TrackEvent cur = mc;
            while (segEnd > mcEnd)
            {
                TrackEvent next = FindEventContaining(multicamTrack, mcEnd);
                if (next == null || next.Takes.Count != cur.Takes.Count) break;
                cur = next;
                mcEnd = cur.Start + cur.Length;
            }
            if (segEnd > mcEnd) segEnd = mcEnd;
            Timecode len = segEnd - segStart;
            if (len.ToMilliseconds() < 200) continue;

            var slots = SplitSlots(seg.Cams.Count, W, H);
            for (int s = 0; s < seg.Cams.Count; s++)
            {
                int cam = seg.Cams[s];
                if (cam >= mc.Takes.Count) continue;
                Take src = mc.Takes[cam];
                VideoStream vs = src.MediaStream as VideoStream;
                if (vs == null) continue;

                VideoEvent ev = tracks[s].AddVideoEvent(segStart, len);
                Take nt = ev.AddTake(src.MediaStream);
                nt.Offset = src.Offset + (segStart - mc.Start);
                try { ev.PlaybackRate = ((VideoEvent)mc).PlaybackRate; } catch (Exception) { }
                FrameInSlot(ev, vs.Width, vs.Height, slots[s], W, H);
                made++;
            }
        }
        return made;
    }

    // Pan/Crop so that a centred, slot-shaped part of the camera fills the slot
    // and everything else in the frame is transparent.
    private static void FrameInSlot(VideoEvent ev, double vw, double vh, RectangleF slot, double W, double H)
    {
        double slotAspect = slot.Width / slot.Height;
        double rw = vw, rh = vw / slotAspect;
        if (rh > vh) { rh = vh; rw = vh * slotAspect; }
        double rl = (vw - rw) / 2, rt = (vh - rh) / 2;
        double f = rw / slot.Width;                 // source px per output px
        double left = rl - slot.X * f, top = rt - slot.Y * f;
        double w = W * f, h = H * f;

        ev.MaintainAspectRatio = false;
        VideoMotionKeyframe kf = ev.VideoMotion.Keyframes[0];
        float l = (float)left, r = (float)(left + w), t = (float)top, b = (float)(top + h);
        kf.Bounds = new VideoMotionBounds(new VideoMotionVertex(l, t), new VideoMotionVertex(r, t),
            new VideoMotionVertex(r, b), new VideoMotionVertex(l, b));
        kf.Center = new VideoMotionVertex((float)(left + w / 2), (float)(top + h / 2));
    }
}
