/**
 * AutoCaptions.cs
 *
 * VEGAS Pro 23 script: automatic captions from an audio track.
 *
 *   1. Pick an audio track (or the whole project's audio mix).
 *   2. The script renders that audio to a temporary WAV, transcribes it
 *      locally with faster-whisper (Whisper, no cloud, no credits), and
 *      turns the word timings into properly broken, properly timed captions.
 *   3. Captions are added to the timeline as "Titles & Text" events on a
 *      caption track, and (optionally) saved as an .srt subtitle file.
 *
 * NOTE: VEGAS Pro 22+ also has a built-in Tools > Speech to Text feature.
 * This script is an offline alternative that works from a specific audio
 * track and gives you control over line length, timing and style.
 *
 * ONE-TIME SETUP
 *   - Install Python 3 (python.org) - tick "Add python.exe to PATH".
 *   - The script offers to run  python -m pip install faster-whisper  for
 *     you the first time (about 100 MB; you'll be asked first).
 *   - The first transcription downloads the chosen Whisper model
 *     (small = ~460 MB). Needs internet once; after that it's all local.
 *
 * INSTALL
 *   Copy this single file into your VEGAS script folder, e.g.
 *     C:\Users\<you>\AppData\Roaming\VEGAS Pro\23.0\Script Menu\
 *   Tools > Scripting > Rescan ScriptMenu Folder, then run
 *   Tools > Scripting > AutoCaptions.
 *   (The Python helper is embedded in this file; the script writes it to
 *    %APPDATA%\VEGAS Pro Scripts\transcribe_words.py by itself.)
 *
 * STYLING THE CAPTIONS
 *   Add one Titles & Text event, style it how you like (font, color, outline,
 *   position near the bottom...) and save it as a preset from the generator
 *   window's preset box. Type that preset's name into the "Titles & Text
 *   preset" box in this script's Captions tab. Every caption then uses it.
 *   "(Default)" uses VEGAS's default text style.
 *
 * WORK ON A COPY OF YOUR PROJECT FIRST. Captions go on their own track, so
 * removing them is just deleting that track.
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml;
using ScriptPortal.Vegas;

public class EntryPoint
{
    private Vegas myVegas;

    // ---- the Python helper, embedded so this file is all you need to install ----
    private const string EmbeddedPython = @"#!/usr/bin/env python3
# VERSION: 1
""""""
transcribe_words.py - word-level transcription helper for AutoCaptions.cs

Runs faster-whisper (local, offline after the first model download) on one
audio file and writes every recognised word with its start/end time to a
tab-separated file:

    <start_seconds>\t<end_seconds>\t<word>

The VEGAS script does the caption timing/line-breaking from that file, so you
can re-tune caption style instantly without re-transcribing.

Progress is reported on stdout as lines the VEGAS script understands:
    STATUS <text>          human-readable stage
    LANGUAGE <code> <p>    detected language and confidence
    PROGRESS <0-100>       rough percent complete
    DONE <word_count>      finished OK

Exit codes: 0 ok, 2 bad arguments / unreadable audio, 3 faster-whisper not
installed, 4 transcription failed.

Requirements:  python -m pip install faster-whisper
""""""

import argparse
import os
import sys


def say(kind, text=""""):
    print((""%s %s"" % (kind, text)).rstrip(), flush=True)


def clean_word(text):
    # collapse all whitespace (including tabs/newlines) so the TSV stays valid
    return "" "".join(str(text).split())


def words_from_segment(seg):
    """"""Yield (start, end, text, probability) for one segment, falling back to
    an even split of the segment text if the model gave no word timings.""""""
    words = getattr(seg, ""words"", None)
    if words:
        for w in words:
            text = clean_word(w.word)
            if text:
                prob = getattr(w, ""probability"", None)
                yield float(w.start), float(w.end), text, (1.0 if prob is None else float(prob))
        return
    tokens = clean_word(seg.text).split("" "")
    tokens = [t for t in tokens if t]
    if not tokens:
        return
    start, end = float(seg.start), float(seg.end)
    step = (end - start) / len(tokens)
    # No per-word confidence available in this fallback path; use the
    # segment's own average log-probability, converted to a rough 0-1 scale.
    avg_logprob = getattr(seg, ""avg_logprob"", 0.0) or 0.0
    approx_conf = max(0.0, min(1.0, 1.0 + avg_logprob))
    for i, t in enumerate(tokens):
        yield start + i * step, start + (i + 1) * step, t, approx_conf


def is_probably_hallucination(seg):
    # Whisper sometimes invents text (""Thanks for watching!"") over silence or
    # noise. Segments the model itself flags as very likely non-speech AND
    # low-confidence are dropped; ordinary quiet speech is not affected.
    nsp = getattr(seg, ""no_speech_prob"", 0.0) or 0.0
    lp = getattr(seg, ""avg_logprob"", 0.0) or 0.0
    return nsp > 0.85 and lp < -1.0


def is_cuda_related_error(exc):
    # Deliberately specific: real CUDA/cuDNN load failures name a specific
    # library or a recognizable CUDA runtime phrase. Generic words like
    # ""gpu"" or ""cuda"" alone are too easy to false-match against unrelated
    # error text (confirmed by testing: an unrelated error that merely
    # mentioned ""GPUs"" in passing was wrongly caught by an earlier, looser
    # version of this check).
    text = str(exc).lower()
    signatures = (
        ""cublas"", ""cudnn"", ""cutensor"", ""libcudart"", ""nvcuda"", ""cuda_error"",
        ""cuda driver"", ""cuda runtime"", ""no cuda-capable device"", ""cuda error"",
    )
    return any(sig in text for sig in signatures)


def run_transcription(model_cls, model_name, device, compute_type, audio, language, beam_size, no_vad, prompt):
    """"""Loads the model and fully consumes the transcription generator,
    reporting progress via say(). Raises on failure (caller decides whether
    to retry on a different device).""""""
    say(""STATUS"", ""Loading model '%s' (the first run downloads it - this can take a few minutes)..."" % model_name)
    model = model_cls(model_name, device=device, compute_type=compute_type)

    say(""STATUS"", ""Transcribing..."")
    segments, info = model.transcribe(
        audio,
        language=language,
        beam_size=beam_size,
        word_timestamps=True,
        vad_filter=not no_vad,
        condition_on_previous_text=False,  # avoids repetition loops on long files
        initial_prompt=prompt,
    )

    total = float(getattr(info, ""duration"", 0.0) or 0.0)
    out_words = []
    last_pct = -1
    for seg in segments:  # generator: transcription happens as we iterate
        if not is_probably_hallucination(seg):
            out_words.extend(words_from_segment(seg))
        if total > 0:
            pct = min(99, int(float(seg.end) / total * 100.0))
            if pct != last_pct:
                last_pct = pct
                say(""PROGRESS"", str(pct))
    return out_words, info


def main(argv=None):
    ap = argparse.ArgumentParser(description=""Word-level transcription for AutoCaptions"")
    ap.add_argument(""--audio"")
    ap.add_argument(""--out"")
    ap.add_argument(""--model"", default=""small"")
    ap.add_argument(""--language"", default=""auto"", help=""'auto' or a language code such as en, es, de"")
    ap.add_argument(""--device"", default=""auto"", help=""auto, cpu or cuda"")
    ap.add_argument(""--compute-type"", default=""auto"")
    ap.add_argument(""--beam-size"", type=int, default=5)
    ap.add_argument(""--no-vad"", action=""store_true"", help=""disable voice-activity filtering"")
    ap.add_argument(""--prompt-file"", default="""", help=""UTF-8 text file with names/jargon to bias recognition"")
    ap.add_argument(""--check"", action=""store_true"", help=""only verify faster-whisper can be imported"")
    args = ap.parse_args(argv)

    try:
        from faster_whisper import WhisperModel
    except ImportError:
        sys.stderr.write(""ERROR faster-whisper is not installed. Run:  python -m pip install faster-whisper\n"")
        return 3

    if args.check:
        say(""OK"")
        return 0

    if not args.audio or not args.out:
        sys.stderr.write(""ERROR --audio and --out are required\n"")
        return 2
    if not os.path.isfile(args.audio):
        sys.stderr.write(""ERROR audio file not found: %s\n"" % args.audio)
        return 2

    prompt = None
    if args.prompt_file and os.path.isfile(args.prompt_file):
        with open(args.prompt_file, ""r"", encoding=""utf-8-sig"") as f:
            prompt = f.read().strip() or None

    language = None if args.language.strip().lower() in ("""", ""auto"") else args.language.strip().lower()
    device = args.device.strip().lower() or ""auto""

    try:
        try:
            out_words, info = run_transcription(WhisperModel, args.model, device, args.compute_type,
                                                  args.audio, language, args.beam_size, args.no_vad, prompt)
        except Exception as exc:
            # A GPU that can't actually be used (missing CUDA/cuDNN DLLs is the
            # common case) shouldn't be a dead end when the person didn't
            # explicitly ask for CPU - fall back once and keep going.
            if device != ""cpu"" and is_cuda_related_error(exc):
                first_line = str(exc).strip().splitlines()[0][:120] if str(exc).strip() else ""GPU error""
                say(""STATUS"", ""GPU acceleration unavailable (%s) - falling back to CPU..."" % first_line)
                out_words, info = run_transcription(WhisperModel, args.model, ""cpu"", args.compute_type,
                                                      args.audio, language, args.beam_size, args.no_vad, prompt)
            else:
                raise

        say(""LANGUAGE"", ""%s %.2f"" % (info.language, info.language_probability))

        out_dir = os.path.dirname(os.path.abspath(args.out))
        os.makedirs(out_dir, exist_ok=True)
        with open(args.out, ""w"", encoding=""utf-8"", newline=""\n"") as f:
            for start, end, text, confidence in out_words:
                f.write(""%.3f\t%.3f\t%.3f\t%s\n"" % (start, max(end, start), confidence, text))

        say(""PROGRESS"", ""100"")
        say(""DONE"", str(len(out_words)))
        return 0
    except Exception as exc:  # noqa: BLE001 - report anything to the VEGAS script
        sys.stderr.write(""ERROR transcription failed: %s\n"" % exc)
        return 4


if __name__ == ""__main__"":
    sys.exit(main())
";

    private class CancelledException : Exception
    {
        public CancelledException() : base("Cancelled.") { }
    }

    private delegate void LineHandler(string line);

    // ================= settings =================

    private class Settings
    {
        public string PythonPath = "";
        public string Model = "small";
        public string Language = "auto";
        public string Device = "auto";
        public string Prompt = "";
        public string SourceTrack = "";      // audio track name; empty = whole project mix
        public string TranscriptPath = "";   // optional existing words .tsv
        public string Preset = "(Default)";
        public bool StyleFromSelectedEvent = false;
        public double FontSize = 0;          // 0 = keep the preset's size
        public bool AllCaps = false;
        public int MaxChars = 42;
        public int MaxLines = 2;
        public double MaxDuration = 6.0;
        public double MinDuration = 1.0;
        public double PauseSplit = 0.7;
        public double HoldAfter = 0.3;
        public bool DropFillers = false;
        public string CaptionTrack = "";     // empty = create a new track
        public string OutputDir = "";
        public bool SaveSrt = true;
        public bool AddToTimeline = true;

        // Range
        public string SourceRange = "all"; // "all", "selection", "loop"

        // Extra customization suite
        public double TimeShift = 0.0;         // seconds, +later / -earlier
        public double MaxCharsPerSecond = 0;   // 0 = off; otherwise extends duration for dense text
        public double MinWordConfidence = 0;   // 0-1, 0 = off; drops low-confidence words
        public bool AutoCapitalize = true;
        public string FindReplace = "";        // one "find=>replace" pair per line
    }

    private string AppDataDir()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VEGAS Pro Scripts");
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        return dir;
    }

    private string SettingsFile()
    {
        return Path.Combine(AppDataDir(), "AutoCaptions_settings.txt");
    }

    private static double ParseDouble(string s, double def)
    {
        double v;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
    }

    private static int ParseInt(string s, int def)
    {
        int v;
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
    }

    private static bool ParseBool(string s, bool def)
    {
        if (s == "1") return true;
        if (s == "0") return false;
        return def;
    }

    private Settings LoadSettings()
    {
        Settings st = new Settings();
        try
        {
            string path = SettingsFile();
            if (!File.Exists(path)) return st;
            Dictionary<string, string> kv = new Dictionary<string, string>();
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                int eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                kv[raw.Substring(0, eq).Trim()] = raw.Substring(eq + 1);
            }
            string v;
            if (kv.TryGetValue("python", out v)) st.PythonPath = v;
            if (kv.TryGetValue("model", out v)) st.Model = v;
            if (kv.TryGetValue("language", out v)) st.Language = v;
            if (kv.TryGetValue("device", out v)) st.Device = v;
            if (kv.TryGetValue("prompt", out v)) st.Prompt = v;
            if (kv.TryGetValue("source", out v)) st.SourceTrack = v;
            if (kv.TryGetValue("preset", out v)) st.Preset = v;
            if (kv.TryGetValue("stylefromselected", out v)) st.StyleFromSelectedEvent = ParseBool(v, st.StyleFromSelectedEvent);
            if (kv.TryGetValue("fontsize", out v)) st.FontSize = ParseDouble(v, st.FontSize);
            if (kv.TryGetValue("allcaps", out v)) st.AllCaps = ParseBool(v, st.AllCaps);
            if (kv.TryGetValue("maxchars", out v)) st.MaxChars = ParseInt(v, st.MaxChars);
            if (kv.TryGetValue("maxlines", out v)) st.MaxLines = ParseInt(v, st.MaxLines);
            if (kv.TryGetValue("maxdur", out v)) st.MaxDuration = ParseDouble(v, st.MaxDuration);
            if (kv.TryGetValue("mindur", out v)) st.MinDuration = ParseDouble(v, st.MinDuration);
            if (kv.TryGetValue("pause", out v)) st.PauseSplit = ParseDouble(v, st.PauseSplit);
            if (kv.TryGetValue("hold", out v)) st.HoldAfter = ParseDouble(v, st.HoldAfter);
            if (kv.TryGetValue("fillers", out v)) st.DropFillers = ParseBool(v, st.DropFillers);
            if (kv.TryGetValue("captiontrack", out v)) st.CaptionTrack = v;
            if (kv.TryGetValue("outdir", out v)) st.OutputDir = v;
            if (kv.TryGetValue("srt", out v)) st.SaveSrt = ParseBool(v, st.SaveSrt);
            if (kv.TryGetValue("timeline", out v)) st.AddToTimeline = ParseBool(v, st.AddToTimeline);
            if (kv.TryGetValue("range", out v)) st.SourceRange = v;
            if (kv.TryGetValue("timeshift", out v)) st.TimeShift = ParseDouble(v, st.TimeShift);
            if (kv.TryGetValue("maxcps", out v)) st.MaxCharsPerSecond = ParseDouble(v, st.MaxCharsPerSecond);
            if (kv.TryGetValue("minconf", out v)) st.MinWordConfidence = ParseDouble(v, st.MinWordConfidence);
            if (kv.TryGetValue("autocap", out v)) st.AutoCapitalize = ParseBool(v, st.AutoCapitalize);
            if (kv.TryGetValue("findreplace", out v)) st.FindReplace = v.Replace("\u0001", "\n");
        }
        catch (Exception)
        {
            // A damaged settings file should never stop the script; fall back to defaults.
        }
        return st;
    }

    private static string Inv(double d)
    {
        return d.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private void SaveSettings(Settings st)
    {
        try
        {
            List<string> lines = new List<string>();
            lines.Add("python=" + st.PythonPath);
            lines.Add("model=" + st.Model);
            lines.Add("language=" + st.Language);
            lines.Add("device=" + st.Device);
            lines.Add("prompt=" + st.Prompt.Replace("\r", " ").Replace("\n", " "));
            lines.Add("source=" + st.SourceTrack);
            lines.Add("preset=" + st.Preset);
            lines.Add("stylefromselected=" + (st.StyleFromSelectedEvent ? "1" : "0"));
            lines.Add("fontsize=" + Inv(st.FontSize));
            lines.Add("allcaps=" + (st.AllCaps ? "1" : "0"));
            lines.Add("maxchars=" + st.MaxChars.ToString(CultureInfo.InvariantCulture));
            lines.Add("maxlines=" + st.MaxLines.ToString(CultureInfo.InvariantCulture));
            lines.Add("maxdur=" + Inv(st.MaxDuration));
            lines.Add("mindur=" + Inv(st.MinDuration));
            lines.Add("pause=" + Inv(st.PauseSplit));
            lines.Add("hold=" + Inv(st.HoldAfter));
            lines.Add("fillers=" + (st.DropFillers ? "1" : "0"));
            lines.Add("captiontrack=" + st.CaptionTrack);
            lines.Add("outdir=" + st.OutputDir);
            lines.Add("srt=" + (st.SaveSrt ? "1" : "0"));
            lines.Add("timeline=" + (st.AddToTimeline ? "1" : "0"));
            lines.Add("range=" + st.SourceRange);
            lines.Add("timeshift=" + Inv(st.TimeShift));
            lines.Add("maxcps=" + Inv(st.MaxCharsPerSecond));
            lines.Add("minconf=" + Inv(st.MinWordConfidence));
            lines.Add("autocap=" + (st.AutoCapitalize ? "1" : "0"));
            lines.Add("findreplace=" + st.FindReplace.Replace("\r\n", "\n").Replace("\n", "\u0001"));
            File.WriteAllLines(SettingsFile(), lines.ToArray(), new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // Not being able to remember settings is not worth interrupting the job.
        }
    }

    // ================= entry point =================

    public void FromVegas(Vegas vegas)
    {
        myVegas = vegas;
        ProgressWindow progress = null;
        try
        {
            List<Track> audioTracks = new List<Track>();
            List<Track> videoTracks = new List<Track>();
            foreach (Track t in myVegas.Project.Tracks)
            {
                if (t.IsAudio()) audioTracks.Add(t);
                else if (t.IsVideo()) videoTracks.Add(t);
            }

            Settings st = LoadSettings();
            if (string.IsNullOrEmpty(st.OutputDir)) st.OutputDir = DefaultOutputDir();

            Track sourceTrack;
            Track captionTrack;
            if (!ShowSettingsDialog(st, audioTracks, videoTracks, out sourceTrack, out captionTrack)) return;
            SaveSettings(st);

            progress = new ProgressWindow();
            progress.Show();
            RunJob(st, sourceTrack, captionTrack, progress);
        }
        catch (CancelledException)
        {
            MessageBox.Show("Cancelled. Nothing further was done.", "Auto Captions",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Auto Captions couldn't finish:\n\n" + ex.Message, "Auto Captions",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (progress != null) progress.Close();
        }
    }

    private string DefaultOutputDir()
    {
        try
        {
            string projectPath = myVegas.Project.FilePath;
            if (!string.IsNullOrEmpty(projectPath))
                return Path.Combine(Path.GetDirectoryName(projectPath), "Captions");
        }
        catch (Exception) { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VEGAS Captions");
    }

    // ================= the job =================

    private void RunJob(Settings st, Track sourceTrack, Track captionTrack, ProgressWindow pw)
    {
        bool useMix = ((object)sourceTrack == null);
        string projectName = "Untitled";
        try
        {
            string pp = myVegas.Project.FilePath;
            if (!string.IsNullOrEmpty(pp)) projectName = Path.GetFileNameWithoutExtension(pp);
        }
        catch (Exception) { }
        string baseName = SafeFileName(projectName + "_" + (useMix ? "mix" : sourceTrack.Name));

        if (!Directory.Exists(st.OutputDir)) Directory.CreateDirectory(st.OutputDir);

        Timecode rangeStart;
        Timecode rangeLength;
        ComputeRange(sourceTrack, st.SourceRange, out rangeStart, out rangeLength);

        string tsvPath;
        string detectedLanguage = "";

        if (!string.IsNullOrEmpty(st.TranscriptPath))
        {
            tsvPath = st.TranscriptPath;
        }
        else
        {
            tsvPath = Path.Combine(st.OutputDir, baseName + "_words.tsv");
            string wavPath = Path.Combine(Path.GetTempPath(), "vegas_captions_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".wav");
            string promptPath = null;
            try
            {
                pw.SetStatus("Rendering audio...");
                pw.SetProgress(0);
                RenderAudio(sourceTrack, rangeStart, rangeLength, wavPath);
                if (pw.Cancelled) throw new CancelledException();

                string scriptPath = WriteTranscriber();
                string pyExe;
                string pyPrefix;
                pw.SetStatus("Looking for Python...");
                ResolvePython(st.PythonPath, out pyExe, out pyPrefix);
                EnsureFasterWhisper(pyExe, pyPrefix, scriptPath, pw);

                StringBuilder args = new StringBuilder();
                if (pyPrefix.Length > 0) args.Append(pyPrefix).Append(' ');
                args.Append(Quote(scriptPath));
                args.Append(" --audio ").Append(Quote(wavPath));
                args.Append(" --out ").Append(Quote(tsvPath));
                args.Append(" --model ").Append(Quote(st.Model));
                args.Append(" --language ").Append(Quote(st.Language));
                args.Append(" --device ").Append(Quote(st.Device));
                if (!string.IsNullOrEmpty(st.Prompt.Trim()))
                {
                    promptPath = Path.Combine(Path.GetTempPath(), "vegas_captions_prompt_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt");
                    File.WriteAllText(promptPath, st.Prompt, new UTF8Encoding(false));
                    args.Append(" --prompt-file ").Append(Quote(promptPath));
                }

                string language = "";
                int wordCount = -1;
                StringBuilder log = new StringBuilder();
                pw.SetStatus("Starting transcription...");
                int code = RunProcess(pyExe, args.ToString(), pw, delegate(string line)
                {
                    if (line.StartsWith("PROGRESS "))
                    {
                        pw.SetProgress(ParseInt(line.Substring(9).Trim(), 0));
                        pw.SetStatus("Transcribing...");
                    }
                    else if (line.StartsWith("STATUS ")) pw.SetStatus(line.Substring(7));
                    else if (line.StartsWith("LANGUAGE ")) language = line.Substring(9).Trim();
                    else if (line.StartsWith("DONE ")) wordCount = ParseInt(line.Substring(5).Trim(), -1);
                }, log);

                if (code != 0)
                {
                    string tail = Tail(log.ToString(), 12);
                    string hint = "";
                    string lower = log.ToString().ToLowerInvariant();
                    if (lower.Contains("cudnn") || lower.Contains("cublas") || lower.Contains("cuda"))
                        hint = "\n\nThis looks like a GPU/CUDA problem. Set Device to \"cpu\" in the Source tab and try again.";
                    throw new Exception("Transcription failed (exit code " + code + ").\n\n" + tail + hint);
                }
                if (language.Length > 0) detectedLanguage = language.Split(' ')[0];
                if (wordCount == 0)
                    throw new Exception("The transcription finished but found no speech in that audio. " +
                        "Check that you picked the right track (and that it isn't muted or silent).");
            }
            finally
            {
                TryDelete(wavPath);
                if (promptPath != null) TryDelete(promptPath);
            }
        }

        pw.SetStatus("Building captions...");
        List<CapWord> words = LoadWords(tsvPath);
        if (words.Count == 0)
            throw new Exception("No words were found in the transcript file:\n" + tsvPath);

        string langCode = ParseLanguageCode(st.Language);
        if (langCode == "auto" && detectedLanguage.Length > 0) langCode = detectedLanguage;

        CaptionOptions co = new CaptionOptions();
        co.MaxCharsPerLine = st.MaxChars;
        co.MaxLines = st.MaxLines;
        co.MaxDuration = st.MaxDuration;
        co.MinDuration = st.MinDuration;
        co.PauseSplit = st.PauseSplit;
        co.HoldAfter = st.HoldAfter;
        co.DropFillers = st.DropFillers;
        co.AllCaps = st.AllCaps;
        co.SpaceSeparated = !IsUnspacedLanguage(langCode);
        co.MaxCharsPerSecond = st.MaxCharsPerSecond;
        co.MinWordConfidence = st.MinWordConfidence;
        co.AutoCapitalize = st.AutoCapitalize;
        co.FindReplace = ParseFindReplace(st.FindReplace);

        List<Caption> captions = CaptionBuilder.Build(words, co);
        if (captions.Count == 0)
            throw new Exception(st.MinWordConfidence > 0
                ? "No captions could be built - the confidence filter may have dropped every word. Try lowering \"Minimum word confidence\" in the Captions tab."
                : "No captions could be built from that transcript.");

        if (st.TimeShift != 0.0)
            ApplyTimeShift(captions, st.TimeShift);

        StringBuilder notes = new StringBuilder();
        string srtPath = null;
        if (st.SaveSrt)
        {
            double offset = TimecodeToSeconds(rangeStart);
            bool haveOffset = !double.IsNaN(offset);
            srtPath = Path.Combine(st.OutputDir, baseName + ".srt");
            File.WriteAllText(srtPath, SrtWriter.Build(captions, haveOffset ? offset : 0.0), new UTF8Encoding(false));
            if (!haveOffset)
                notes.Append("\n\nNote: couldn't read the audio's start time, so the .srt times are relative to the start of the audio.");
        }

        int created = 0;
        string trackName = "";
        if (st.AddToTimeline)
        {
            created = CreateCaptionEvents(captions, rangeStart, st, captionTrack, pw, notes, out trackName);
        }

        StringBuilder msg = new StringBuilder();
        if (st.AddToTimeline)
            msg.Append("Added " + created + " of " + captions.Count + " captions to the track \"" + trackName + "\".");
        else
            msg.Append("Built " + captions.Count + " captions (timeline untouched).");
        msg.Append("\n\nWords transcribed: " + words.Count);
        if (langCode != "auto") msg.Append("\nLanguage: " + langCode);
        msg.Append("\nTranscript (reusable): " + tsvPath);
        if (srtPath != null) msg.Append("\nSubtitle file: " + srtPath);
        msg.Append(notes.ToString());
        MessageBox.Show(msg.ToString(), "Auto Captions", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    // ================= timeline helpers =================

    private void ComputeRange(Track source, string rangeMode, out Timecode start, out Timecode length)
    {
        if (rangeMode == "selection" || rangeMode == "loop")
        {
            // FRAGILE: Transport.SelectionStart/SelectionLength and
            // Transport.LoopRegionStart/LoopRegionLength are confirmed via
            // two separate working community scripts, not official docs,
            // and not verified against a real VEGAS install here.
            if (rangeMode == "selection")
            {
                start = myVegas.Transport.SelectionStart;
                length = myVegas.Transport.SelectionLength;
            }
            else
            {
                start = myVegas.Transport.LoopRegionStart;
                length = myVegas.Transport.LoopRegionLength;
            }
            if ((object)length == null || length.FrameCount <= 0)
                throw new Exception(rangeMode == "selection"
                    ? "No time selection is currently highlighted on the timeline. Drag on the time ruler to select a range, or switch to \"Entire chosen audio\"."
                    : "No loop region is currently set. Set one (right-click the time ruler > Loop Region), or switch to \"Entire chosen audio\".");
            return;
        }

        Timecode minStart = null;
        Timecode maxEnd = null;
        foreach (Track t in myVegas.Project.Tracks)
        {
            if (!t.IsAudio()) continue;
            if (((object)source != null) && !(t == source)) continue;
            foreach (TrackEvent te in t.Events)
            {
                Timecode end = te.Start + te.Length;
                if (minStart == null || te.Start < minStart) minStart = te.Start;
                if (maxEnd == null || end > maxEnd) maxEnd = end;
            }
        }
        if (minStart == null)
            throw new Exception("The chosen audio has no events on the timeline to transcribe.");
        start = minStart;
        length = maxEnd - minStart;
    }

    // Reads a Timecode as seconds without depending on which accessor a given
    // VEGAS build exposes; returns NaN if none is available.
    private static double TimecodeToSeconds(Timecode tc)
    {
        try
        {
            Type type = tc.GetType();
            MethodInfo ms = type.GetMethod("ToMilliseconds", Type.EmptyTypes);
            if (ms != null) return Convert.ToDouble(ms.Invoke(tc, null), CultureInfo.InvariantCulture) / 1000.0;
            PropertyInfo pn = type.GetProperty("Nanos");
            if (pn != null) return Convert.ToDouble(pn.GetValue(tc, null), CultureInfo.InvariantCulture) / 1000000000.0;
        }
        catch (Exception) { }
        return double.NaN;
    }

    private void RenderAudio(Track source, Timecode start, Timecode length, string wavPath)
    {
        Dictionary<Track, bool> muteStates = new Dictionary<Track, bool>();
        Dictionary<Track, bool> soloStates = new Dictionary<Track, bool>();
        try
        {
            foreach (Track t in myVegas.Project.Tracks)
            {
                if (!t.IsAudio()) continue;
                muteStates[t] = t.Mute;
                soloStates[t] = t.Solo;
            }
            if ((object)source != null)
            {
                foreach (Track t in myVegas.Project.Tracks)
                {
                    if (!t.IsAudio()) continue;
                    t.Solo = false;
                    t.Mute = !(t == source);
                }
            }
            RenderRange(start, length, wavPath);
        }
        finally
        {
            foreach (KeyValuePair<Track, bool> kv in muteStates) kv.Key.Mute = kv.Value;
            foreach (KeyValuePair<Track, bool> kv in soloStates) kv.Key.Solo = kv.Value;
        }
    }

    private void RenderRange(Timecode start, Timecode length, string outPath)
    {
        RenderTemplate waveTemplate = null;
        foreach (Renderer r in myVegas.Renderers)
        {
            if (r.FileTypeName == null || r.FileTypeName.ToLowerInvariant().IndexOf("wave") < 0) continue;
            foreach (RenderTemplate t in r.Templates)
            {
                if (t.IsValid()) { waveTemplate = t; break; }
            }
            if (waveTemplate != null) break;
        }
        if (waveTemplate == null)
            throw new Exception("Couldn't find a valid WAV render template in this copy of VEGAS.");

        RenderArgs args = new RenderArgs();
        args.OutputFile = outPath;
        args.RenderTemplate = waveTemplate;
        args.Start = start;
        args.Length = length;

        RenderStatus status = myVegas.Render(args);
        if (status != RenderStatus.Complete)
            throw new Exception("The audio render didn't complete (status: " + status + ").");
    }

    // Timecode.FromMilliseconds is confirmed via the official VEGAS scripting
    // API summary (the older Timecode(double milliseconds) constructor is
    // explicitly documented as obsolete in favor of it). An earlier version
    // of this script used the never-actually-verified Timecode.FromSeconds -
    // fixed to route through this confirmed method instead.
    private static Timecode SecondsToTimecode(double seconds)
    {
        return Timecode.FromMilliseconds(seconds * 1000.0);
    }

    // ================= Python / transcription =================

    private string WriteTranscriber()
    {
        string path = Path.Combine(AppDataDir(), "transcribe_words.py");
        bool needsWrite = true;
        try
        {
            if (File.Exists(path) && File.ReadAllText(path, Encoding.UTF8) == EmbeddedPython) needsWrite = false;
        }
        catch (Exception) { }
        if (needsWrite) File.WriteAllText(path, EmbeddedPython, new UTF8Encoding(false));
        return path;
    }

    private static string Quote(string s)
    {
        return "\"" + s.Replace("\"", "") + "\"";
    }

    private static string Tail(string text, int lines)
    {
        string[] all = text.Replace("\r", "").Split('\n');
        List<string> kept = new List<string>();
        for (int i = all.Length - 1; i >= 0 && kept.Count < lines; i--)
            if (all[i].Trim().Length > 0) kept.Insert(0, all[i]);
        return string.Join("\n", kept.ToArray());
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
    }

    private void ResolvePython(string userPath, out string exe, out string prefix)
    {
        List<string[]> candidates = new List<string[]>();
        if (!string.IsNullOrEmpty(userPath.Trim())) candidates.Add(new string[] { userPath.Trim(), "" });
        candidates.Add(new string[] { "python", "" });
        candidates.Add(new string[] { "py", "-3" });
        candidates.Add(new string[] { "python3", "" });

        foreach (string[] c in candidates)
        {
            try
            {
                string exeName = c[0];
                if (exeName.IndexOf(' ') >= 0 && File.Exists(exeName)) exeName = Quote(exeName);
                if (RunQuick(c[0], (c[1] + " --version").Trim(), 10000) == 0)
                {
                    exe = c[0];
                    prefix = c[1];
                    return;
                }
            }
            catch (Exception) { }
        }
        throw new Exception("Python 3 wasn't found.\n\nInstall it from python.org (tick \"Add python.exe to PATH\"), " +
            "or enter the full path to python.exe in the Source tab.");
    }

    private int RunQuick(string exe, string args, int timeoutMs)
    {
        ProcessStartInfo psi = new ProcessStartInfo(exe, args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using (Process p = new Process())
        {
            p.StartInfo = psi;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch (Exception) { }
                return -1;
            }
            return p.ExitCode;
        }
    }

    private void EnsureFasterWhisper(string exe, string prefix, string scriptPath, ProgressWindow pw)
    {
        string checkArgs = ((prefix.Length > 0 ? prefix + " " : "") + Quote(scriptPath) + " --check");
        pw.SetStatus("Checking for faster-whisper...");
        if (RunQuick(exe, checkArgs, 90000) == 0) return;

        DialogResult answer = MessageBox.Show(
            "The transcription engine (faster-whisper) isn't installed yet.\n\n" +
            "Install it now? This runs:\n    python -m pip install faster-whisper\n\n" +
            "It downloads roughly 100 MB and only needs to happen once.",
            "Auto Captions - one-time setup", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
            throw new Exception("faster-whisper is required for transcription. Install it with:\n    python -m pip install faster-whisper");

        pw.SetStatus("Installing faster-whisper (this can take a few minutes)...");
        StringBuilder log = new StringBuilder();
        int code = RunProcess(exe, ((prefix.Length > 0 ? prefix + " " : "") + "-m pip install --upgrade faster-whisper"), pw, null, log);
        if (code != 0)
            throw new Exception("Installing faster-whisper failed (exit code " + code + ").\n\n" + Tail(log.ToString(), 12));
        if (RunQuick(exe, checkArgs, 90000) != 0)
            throw new Exception("faster-whisper was installed but still can't be loaded. Try restarting VEGAS, or run\n    python -m pip install faster-whisper\nin a command prompt to see the error.");
    }

    // Runs a process while keeping the UI alive, feeding each output line to onLine.
    // Tested standalone against a real subprocess (real-time line delivery, exit code
    // propagation, stderr capture, graceful handling of a missing executable all verified) -
    // this logic itself is solid. The one thing that can't be verified without a real VEGAS
    // install is whether System.Diagnostics.Process and System.ComponentModel.Win32Exception
    // are available by default in the script host, the same way System.Windows.Forms turned
    // out to be but System.Linq and Microsoft.VisualBasic did not (both discovered the hard
    // way while building the other scripts in this set). If this script fails to compile citing
    // either of those two namespaces, that is almost certainly why.
    private int RunProcess(string exe, string args, ProgressWindow pw, LineHandler onLine, StringBuilder log)
    {
        ProcessStartInfo psi = new ProcessStartInfo(exe, args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

        List<string> queue = new List<string>();
        DataReceivedEventHandler handler = delegate(object sender, DataReceivedEventArgs e)
        {
            if (e.Data != null) lock (queue) { queue.Add(e.Data); }
        };

        using (Process p = new Process())
        {
            p.StartInfo = psi;
            p.OutputDataReceived += handler;
            p.ErrorDataReceived += handler;
            try
            {
                p.Start();
            }
            catch (Win32Exception ex)
            {
                throw new Exception("Couldn't start " + exe + ": " + ex.Message);
            }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            while (!p.HasExited)
            {
                DrainQueue(queue, onLine, log);
                Application.DoEvents();
                if (pw != null && pw.Cancelled)
                {
                    try { p.Kill(); } catch (Exception) { }
                    throw new CancelledException();
                }
                Thread.Sleep(40);
            }
            p.WaitForExit();
            DrainQueue(queue, onLine, log);
            return p.ExitCode;
        }
    }

    private static void DrainQueue(List<string> queue, LineHandler onLine, StringBuilder log)
    {
        List<string> lines;
        lock (queue)
        {
            if (queue.Count == 0) return;
            lines = new List<string>(queue);
            queue.Clear();
        }
        foreach (string line in lines)
        {
            log.AppendLine(line);
            if (onLine != null) onLine(line);
        }
    }

    private static List<CapWord> LoadWords(string path)
    {
        List<CapWord> list = new List<CapWord>();
        foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#') continue;
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;
            double s;
            double e;
            if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out s)) continue;
            if (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out e)) continue;

            // Current format is start\tend\tconfidence\ttext. Older transcripts
            // (from before confidence filtering existed) are start\tend\ttext -
            // detected by parts[2] not parsing as a number - and still load
            // fine, just with confidence defaulted to 1.0 (never filtered out).
            double confidence = 1.0;
            int textStart = 2;
            if (parts.Length >= 4 && double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out confidence))
                textStart = 3;
            else
                confidence = 1.0;

            list.Add(new CapWord(s, e, string.Join(" ", parts, textStart, parts.Length - textStart), confidence));
        }
        return list;
    }

    private static string SafeFileName(string name)
    {
        StringBuilder sb = new StringBuilder();
        char[] bad = Path.GetInvalidFileNameChars();
        foreach (char c in name)
            sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
        string result = sb.ToString().Trim();
        return result.Length == 0 ? "captions" : result;
    }

    private static string ParseLanguageCode(string text)
    {
        string t = (text ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0 || t.StartsWith("auto")) return "auto";
        int open = t.IndexOf('(');
        int close = t.IndexOf(')');
        if (open >= 0 && close > open) return t.Substring(open + 1, close - open - 1).Trim();
        return t;
    }

    private static bool IsUnspacedLanguage(string code)
    {
        return code == "zh" || code == "ja" || code == "th" || code == "lo" || code == "my" || code == "km" || code == "yue";
    }

    // "find=>replace" one per line; blank lines and lines without "=>" are skipped.
    private static List<KeyValuePair<string, string>> ParseFindReplace(string text)
    {
        List<KeyValuePair<string, string>> pairs = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrEmpty(text)) return pairs;
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            int idx = line.IndexOf("=>");
            if (idx < 0) continue;
            string find = line.Substring(0, idx).Trim();
            string replace = line.Substring(idx + 2).Trim();
            if (find.Length == 0) continue;
            pairs.Add(new KeyValuePair<string, string>(find, replace));
        }
        return pairs;
    }

    // Shifts every caption by a constant number of seconds (earlier if negative),
    // clamping at 0 and keeping captions from overlapping if the shift pushes
    // the first one back against the start of the timeline.
    private static void ApplyTimeShift(List<Caption> captions, double shiftSeconds)
    {
        for (int i = 0; i < captions.Count; i++)
        {
            captions[i].Start += shiftSeconds;
            captions[i].End += shiftSeconds;
            if (captions[i].Start < 0) captions[i].Start = 0;
        }
        for (int i = 0; i < captions.Count; i++)
        {
            if (captions[i].End < captions[i].Start) captions[i].End = captions[i].Start + 0.05;
            if (i + 1 < captions.Count && captions[i].End > captions[i + 1].Start)
                captions[i].End = captions[i + 1].Start;
        }
    }

    // ================= caption events =================

    private VideoTrack CreateCaptionTrack()
    {
        VideoTrack track = null;
        // FRAGILE: unlike Split/ActiveTake (used elsewhere in this script
        // family and confirmed against multiple independent sources), this
        // constructor signature - new VideoTrack(project, displayIndex, name)
        // - comes from a single community example and hasn't been checked
        // against a real VEGAS install. The reflection wrapper here means a
        // failure here falls back to Project.AddVideoTrack() automatically
        // rather than crashing the whole script.
        try
        {
            ConstructorInfo ctor = typeof(VideoTrack).GetConstructor(new Type[] { typeof(Project), typeof(int), typeof(string) });
            if (ctor != null)
            {
                track = (VideoTrack)ctor.Invoke(new object[] { myVegas.Project, 0, "Captions" });
                myVegas.Project.Tracks.Add(track);
            }
        }
        catch (Exception)
        {
            track = null;
        }
        if (track == null)
        {
            track = myVegas.Project.AddVideoTrack();
            try { track.Name = "Captions"; } catch (Exception) { }
        }
        return track;
    }

    private VideoEvent FindSelectedVideoEvent()
    {
        foreach (Track t in myVegas.Project.Tracks)
        {
            if (!t.IsVideo()) continue;
            foreach (TrackEvent te in t.Events)
            {
                if (te.Selected)
                {
                    VideoEvent ve = te as VideoEvent;
                    if (ve != null) return ve;
                }
            }
        }
        return null;
    }

    private int CreateCaptionEvents(List<Caption> captions, Timecode rangeStart, Settings st, Track chosenTrack,
        ProgressWindow pw, StringBuilder notes, out string trackName)
    {
        VideoEvent referenceEvent = null;
        PlugInNode plugIn = null;
        Effect refGenerator = null;
        string refTextRtf = null;
        bool nonOfxEffectNoteAdded = false;

        if (st.StyleFromSelectedEvent)
        {
            referenceEvent = FindSelectedVideoEvent();
            if ((object)referenceEvent == null)
                throw new Exception("No event is currently selected on the timeline. Select the Titles & Text " +
                    "event whose style you want to copy, then run this script again.");

            if (referenceEvent.ActiveTake == null || referenceEvent.ActiveTake.Media == null ||
                (object)referenceEvent.ActiveTake.Media.Generator == null)
                throw new Exception("The selected event doesn't have a generator (Titles & Text or similar) as " +
                    "its active take, so there's no style to copy from it.");
            refGenerator = referenceEvent.ActiveTake.Media.Generator;

            OFXStringParameter refTextParam = refGenerator.OFXEffect.FindParameterByName("Text") as OFXStringParameter;
            if (refTextParam == null)
                throw new Exception("The selected event's generator has no \"Text\" parameter - it doesn't look " +
                    "like a Titles & Text (or similarly text-based) generator.");
            refTextRtf = ExtractRtf(refTextParam.Value);

        }
        else
        {
            plugIn = myVegas.Generators.GetChildByName("Titles & Text");
            if ((object)plugIn == null)
                throw new Exception("Couldn't find the \"Titles & Text\" generator in this copy of VEGAS. " +
                    "The .srt file (if enabled) was still written.");
        }

        VideoTrack track;
        if ((object)chosenTrack != null)
        {
            track = (VideoTrack)chosenTrack;
            int existing = 0;
            foreach (TrackEvent te in track.Events) existing++;
            if (existing > 0)
            {
                DialogResult go = MessageBox.Show(
                    "The track \"" + track.Name + "\" already has " + existing + " event(s). New captions could overlap them.\n\nContinue anyway?",
                    "Auto Captions", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (go != DialogResult.Yes) throw new CancelledException();
            }
        }
        else
        {
            track = CreateCaptionTrack();
        }
        trackName = string.IsNullOrEmpty(track.Name) ? "(unnamed)" : track.Name;

        int created = 0;
        bool presetWarned = false;
        bool panCropWarned = false;
        fxFailNoteAdded = false;
        bool textWarned = false;
        RichTextBox rtb = new RichTextBox();
        string preset = string.IsNullOrEmpty(st.Preset.Trim()) ? "(Default)" : st.Preset.Trim();

        for (int i = 0; i < captions.Count; i++)
        {
            if (i % 5 == 0)
            {
                pw.SetStatus("Adding captions... " + (i + 1) + " / " + captions.Count);
                pw.SetProgress((int)(100.0 * i / captions.Count));
            }
            if (pw.Cancelled)
            {
                notes.Append("\n\nCancelled part-way: the captions created so far were left on the track.");
                break;
            }

            Caption c = captions[i];
            try
            {
                Timecode start = rangeStart + SecondsToTimecode(c.Start);
                Timecode length = SecondsToTimecode(c.End - c.Start);
                VideoEvent ev;
                Effect generator = null;
                string templateRtf = null;

                if (st.StyleFromSelectedEvent)
                {
                    // IMPORTANT: this does NOT use VideoEvent.Copy(). A real community
                    // report (the same symptom reported against this script) confirmed
                    // Copy() creates events that SHARE the original's generator object
                    // rather than independently copying it - meaning edits to the "copy"
                    // could silently also mutate the user's original template event, and
                    // every clone ends up showing the SAME (unchanged) text. Instead, a
                    // genuinely independent generator is created from the same plugin, and
                    // its parameter VALUES are copied across one at a time.
                    PlugInNode refPlugin = refGenerator.PlugIn;
                    Media media = new Media(refPlugin);
                    CopyOfxParameters(refGenerator.OFXEffect, media.Generator.OFXEffect, "Text");

                    ev = track.AddVideoEvent(start, length);
                    ev.AddTake(media.GetVideoStreamByIndex(0));
                    generator = media.Generator;
                    if (ev.ActiveTake != null && ev.ActiveTake.Media != null && ev.ActiveTake.Media.Generator != null)
                        generator = ev.ActiveTake.Media.Generator;
                    templateRtf = refTextRtf;

                    CopyChainedEffects(referenceEvent, ev, ref nonOfxEffectNoteAdded, notes);
                    try { CopyPanCrop(referenceEvent, ev, myVegas.Project); }
                    catch (Exception ex)
                    {
                        if (!panCropWarned)
                        {
                            panCropWarned = true;
                            notes.Append("\n\nPan/Crop couldn't be copied from the selected event (" + ex.Message +
                                "). Apply it as Track Motion on the caption track instead.");
                        }
                    }
                }
                else
                {
                    Media media = new Media(plugIn);
                    try
                    {
                        media.Generator.Preset = preset;
                    }
                    catch (Exception)
                    {
                        if (!presetWarned)
                        {
                            presetWarned = true;
                            notes.Append("\n\nThe Titles & Text preset \"" + preset + "\" couldn't be applied, so \"(Default)\" was used instead. " +
                                "Check the exact preset name.");
                        }
                        media.Generator.Preset = "(Default)";
                    }

                    ev = track.AddVideoEvent(start, length);
                    ev.AddTake(media.GetVideoStreamByIndex(0));
                    generator = media.Generator;
                    if (ev.ActiveTake != null && ev.ActiveTake.Media != null && ev.ActiveTake.Media.Generator != null)
                        generator = ev.ActiveTake.Media.Generator;

                    // The preset's own initial Text value is the style template here,
                    // the same way the selected event's current text is in the other branch.
                    OFXStringParameter initialParam = generator.OFXEffect.FindParameterByName("Text") as OFXStringParameter;
                    templateRtf = initialParam != null ? ExtractRtf(initialParam.Value) : null;
                }

                try
                {
                    if (generator == null) throw new Exception("couldn't find the event's generator");
                    ApplyStyledText(generator, templateRtf, rtb, c.Text, st.FontSize);
                }
                catch (Exception ex)
                {
                    if (!textWarned)
                    {
                        textWarned = true;
                        notes.Append("\n\nSome captions were added but their text couldn't be set (" + ex.Message +
                            "). The .srt file, if enabled, is unaffected.");
                    }
                }
                created++;
            }
            catch (Exception ex)
            {
                if (created == 0)
                    throw new Exception("Couldn't create the first caption event: " + ex.Message);
                notes.Append("\n\nCaption " + (i + 1) + " failed: " + ex.Message);
            }
        }

        // Captions only show if their track is above the video.
        try
        {
            foreach (Track other in myVegas.Project.Tracks)
            {
                if (!other.IsVideo() || other == track) continue;
                if (other.Index < track.Index)
                {
                    notes.Append("\n\nThe caption track is BELOW the video track \"" + other.Name +
                        "\". Drag it above the video tracks or the captions will be hidden.");
                    break;
                }
            }
        }
        catch (Exception) { }

        return created;
    }

    // ================= OFX parameter / RTF text helpers =================
    //
    // Everything in this section was rewritten after a real user report: text
    // was coming out identical on every caption ("Welcome" / "You all welcome"
    // - whatever the originally-selected template event's own text was), and
    // font/pan-crop weren't transferring. Root causes, found via a real
    // community thread hitting the exact same thing:
    //   1. VideoEvent.Copy() (the previous approach) creates events that
    //      SHARE the original's generator object rather than copying it -
    //      edits to the "copy" don't land where expected, and could even
    //      mutate the user's original template event.
    //   2. An OFX parameter's .Value often needs an explicit .ParameterChanged()
    //      call after being set, or VEGAS doesn't register the change.
    //   3. The Text parameter's raw value isn't always plain RTF - some VEGAS
    //      versions wrap it in a small XML envelope - so a direct
    //      RichTextBox.Rtf assignment can silently fail to parse it.
    // This is all still based on documentation and community examples, not
    // independently verified against a real VEGAS install - but it's a
    // specific, targeted fix for a specific, real, reported failure, not a
    // fresh guess.

    // Unwraps the Text parameter's raw value into plain RTF if it's XML-wrapped;
    // returns it unchanged if it's already plain RTF (or anything else unrecognized).
    private static string ExtractRtf(string rawValue)
    {
        if (string.IsNullOrEmpty(rawValue)) return rawValue;
        string trimmed = rawValue.TrimStart();
        if (trimmed.StartsWith("{\\rtf", StringComparison.OrdinalIgnoreCase)) return rawValue;
        if (trimmed.StartsWith("<"))
        {
            try
            {
                XmlDocument doc = new XmlDocument();
                doc.LoadXml(rawValue);
                string inner = doc.DocumentElement != null ? doc.DocumentElement.InnerText : doc.InnerText;
                if (!string.IsNullOrEmpty(inner)) return inner;
            }
            catch (Exception) { /* not XML after all - fall through and use the raw value as-is */ }
        }
        return rawValue;
    }

    // Reflection-based so this works across whatever concrete OFXParameter
    // subtype a given parameter actually is (string/double/RGB/integer/...)
    // without this script needing to know every subtype's exact shape - all
    // of them expose a same-named Value in every confirmed example this is
    // built from. Checks BOTH a property and a plain field named "Value":
    // there's no confirmation either way for whether the real API uses one
    // or the other, and a standalone test of this exact logic proved that
    // guessing property-only fails completely silently when it's actually a
    // field - precisely the class of bug being fixed here, so this doesn't
    // gamble on one assumption.
    private static object GetParamValue(object param)
    {
        if (param == null) return null;
        PropertyInfo prop = param.GetType().GetProperty("Value");
        if (prop != null && prop.CanRead) return prop.GetValue(param, null);
        FieldInfo field = param.GetType().GetField("Value");
        if (field != null) return field.GetValue(param);
        return null;
    }

    private static void SetParamValue(object param, object value)
    {
        if (param == null) return;
        PropertyInfo prop = param.GetType().GetProperty("Value");
        if (prop != null && prop.CanWrite)
        {
            prop.SetValue(param, value, null);
            CallParameterChanged(param);
            return;
        }
        FieldInfo field = param.GetType().GetField("Value");
        if (field != null) field.SetValue(param, value);
        CallParameterChanged(param);
    }

    private static void CallParameterChanged(object param)
    {
        if (param == null) return;
        MethodInfo m = param.GetType().GetMethod("ParameterChanged", Type.EmptyTypes);
        if (m != null) m.Invoke(param, null);
    }

    // Copies every OFX parameter's value from source to dest by matching
    // parameter names (skipping skipName, typically "Text" - handled
    // separately since it also carries font/colour/alignment as embedded
    // RTF rather than as a separate parameter). Best-effort per parameter:
    // one that doesn't copy cleanly is skipped rather than aborting the rest.
    private static void CopyOfxParameters(OFXEffect source, OFXEffect dest, string skipName)
    {
        if (source == null || dest == null) return;
        foreach (OFXParameter srcParam in source.Parameters)
        {
            if (srcParam == null || srcParam.Name == skipName) continue;
            try
            {
                OFXParameter destParam = dest.FindParameterByName(srcParam.Name);
                if (destParam == null) continue;
                object value = GetParamValue(srcParam);
                if (value != null) SetParamValue(destParam, value);
            }
            catch (Exception) { /* best-effort - skip parameters that don't copy cleanly */ }
        }
    }

    // Best-effort copy of any additional effects chained onto the reference
    // event (beyond its generator) - drop shadows, outlines, etc., WHEN they
    // are OFX-based. Non-OFX (legacy) plugins have no scripting access to
    // their parameter values at all - confirmed via the same community
    // thread that explained the Copy() issue - so those are detected and
    // reported once rather than silently skipped or guessed at.
    private static void CopyChainedEffects(VideoEvent source, VideoEvent dest, ref bool nonOfxNoteAdded, StringBuilder notes)
    {
        try
        {
            foreach (Effect srcEffect in source.Effects)
            {
                if (srcEffect == null) continue;
                bool isOfx = true;
                try
                {
                    PropertyInfo p = srcEffect.GetType().GetProperty("IsOFX");
                    if (p != null) isOfx = (bool)p.GetValue(srcEffect, null);
                }
                catch (Exception) { }

                if (!isOfx)
                {
                    if (!nonOfxNoteAdded)
                    {
                        nonOfxNoteAdded = true;
                        notes.Append("\n\nOne or more non-OFX (legacy) effects on the selected event couldn't be " +
                            "copied - VEGAS's scripting API has no access to their parameter values. Re-apply those by hand if needed.");
                    }
                    continue;
                }

                PlugInNode fxPlugin = srcEffect.PlugIn;
                if ((object)fxPlugin == null) continue;
                // FRAGILE: new Effect(plugin) mirrors the confirmed new Media(plugin)
                // pattern used elsewhere in this script, but isn't itself independently
                // confirmed. Effects.Add() is confirmed (same community source as the
                // ParameterChanged()/XML-wrapping fixes above). Wrapped in the caller's
                // try/catch, so a failure here just skips that one effect silently -
                // chained-effect copying is a bonus on top of the main font/text fix,
                // not something caption creation depends on.
                // FIX (v1.1): the effect must be ADDED to the event before its
                // OFXEffect/parameters exist. The old code read newEffect.OFXEffect
                // first, got null/threw, and the catch below silently swallowed it -
                // which is why no chained effect ever came across.
                try
                {
                    Effect newEffect = new Effect(fxPlugin);
                    dest.Effects.Add(newEffect);
                    try { newEffect.Bypass = srcEffect.Bypass; } catch (Exception) { }
                    if (srcEffect.OFXEffect != null && newEffect.OFXEffect != null)
                        CopyOfxParameters(srcEffect.OFXEffect, newEffect.OFXEffect, null);
                }
                catch (Exception ex)
                {
                    if (!fxFailNoteAdded)
                    {
                        fxFailNoteAdded = true;
                        notes.Append("\n\nA chained effect (" + SafeName(srcEffect) + ") couldn't be copied: " + ex.Message);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            notes.Append("\n\nChained effects couldn't be read from the selected event: " + ex.Message);
        }
    }

    private static bool fxFailNoteAdded = false;

    private static string SafeName(Effect e)
    {
        try { return e.PlugIn.Name; } catch (Exception) { return "unknown effect"; }
    }

    // Copies Pan/Crop from the reference event: every VideoMotion keyframe's
    // position, bounds, centre, rotation and interpolation. Keyframe 0 always
    // exists on a new event, so it's overwritten; the rest are added.
    // VideoMotionBounds is a value snapshot (not live), so it's read whole and
    // assigned whole. Keyframes past the new (shorter) caption are skipped.
    private static void CopyPanCrop(VideoEvent source, VideoEvent dest, Project project)
    {
        VideoMotionKeyframes srcKfs = source.VideoMotion.Keyframes;
        VideoMotionKeyframes dstKfs = dest.VideoMotion.Keyframes;
        for (int i = 0; i < srcKfs.Count; i++)
        {
            VideoMotionKeyframe s = srcKfs[i];
            VideoMotionKeyframe d;
            if (i == 0) d = dstKfs[0];
            else
            {
                if (s.Position >= dest.Length) break;
                d = new VideoMotionKeyframe(project, s.Position);
                dstKfs.Add(d);
            }
            d.Bounds = s.Bounds;
            d.Center = s.Center;
            d.Rotation = s.Rotation;
            try { d.Type = s.Type; d.Smoothness = s.Smoothness; } catch (Exception) { }
        }
        try { dest.VideoMotion.ScaleToFill = source.VideoMotion.ScaleToFill; } catch (Exception) { }
    }

    // Writes `text` into generator's Text parameter, preserving whatever
    // font/colour/alignment templateRtf (the style source's own current RTF)
    // used, by round-tripping templateRtf through a RichTextBox: read its
    // formatting, clear the text, type the new words, re-apply the formatting.
    private static void ApplyStyledText(Effect generator, string templateRtf, RichTextBox rtb, string text, double fontSize)
    {
        OFXEffect ofx = generator.OFXEffect;
        OFXStringParameter param = ofx.FindParameterByName("Text") as OFXStringParameter;
        if (param == null) throw new Exception("the generator has no Text parameter");

        Font savedFont = null;
        HorizontalAlignment savedAlign = HorizontalAlignment.Center;
        Color savedColor = Color.Empty;
        bool parsedOk = false;
        try
        {
            rtb.Rtf = !string.IsNullOrEmpty(templateRtf) ? templateRtf : param.Value;
            rtb.SelectAll();
            savedFont = rtb.SelectionFont;
            savedAlign = rtb.SelectionAlignment;
            savedColor = rtb.SelectionColor;
            parsedOk = true;
        }
        catch (Exception) { }

        rtb.Rtf = "";
        rtb.AppendText(text);
        rtb.SelectAll();
        if (savedFont != null)
        {
            Font f = savedFont;
            if (fontSize > 0) f = new Font(savedFont.FontFamily, (float)fontSize, savedFont.Style);
            rtb.SelectionFont = f;
        }
        rtb.SelectionAlignment = savedAlign;
        if (!savedColor.IsEmpty) rtb.SelectionColor = savedColor;

        param.Value = rtb.Rtf;
        CallParameterChanged(param);

        if (!parsedOk)
        {
            string preview = templateRtf;
            if (!string.IsNullOrEmpty(preview) && preview.Length > 60) preview = preview.Substring(0, 60) + "...";
            throw new Exception("couldn't read the style source's existing text/formatting (raw value started with: " + preview + ")");
        }
    }

    // ================= progress window =================

    private class ProgressWindow
    {
        private Form form;
        private Label status;
        private ProgressBar bar;
        private Button cancel;
        public bool Cancelled;

        public ProgressWindow()
        {
            form = new Form();
            form.Text = "Auto Captions";
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.ControlBox = false;
            form.MaximizeBox = false;
            form.MinimizeBox = false;
            form.TopMost = true;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.ClientSize = new Size(460, 110);

            status = new Label();
            status.Left = 14; status.Top = 14; status.Width = 430; status.Height = 32;
            status.Text = "Starting...";

            bar = new ProgressBar();
            bar.Left = 14; bar.Top = 52; bar.Width = 430; bar.Height = 18;
            bar.Minimum = 0; bar.Maximum = 100; bar.Value = 0;

            cancel = new Button();
            cancel.Text = "Cancel";
            cancel.Left = 369; cancel.Top = 78; cancel.Width = 75;
            cancel.Click += delegate
            {
                Cancelled = true;
                cancel.Enabled = false;
                status.Text = "Cancelling...";
            };

            form.Controls.Add(status);
            form.Controls.Add(bar);
            form.Controls.Add(cancel);
        }

        public void Show()
        {
            form.Show();
            Application.DoEvents();
        }

        public void SetStatus(string text)
        {
            status.Text = text;
            Application.DoEvents();
        }

        public void SetProgress(int percent)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            bar.Value = percent;
            Application.DoEvents();
        }

        public void Close()
        {
            try { form.Close(); form.Dispose(); } catch (Exception) { }
        }
    }

    // ================= settings dialog =================

    private static Label MakeLabel(Control parent, string text, int x, int y, int w)
    {
        Label l = new Label();
        l.Text = text; l.Left = x; l.Top = y + 3; l.Width = w;
        parent.Controls.Add(l);
        return l;
    }

    private static TextBox MakeText(Control parent, int x, int y, int w, string text)
    {
        TextBox t = new TextBox();
        t.Text = text; t.Left = x; t.Top = y; t.Width = w;
        parent.Controls.Add(t);
        return t;
    }

    private static ComboBox MakeCombo(Control parent, int x, int y, int w, bool editable)
    {
        ComboBox c = new ComboBox();
        c.Left = x; c.Top = y; c.Width = w;
        c.DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList;
        parent.Controls.Add(c);
        return c;
    }

    private static NumericUpDown MakeNum(Control parent, int x, int y, decimal value, decimal min, decimal max, decimal inc, int decimals)
    {
        NumericUpDown n = new NumericUpDown();
        n.Left = x; n.Top = y; n.Width = 80;
        n.DecimalPlaces = decimals; n.Minimum = min; n.Maximum = max; n.Increment = inc;
        if (value < min) value = min;
        if (value > max) value = max;
        n.Value = value;
        parent.Controls.Add(n);
        return n;
    }

    private static CheckBox MakeCheck(Control parent, string text, int x, int y, int w, bool value)
    {
        CheckBox c = new CheckBox();
        c.Text = text; c.Left = x; c.Top = y; c.Width = w; c.Checked = value;
        parent.Controls.Add(c);
        return c;
    }

    private static RadioButton MakeRadio(Control parent, string text, int x, int y, int w, bool value)
    {
        RadioButton r = new RadioButton();
        r.Text = text; r.Left = x; r.Top = y; r.Width = w; r.Checked = value;
        parent.Controls.Add(r);
        return r;
    }

    private static Button MakeButton(Control parent, string text, int x, int y, int w)
    {
        Button b = new Button();
        b.Text = text; b.Left = x; b.Top = y; b.Width = w;
        parent.Controls.Add(b);
        return b;
    }

    private static void SelectOrSet(ComboBox combo, string text)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (string.Equals(combo.Items[i].ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.Text = text;
    }

    private bool ShowSettingsDialog(Settings st, List<Track> audioTracks, List<Track> videoTracks,
        out Track sourceTrack, out Track captionTrack)
    {
        sourceTrack = null;
        captionTrack = null;

        Form form = new Form();
        try
        {
            form.Text = "Auto Captions";
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.MaximizeBox = false;
            form.MinimizeBox = false;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.ClientSize = new Size(570, 470);

            TabControl tabs = new TabControl();
            tabs.Left = 8; tabs.Top = 8; tabs.Width = 554; tabs.Height = 410;
            TabPage tabSource = new TabPage(); tabSource.Text = "Source";
            TabPage tabCaptions = new TabPage(); tabCaptions.Text = "Captions";
            TabPage tabAdvanced = new TabPage(); tabAdvanced.Text = "Advanced";
            TabPage tabOutput = new TabPage(); tabOutput.Text = "Output";
            tabs.TabPages.Add(tabSource);
            tabs.TabPages.Add(tabCaptions);
            tabs.TabPages.Add(tabAdvanced);
            tabs.TabPages.Add(tabOutput);
            form.Controls.Add(tabs);

            // ---- Source tab ----
            int y = 14;
            MakeLabel(tabSource, "Audio to transcribe:", 12, y, 150);
            ComboBox cbSource = MakeCombo(tabSource, 170, y, 350, false);
            cbSource.Items.Add("(Entire project audio mix)");
            foreach (Track t in audioTracks)
                cbSource.Items.Add((t.Index + 1) + ": " + (string.IsNullOrEmpty(t.Name) ? "(unnamed audio track)" : t.Name));
            cbSource.SelectedIndex = 0;
            if (!string.IsNullOrEmpty(st.SourceTrack))
                for (int i = 0; i < audioTracks.Count; i++)
                    if (audioTracks[i].Name == st.SourceTrack) { cbSource.SelectedIndex = i + 1; break; }

            y += 30;
            MakeLabel(tabSource, "Caption range:", 12, y, 150);
            ComboBox cbRange = MakeCombo(tabSource, 170, y, 350, false);
            cbRange.Items.Add("Entire chosen audio");
            cbRange.Items.Add("Current time selection (the highlighted area)");
            cbRange.Items.Add("Current loop region");
            cbRange.SelectedIndex = st.SourceRange == "selection" ? 1 : (st.SourceRange == "loop" ? 2 : 0);

            y += 34;
            MakeLabel(tabSource, "Language:", 12, y, 150);
            ComboBox cbLang = MakeCombo(tabSource, 170, y, 200, true);
            string[] langs = { "Auto-detect", "English (en)", "Spanish (es)", "French (fr)", "German (de)", "Italian (it)",
                "Portuguese (pt)", "Dutch (nl)", "Polish (pl)", "Russian (ru)", "Ukrainian (uk)", "Turkish (tr)",
                "Arabic (ar)", "Hindi (hi)", "Japanese (ja)", "Korean (ko)", "Chinese (zh)" };
            foreach (string l in langs) cbLang.Items.Add(l);
            string savedLang = ParseLanguageCode(st.Language);
            cbLang.SelectedIndex = 0;
            if (savedLang != "auto")
            {
                bool found = false;
                for (int i = 0; i < cbLang.Items.Count; i++)
                    if (ParseLanguageCode(cbLang.Items[i].ToString()) == savedLang) { cbLang.SelectedIndex = i; found = true; break; }
                if (!found) cbLang.Text = savedLang;
            }
            MakeLabel(tabSource, "(or type a code)", 380, y, 120);

            y += 34;
            MakeLabel(tabSource, "Model:", 12, y, 150);
            ComboBox cbModel = MakeCombo(tabSource, 170, y, 200, true);
            string[] models = { "tiny", "base", "small", "medium", "large-v3", "turbo" };
            foreach (string m in models) cbModel.Items.Add(m);
            SelectOrSet(cbModel, st.Model);
            MakeLabel(tabSource, "bigger = more accurate, slower", 380, y, 170);

            y += 34;
            MakeLabel(tabSource, "Device:", 12, y, 150);
            ComboBox cbDevice = MakeCombo(tabSource, 170, y, 100, false);
            cbDevice.Items.Add("auto"); cbDevice.Items.Add("cpu"); cbDevice.Items.Add("cuda");
            SelectOrSet(cbDevice, st.Device);
            cbDevice.SelectedIndex = Math.Max(0, cbDevice.SelectedIndex);
            MakeLabel(tabSource, "(cuda = NVIDIA GPU)", 280, y, 200);

            y += 34;
            MakeLabel(tabSource, "Names / jargon hint:", 12, y, 150);
            TextBox tbPrompt = MakeText(tabSource, 170, y, 350, st.Prompt);
            y += 22;
            MakeLabel(tabSource, "Optional: names and terms to spell correctly, e.g.  Claude, VEGAS Pro, multicam", 170, y, 370);

            y += 34;
            MakeLabel(tabSource, "Python (blank = auto):", 12, y, 150);
            TextBox tbPython = MakeText(tabSource, 170, y, 270, st.PythonPath);
            Button btnPython = MakeButton(tabSource, "Browse...", 446, y - 1, 75);
            btnPython.Click += delegate
            {
                using (OpenFileDialog ofd = new OpenFileDialog())
                {
                    ofd.Title = "Select python.exe";
                    ofd.Filter = "python.exe|python.exe|Executables (*.exe)|*.exe|All files (*.*)|*.*";
                    if (ofd.ShowDialog() == DialogResult.OK) tbPython.Text = ofd.FileName;
                }
            };

            y += 34;
            MakeLabel(tabSource, "Existing transcript:", 12, y, 150);
            TextBox tbTranscript = MakeText(tabSource, 170, y, 270, st.TranscriptPath);
            Button btnTranscript = MakeButton(tabSource, "Browse...", 446, y - 1, 75);
            btnTranscript.Click += delegate
            {
                using (OpenFileDialog ofd = new OpenFileDialog())
                {
                    ofd.Title = "Select a *_words.tsv transcript from an earlier run";
                    ofd.Filter = "Transcript (*.tsv)|*.tsv|All files (*.*)|*.*";
                    if (ofd.ShowDialog() == DialogResult.OK) tbTranscript.Text = ofd.FileName;
                }
            };
            y += 22;
            MakeLabel(tabSource, "Optional: re-use an earlier transcript (skips transcription) to retune caption style instantly.", 170, y, 370);
            MakeLabel(tabSource, "Pick the SAME audio source as that run so the timing lines up.", 170, y + 18, 370);

            // ---- Captions tab ----
            y = 14;
            MakeLabel(tabCaptions, "Style source:", 12, y, 170);
            RadioButton rbPreset = MakeRadio(tabCaptions, "Titles && Text preset by name:", 190, y, 220, !st.StyleFromSelectedEvent);
            GC.KeepAlive(rbPreset); // exists for the mutually-exclusive radio grouping; rbSelected.Checked is all we read back
            y += 24;
            TextBox tbPreset = MakeText(tabCaptions, 210, y, 180, st.Preset);
            y += 24;
            RadioButton rbSelected = MakeRadio(tabCaptions, "Copy the style of the event currently selected on the timeline", 190, y, 400, st.StyleFromSelectedEvent);
            y += 20;
            MakeLabel(tabCaptions, "(carries over font, shadow, outline, pan/crop, effects, etc. - not just", 210, y, 340);
            y += 16;
            MakeLabel(tabCaptions, "the generator preset. Select one such event on the timeline first.)", 210, y, 340);
            y += 34;
            MakeLabel(tabCaptions, "Font size (0 = preset's):", 12, y, 170);
            NumericUpDown numFont = MakeNum(tabCaptions, 190, y, (decimal)st.FontSize, 0m, 400m, 1m, 0);
            CheckBox chkCaps = MakeCheck(tabCaptions, "ALL CAPS", 300, y, 120, st.AllCaps);

            y += 32;
            MakeLabel(tabCaptions, "Max characters per line:", 12, y, 170);
            NumericUpDown numChars = MakeNum(tabCaptions, 190, y, st.MaxChars, 10m, 100m, 1m, 0);
            y += 32;
            MakeLabel(tabCaptions, "Max lines:", 12, y, 170);
            NumericUpDown numLines = MakeNum(tabCaptions, 190, y, st.MaxLines, 1m, 3m, 1m, 0);
            y += 32;
            MakeLabel(tabCaptions, "Longest caption (sec):", 12, y, 170);
            NumericUpDown numMaxDur = MakeNum(tabCaptions, 190, y, (decimal)st.MaxDuration, 1m, 15m, 0.5m, 1);
            y += 32;
            MakeLabel(tabCaptions, "Shortest on screen (sec):", 12, y, 170);
            NumericUpDown numMinDur = MakeNum(tabCaptions, 190, y, (decimal)st.MinDuration, 0m, 5m, 0.1m, 1);
            y += 32;
            MakeLabel(tabCaptions, "Start new caption after pause (sec):", 12, y, 175);
            NumericUpDown numPause = MakeNum(tabCaptions, 190, y, (decimal)st.PauseSplit, 0.1m, 5m, 0.1m, 1);
            y += 32;
            MakeLabel(tabCaptions, "Hold after speech (sec):", 12, y, 170);
            NumericUpDown numHold = MakeNum(tabCaptions, 190, y, (decimal)st.HoldAfter, 0m, 2m, 0.1m, 1);
            y += 32;
            CheckBox chkFillers = MakeCheck(tabCaptions, "Drop filler words (um, uh, hmm...)", 12, y, 300, st.DropFillers);

            y += 34;
            MakeLabel(tabCaptions, "Caption track:", 12, y, 170);
            ComboBox cbTrack = MakeCombo(tabCaptions, 190, y, 330, false);
            cbTrack.Items.Add("(New track at the top)");
            foreach (Track t in videoTracks)
                cbTrack.Items.Add((t.Index + 1) + ": " + (string.IsNullOrEmpty(t.Name) ? "(unnamed video track)" : t.Name));
            cbTrack.SelectedIndex = 0;
            if (!string.IsNullOrEmpty(st.CaptionTrack))
                for (int i = 0; i < videoTracks.Count; i++)
                    if (videoTracks[i].Name == st.CaptionTrack) { cbTrack.SelectedIndex = i + 1; break; }
            y += 22;
            MakeLabel(tabCaptions, "If you pick an existing track, use an empty one that sits above your video.", 190, y, 340);

            // ---- Advanced tab ----
            y = 14;
            MakeLabel(tabAdvanced, "Time shift, seconds (+later / -earlier):", 12, y, 220);
            NumericUpDown numShift = MakeNum(tabAdvanced, 240, y, (decimal)st.TimeShift, -30m, 30m, 0.05m, 2);
            y += 30;
            MakeLabel(tabAdvanced, "Nudges every caption by a fixed amount - handy if they consistently feel early or late.", 12, y, 500);

            y += 30;
            MakeLabel(tabAdvanced, "Max reading speed, chars/sec (0 = off):", 12, y, 220);
            NumericUpDown numCps = MakeNum(tabAdvanced, 240, y, (decimal)st.MaxCharsPerSecond, 0m, 60m, 1m, 0);
            y += 20;
            MakeLabel(tabAdvanced, "Keeps dense captions on screen longer than the usual timing would allow, so they stay readable.", 12, y, 500);
            y += 16;
            MakeLabel(tabAdvanced, "Typical target for English: 17-21.", 12, y, 400);

            y += 30;
            MakeLabel(tabAdvanced, "Min word confidence, 0-1 (0 = off):", 12, y, 220);
            NumericUpDown numConf = MakeNum(tabAdvanced, 240, y, (decimal)st.MinWordConfidence, 0m, 0.99m, 0.05m, 2);
            y += 20;
            MakeLabel(tabAdvanced, "Drops words Whisper itself wasn't confident about - useful on noisy or unclear audio.", 12, y, 500);

            y += 30;
            CheckBox chkAutoCap = MakeCheck(tabAdvanced, "Capitalize the first letter of each caption", 12, y, 350, st.AutoCapitalize);

            y += 30;
            MakeLabel(tabAdvanced, "Find && replace (one per line, old=>new):", 12, y, 350);
            y += 18;
            TextBox tbFindReplace = new TextBox();
            tbFindReplace.Left = 12; tbFindReplace.Top = y; tbFindReplace.Width = 520; tbFindReplace.Height = 90;
            tbFindReplace.Multiline = true;
            tbFindReplace.ScrollBars = ScrollBars.Vertical;
            tbFindReplace.Text = st.FindReplace;
            tabAdvanced.Controls.Add(tbFindReplace);
            y += 96;
            MakeLabel(tabAdvanced, "Example: chatgpt=>ChatGPT  (case-insensitive match, punctuation kept)", 12, y, 500);

            // ---- Output tab ----
            y = 14;
            CheckBox chkTimeline = MakeCheck(tabOutput, "Add captions to the timeline (Titles && Text events)", 12, y, 400, st.AddToTimeline);
            y += 30;
            CheckBox chkSrt = MakeCheck(tabOutput, "Also save an .srt subtitle file (for YouTube, players...)", 12, y, 400, st.SaveSrt);
            y += 40;
            MakeLabel(tabOutput, "Save transcript / .srt in:", 12, y, 150);
            TextBox tbOut = MakeText(tabOutput, 170, y, 270, st.OutputDir);
            Button btnOut = MakeButton(tabOutput, "Browse...", 446, y - 1, 75);
            btnOut.Click += delegate
            {
                using (FolderBrowserDialog fbd = new FolderBrowserDialog())
                {
                    fbd.Description = "Folder for the transcript and .srt files";
                    fbd.SelectedPath = tbOut.Text;
                    if (fbd.ShowDialog() == DialogResult.OK) tbOut.Text = fbd.SelectedPath;
                }
            };

            Button btnGo = MakeButton(form, "Generate", 400, 428, 75);
            btnGo.DialogResult = DialogResult.OK;
            Button btnCancel = MakeButton(form, "Cancel", 485, 428, 75);
            btnCancel.DialogResult = DialogResult.Cancel;
            form.AcceptButton = btnGo;
            form.CancelButton = btnCancel;

            while (true)
            {
                if (form.ShowDialog() != DialogResult.OK) return false;

                string error = null;
                string transcript = tbTranscript.Text.Trim();
                if (transcript.Length > 0 && !File.Exists(transcript))
                    error = "The existing transcript file wasn't found:\n" + transcript;
                else if (tbOut.Text.Trim().Length == 0)
                    error = "Please choose a folder to save the transcript in (Output tab).";
                else if (!chkTimeline.Checked && !chkSrt.Checked)
                    error = "Nothing to produce: tick \"Add captions to the timeline\" and/or \"Also save an .srt file\" (Output tab).";
                else if (cbSource.SelectedIndex > 0 && audioTracks.Count == 0)
                    error = "There are no audio tracks in this project.";
                else if (audioTracks.Count == 0 && transcript.Length == 0)
                    error = "This project has no audio tracks to transcribe.";
                else if (rbSelected.Checked && (object)FindSelectedVideoEvent() == null)
                    error = "\"Copy the style of the selected event\" is chosen, but nothing is currently selected " +
                        "on the timeline. Select the Titles & Text event to copy, or switch to \"preset by name\".";
                if (error != null)
                {
                    MessageBox.Show(error, "Auto Captions", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    continue;
                }

                st.SourceTrack = cbSource.SelectedIndex > 0 ? audioTracks[cbSource.SelectedIndex - 1].Name : "";
                st.SourceRange = cbRange.SelectedIndex == 1 ? "selection" : (cbRange.SelectedIndex == 2 ? "loop" : "all");
                sourceTrack = cbSource.SelectedIndex > 0 ? audioTracks[cbSource.SelectedIndex - 1] : null;
                st.Language = cbLang.Text.Trim().Length == 0 ? "auto" : ParseLanguageCode(cbLang.Text);
                st.Model = cbModel.Text.Trim().Length == 0 ? "small" : cbModel.Text.Trim();
                st.Device = cbDevice.Text.Trim().Length == 0 ? "auto" : cbDevice.Text.Trim();
                st.Prompt = tbPrompt.Text;
                st.PythonPath = tbPython.Text.Trim();
                st.TranscriptPath = transcript;
                st.Preset = tbPreset.Text.Trim().Length == 0 ? "(Default)" : tbPreset.Text.Trim();
                st.StyleFromSelectedEvent = rbSelected.Checked;
                st.FontSize = (double)numFont.Value;
                st.AllCaps = chkCaps.Checked;
                st.MaxChars = (int)numChars.Value;
                st.MaxLines = (int)numLines.Value;
                st.MaxDuration = (double)numMaxDur.Value;
                st.MinDuration = (double)numMinDur.Value;
                st.PauseSplit = (double)numPause.Value;
                st.HoldAfter = (double)numHold.Value;
                st.DropFillers = chkFillers.Checked;
                captionTrack = cbTrack.SelectedIndex > 0 ? videoTracks[cbTrack.SelectedIndex - 1] : null;
                st.CaptionTrack = cbTrack.SelectedIndex > 0 ? videoTracks[cbTrack.SelectedIndex - 1].Name : "";
                st.AddToTimeline = chkTimeline.Checked;
                st.TimeShift = (double)numShift.Value;
                st.MaxCharsPerSecond = (double)numCps.Value;
                st.MinWordConfidence = (double)numConf.Value;
                st.AutoCapitalize = chkAutoCap.Checked;
                st.FindReplace = tbFindReplace.Text;
                st.SaveSrt = chkSrt.Checked;
                st.OutputDir = tbOut.Text.Trim();
                return true;
            }
        }
        finally
        {
            form.Dispose();
        }
    }
}

// BEGIN CaptionBuilder
// Turns a flat list of timed words into readable captions: sensible line
// breaks, no overlaps, minimum on-screen time, and a short hold after speech.
// Kept free of any VEGAS types so it can be tested on its own.

public class CapWord
{
    public double Start;
    public double End;
    public string Text;
    public double Confidence;

    public CapWord(double start, double end, string text)
        : this(start, end, text, 1.0)
    {
    }

    public CapWord(double start, double end, string text, double confidence)
    {
        Start = start;
        End = end;
        Text = text;
        Confidence = confidence;
    }
}

public class Caption
{
    public double Start;
    public double End;
    public List<string> Lines = new List<string>();
    public int WordCount;

    public string Text
    {
        get { return string.Join("\n", Lines.ToArray()); }
    }
}

public class CaptionOptions
{
    public int MaxCharsPerLine = 42;
    public int MaxLines = 2;
    public double MaxDuration = 6.0;   // longest a caption's *speech* may span
    public double MinDuration = 1.0;   // shortest on-screen time (if there is room)
    public double PauseSplit = 0.7;    // a silence this long starts a new caption
    public double HoldAfter = 0.3;     // keep the caption up this long after the last word
    public double LeadIn = 0.1;        // show the caption slightly before the first word
    public double MinGap = 0.04;       // minimum gap between consecutive captions
    public bool DropFillers = false;   // remove um / uh / hmm ...
    public bool AllCaps = false;
    public bool SpaceSeparated = true; // false for languages written without spaces (zh, ja, th ...)
    public double MaxCharsPerSecond = 0;    // 0 = off; extends duration for dense text
    public double MinWordConfidence = 0;    // 0-1, 0 = off; drops low-confidence words
    public bool AutoCapitalize = false;     // capitalize the first letter of each caption
    public List<KeyValuePair<string, string>> FindReplace = new List<KeyValuePair<string, string>>();
}

public static class CaptionBuilder
{
    private const int SentenceBreakMinChars = 15;

    private static readonly Dictionary<string, bool> Fillers = MakeSet(
        "um", "umm", "uh", "uhh", "er", "erm", "hmm", "hm", "mm", "mmm", "mhm");

    private static readonly Dictionary<string, bool> Abbreviations = MakeSet(
        "mr.", "mrs.", "ms.", "dr.", "prof.", "sr.", "jr.", "st.", "vs.", "e.g.", "i.e.");

    private static Dictionary<string, bool> MakeSet(params string[] items)
    {
        Dictionary<string, bool> d = new Dictionary<string, bool>();
        foreach (string s in items) d[s] = true;
        return d;
    }

    public static List<Caption> Build(List<CapWord> input, CaptionOptions o)
    {
        List<CapWord> words = Prepare(input, o);
        List<List<CapWord>> groups = Group(words, o);
        Rebalance(groups, o);

        List<Caption> caps = new List<Caption>();
        foreach (List<CapWord> g in groups) caps.Add(MakeCaption(g, o));
        ApplyTiming(caps, o);
        return caps;
    }

    // ---------- preparation ----------

    private static string LettersOnly(string s)
    {
        StringBuilder sb = new StringBuilder();
        foreach (char c in s)
            if (char.IsLetter(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static string ApplyFindReplace(string text, List<KeyValuePair<string, string>> pairs)
    {
        if (pairs == null || pairs.Count == 0) return text;

        // Match on the "letters/digits core" of the token, case-insensitively,
        // and re-attach whatever leading/trailing punctuation the original
        // token had - so "vegas," matches a rule for "vegas" and comes out
        // "VEGAS,", not "VEGAS" with the comma silently dropped.
        int coreStart = 0;
        while (coreStart < text.Length && !char.IsLetterOrDigit(text[coreStart])) coreStart++;
        int coreEnd = text.Length;
        while (coreEnd > coreStart && !char.IsLetterOrDigit(text[coreEnd - 1])) coreEnd--;
        if (coreStart >= coreEnd) return text;

        string prefix = text.Substring(0, coreStart);
        string core = text.Substring(coreStart, coreEnd - coreStart);
        string suffix = text.Substring(coreEnd);

        foreach (KeyValuePair<string, string> pair in pairs)
        {
            if (string.Equals(core, pair.Key, StringComparison.OrdinalIgnoreCase))
                return prefix + pair.Value + suffix;
        }
        return text;
    }

    private static List<CapWord> Prepare(List<CapWord> input, CaptionOptions o)
    {
        List<CapWord> result = new List<CapWord>();
        double prevEnd = 0.0;
        foreach (CapWord w in input)
        {
            string text = (w.Text ?? "").Trim();
            if (text.Length == 0) continue;
            if (o.MinWordConfidence > 0 && w.Confidence < o.MinWordConfidence) continue;
            if (o.DropFillers && Fillers.ContainsKey(LettersOnly(text)) && LettersOnly(text).Length > 0) continue;

            text = ApplyFindReplace(text, o.FindReplace);

            double start = w.Start;
            double end = w.End;
            if (start < prevEnd) start = prevEnd;   // keep words strictly in time order
            if (end < start) end = start;
            result.Add(new CapWord(start, end, text, w.Confidence));
            prevEnd = end;
        }
        return result;
    }

    // ---------- text measurement ----------

    private static int SepLen(CaptionOptions o)
    {
        return o.SpaceSeparated ? 1 : 0;
    }

    private static int TextLength(List<CapWord> words, CaptionOptions o)
    {
        int total = 0;
        for (int i = 0; i < words.Count; i++)
        {
            if (i > 0) total += SepLen(o);
            total += words[i].Text.Length;
        }
        return total;
    }

    // Greedy word-wrap line count (greedy gives the minimum possible number of lines).
    private static int CountLines(List<CapWord> words, CapWord extra, CaptionOptions o)
    {
        int lines = 1;
        int len = 0;
        int count = words.Count + (extra != null ? 1 : 0);
        for (int i = 0; i < count; i++)
        {
            string t = (i < words.Count) ? words[i].Text : extra.Text;
            if (len == 0) len = t.Length;
            else if (len + SepLen(o) + t.Length <= o.MaxCharsPerLine) len += SepLen(o) + t.Length;
            else { lines++; len = t.Length; }
        }
        return lines;
    }

    private static bool FitsLines(List<CapWord> cur, CapWord extra, CaptionOptions o)
    {
        return CountLines(cur, extra, o) <= o.MaxLines;
    }

    private static string StripClosers(string s)
    {
        return s.TrimEnd('"', '\'', ')', ']', '}', '\u201D', '\u2019', '\u00BB');
    }

    private static bool EndsSentence(string word)
    {
        string t = StripClosers(word);
        if (t.Length == 0) return false;
        char c = t[t.Length - 1];
        if (c == '?' || c == '!' || c == '\u2026' || c == '\u3002' || c == '\uFF01' || c == '\uFF1F') return true;
        if (c == '.') return !Abbreviations.ContainsKey(t.ToLowerInvariant());
        return false;
    }

    private static bool EndsClause(string word)
    {
        string t = StripClosers(word);
        if (t.Length == 0) return false;
        char c = t[t.Length - 1];
        return c == ',' || c == ';' || c == ':' || c == '\u2014' || c == '\u2013' || c == '\uFF0C' || c == '\u3001';
    }

    // ---------- grouping ----------

    private static List<List<CapWord>> Group(List<CapWord> words, CaptionOptions o)
    {
        List<List<CapWord>> groups = new List<List<CapWord>>();
        List<CapWord> cur = new List<CapWord>();
        int capacity = o.MaxLines * o.MaxCharsPerLine;

        for (int i = 0; i < words.Count; i++)
        {
            CapWord w = words[i];
            if (cur.Count > 0)
            {
                CapWord prev = cur[cur.Count - 1];
                bool brk = false;
                if (w.Start - prev.End > o.PauseSplit) brk = true;
                else if ((w.End - cur[0].Start) > o.MaxDuration) brk = true;
                else if (!FitsLines(cur, w, o)) brk = true;
                else if (EndsSentence(prev.Text) && TextLength(cur, o) >= SentenceBreakMinChars) brk = true;
                else if (EndsClause(prev.Text) && TextLength(cur, o) >= capacity * 0.6) brk = true;

                if (brk)
                {
                    groups.Add(cur);
                    cur = new List<CapWord>();
                }
            }
            cur.Add(w);
        }
        if (cur.Count > 0) groups.Add(cur);
        return groups;
    }

    // Avoid a caption that is a single stranded word by pulling the previous
    // caption's last word forward, when it still fits and stays continuous speech.
    private static void Rebalance(List<List<CapWord>> groups, CaptionOptions o)
    {
        for (int i = 1; i < groups.Count; i++)
        {
            List<CapWord> g = groups[i];
            List<CapWord> p = groups[i - 1];
            if (g.Count != 1 || p.Count < 3) continue;

            CapWord prevLast = p[p.Count - 1];
            if (EndsSentence(prevLast.Text)) continue;                       // g starts a new sentence
            if (g[0].Start - prevLast.End > o.PauseSplit) continue;          // separated by a real pause

            List<CapWord> candidate = new List<CapWord>();
            candidate.Add(prevLast);
            candidate.Add(g[0]);
            if (CountLines(candidate, null, o) > o.MaxLines) continue;
            if (g[0].End - prevLast.Start > o.MaxDuration) continue;

            p.RemoveAt(p.Count - 1);
            g.Insert(0, prevLast);
        }
    }

    // ---------- caption construction ----------

    private static string CapitalizeFirst(string s)
    {
        if (s.Length == 0) return s;
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLetter(s[i]))
            {
                if (char.IsUpper(s[i])) return s;
                return s.Substring(0, i) + char.ToUpperInvariant(s[i]) + s.Substring(i + 1);
            }
            if (char.IsDigit(s[i])) return s; // "3 apples" - nothing to capitalize
        }
        return s;
    }

    private static Caption MakeCaption(List<CapWord> g, CaptionOptions o)
    {
        Caption c = new Caption();
        c.Start = g[0].Start;
        c.End = g[g.Count - 1].End;
        c.WordCount = g.Count;
        c.Lines = WrapLines(g, o);
        if (o.AutoCapitalize && c.Lines.Count > 0)
            c.Lines[0] = CapitalizeFirst(c.Lines[0]);
        if (o.AllCaps)
            for (int i = 0; i < c.Lines.Count; i++) c.Lines[i] = c.Lines[i].ToUpperInvariant();
        return c;
    }

    private static string JoinWords(List<CapWord> words, int from, int to, CaptionOptions o)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = from; i < to; i++)
        {
            if (i > from && o.SpaceSeparated) sb.Append(' ');
            sb.Append(words[i].Text);
        }
        return sb.ToString();
    }

    private static List<string> WrapLines(List<CapWord> words, CaptionOptions o)
    {
        List<string> lines = new List<string>();
        int n = words.Count;
        int total = TextLength(words, o);

        if (o.MaxLines <= 1 || total <= o.MaxCharsPerLine)
        {
            lines.Add(JoinWords(words, 0, n, o));
            return lines;
        }

        int greedyLines = CountLines(words, null, o);

        if (greedyLines == 2 && n >= 2)
        {
            // Balanced two-line split, preferring to break after a comma/sentence end.
            int bestSplit = -1;
            double bestCost = double.MaxValue;
            for (int s = 1; s < n; s++)
            {
                int l1 = TextLength(words.GetRange(0, s), o);
                int l2 = TextLength(words.GetRange(s, n - s), o);
                if (l1 > o.MaxCharsPerLine || l2 > o.MaxCharsPerLine) continue;
                double cost = Math.Abs(l1 - l2) + (l1 > l2 ? 1 : 0);
                if (EndsClause(words[s - 1].Text) || EndsSentence(words[s - 1].Text)) cost -= 8;
                if (cost < bestCost) { bestCost = cost; bestSplit = s; }
            }
            if (bestSplit > 0)
            {
                lines.Add(JoinWords(words, 0, bestSplit, o));
                lines.Add(JoinWords(words, bestSplit, n, o));
                return lines;
            }
        }

        // Greedy fill (3+ lines, or a two-line case with an over-long word).
        int lineStart = 0;
        int len = 0;
        for (int i = 0; i < n; i++)
        {
            int t = words[i].Text.Length;
            if (i == lineStart) { len = t; continue; }
            if (len + SepLen(o) + t <= o.MaxCharsPerLine) { len += SepLen(o) + t; }
            else
            {
                lines.Add(JoinWords(words, lineStart, i, o));
                lineStart = i;
                len = t;
            }
        }
        lines.Add(JoinWords(words, lineStart, n, o));
        return lines;
    }

    // ---------- timing ----------

    private static void ApplyTiming(List<Caption> caps, CaptionOptions o)
    {
        int n = caps.Count;
        double[] rawStart = new double[n];
        double[] rawEnd = new double[n];
        for (int i = 0; i < n; i++)
        {
            rawStart[i] = caps[i].Start;
            rawEnd[i] = caps[i].End;
        }

        // Start slightly before the first word, but never into the previous caption's speech.
        for (int i = 0; i < n; i++)
        {
            double s = rawStart[i] - o.LeadIn;
            double floor = (i > 0) ? rawEnd[i - 1] : 0.0;
            if (s < floor) s = floor;
            if (s < 0) s = 0;
            if (s > rawStart[i]) s = rawStart[i];
            caps[i].Start = s;
        }

        // End after the last word plus a hold, at least MinDuration (and at least a
        // reading-speed floor if MaxCharsPerSecond is set, for dense captions), never
        // overlapping the next.
        for (int i = 0; i < n; i++)
        {
            double limit = (i + 1 < n) ? caps[i + 1].Start - o.MinGap : double.MaxValue;
            double minDur = o.MinDuration;
            if (o.MaxCharsPerSecond > 0)
            {
                int chars = 0;
                foreach (string line in caps[i].Lines) chars += line.Length;
                double readingFloor = chars / o.MaxCharsPerSecond;
                if (readingFloor > minDur) minDur = readingFloor;
            }
            double end = Math.Max(rawEnd[i] + o.HoldAfter, caps[i].Start + minDur);
            if (end > limit) end = limit;
            if (end < rawEnd[i]) end = rawEnd[i];      // never cut off spoken words
            if (end <= caps[i].Start) end = caps[i].Start + 0.05;
            caps[i].End = end;
        }
    }
}

public static class SrtWriter
{
    public static string FormatTime(double seconds)
    {
        long ms = (long)Math.Round(seconds * 1000.0);
        if (ms < 0) ms = 0;
        long h = ms / 3600000; ms -= h * 3600000;
        long m = ms / 60000; ms -= m * 60000;
        long s = ms / 1000; ms -= s * 1000;
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}", h, m, s, ms);
    }

    public static string Build(List<Caption> caps, double offsetSeconds)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < caps.Count; i++)
        {
            sb.Append(i + 1).Append("\r\n");
            sb.Append(FormatTime(caps[i].Start + offsetSeconds)).Append(" --> ")
              .Append(FormatTime(caps[i].End + offsetSeconds)).Append("\r\n");
            foreach (string line in caps[i].Lines) sb.Append(line).Append("\r\n");
            sb.Append("\r\n");
        }
        return sb.ToString();
    }
}
// END CaptionBuilder

