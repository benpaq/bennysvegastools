# Auto-switch a VEGAS Pro 23 multicam track by audio volume

Two ways to do this, pick one:

## Option A (recommended) — AutoSwitchMulticamUI.cs, all-in-one

One script, run from inside VEGAS. It:
1. Auto-detects your multicam track.
2. Pops a small dialog where you assign each camera/Take slot to one of the
   audio tracks already on your timeline, and set the tuning knobs.
3. Measures each assigned mic's loudness, and applies the cuts — including a **pre-roll**, so the cut lands slightly
   before the new speaker starts talking rather than reacting after the
   fact (this is what most human editors do by ear).
4. Cleans up after itself (restores mute states, deletes temp files).

### Setup
1. Sync/group your cameras in VEGAS normally (Add As Takes), so you have
   one track with events holding multiple Takes (Take 0, Take 1, ...).
2. Make sure each camera's audio is already on its own track on the
   timeline.
3. Copy `AutoSwitchMulticamUI.cs` to your VEGAS script folder, e.g.:
   `C:\Users\<you>\AppData\Roaming\VEGAS Pro\23.0\Script Menu\` (the Benny's VEGAS Tools installer does this for you)
4. Tools > Scripting > Rescan ScriptMenu Folder, then run
   Tools > Scripting > AutoSwitchMulticamUI.
5. In the dialog: for each Take, pick which audio track is that camera's
   mic. Adjust the tuning if you like (defaults are reasonable), then OK.

### Multicam audio track
If your multicam group also has a dedicated **audio** track with its own
parallel multi-take structure (mirroring the video track's camera takes —
the standard way VEGAS links audio to a multicam group), the script
auto-detects it and switches it in lockstep with the video, so the audio
that plays actually follows whichever camera is active. If it finds more
than one candidate it'll ask which one; if it finds none, it just switches
video (this is expected if your setup instead relies on a single separate
program-audio track that isn't itself a multi-take multicam track).

### Tuning fields
| Field | What it does |
|---|---|
| Analysis window (sec) | How finely volume is sampled. Smaller = more responsive, noisier. |
| Switch threshold (dB) | How much louder a new camera must be to "win" — prevents flicker. |
| Min hold time (sec) | Minimum time to stay on a camera before switching again. |
| Pre-roll / lead (sec) | How far *before* the volume trigger to place the actual cut. 0.2-0.4s is a natural range. |
| Silence floor (dBFS) | Below this, a track is treated as silent and won't be switched to. |
| Click/keystroke guard (sec) | A candidate camera must stay loudest for this long before it takes over, so a single mouse click or keystroke can't trigger a switch on its own. Keep it at 1.5-2x your analysis window; default 0.15s. Set to 0 to disable (not recommended if any mic can pick up typing/clicks). |
| Balance mic levels | On by default. Measures each mic against its own noise floor and normal talking level, and smooths over ~0.3 s, so a hotter mic or voice bleed doesn't steal the shot. With it on, the silence floor only acts as an extra minimum. |
| Split screen on overlap (sec) | When two or more people talk at once for at least this long, they're shown side by side (stacked for a vertical project, 2x2 for four people). Default 1.0. Set to 0 to turn it off. |

### Split screen when people talk over each other (v1.2)
Wherever 2+ people talk together, the script puts each of them on a
**"Split screen 1", "Split screen 2", ...** track directly above the multicam
track, framed with Pan/Crop so each face fills its slice of the frame. The
multicam cuts underneath aren't touched, so you can trim, move or delete any
split event and the normal cut shows through. Running the script again
clears and rebuilds the split events in the analysed range. Audio keeps
following the main cut.

### Speed (v1.2)
The script no longer renders every mic track. It reads each event's source
file directly: WAV files natively (about 2 seconds per hour of audio), and
anything else (camera .mp4/.mov, .m4a, .mp3) with the ffmpeg that the
installer puts in `%LOCALAPPDATA%\BennysVegasTools\AutoSwitchMulticam\`
(about 15 seconds per hour). It honours each event's Channels setting, so two
mics recorded to the left/right of one file still work. A track only falls
back to the old render if it has something the direct reader can't follow
(changed playback rate, offline media, unusual channel setting); the done
message says which tracks were read directly. Volume envelopes and track FX
are ignored for analysis, which is fine because mic balancing evens out gain.

### Presets

The dialog has a **Preset** dropdown with four built-in starting points
(Default, Podcast (quiet room), Loud room / crosstalk, Fast cuts) — picking
one fills in all the tuning fields at once. Once you've dialed in settings
that work for your setup, hit **Save As...**, give it a name, and it'll show
up in the dropdown every time you run the script from then on (stored in
`%APPDATA%\VEGAS Pro Scripts\AutoSwitchMulticamUI_presets.txt` — plain text,
safe to back up or edit by hand). **Delete** removes a saved preset (built-in
ones can't be deleted).

**Work on a copy of your project.** This script mutes/unmutes tracks and
runs VEGAS's render pipeline as part of normal operation.

### Honesty check on this one
The timeline-editing calls (`Split`, `ActiveTake`) are the same
well-documented ones used in Option B below. The render-automation part
(`Vegas.Render`, `Renderers`/`Templates`, `RenderArgs`) is built from
community script examples, not something I could test against a real
VEGAS Pro 23 install — the two lines most likely to need a small tweak on
your system are marked `FRAGILE` in the file, with the alternative to try.
If it errors out on the render step, fall back to Option B, which sidesteps
VEGAS's render API entirely.

## Option B (fallback) — manual CSV workflow

If Option A's render step doesn't work on your system, or you'd rather
inspect/tweak the decision list before touching VEGAS:

1. **Export each camera's audio as WAV** yourself (Render As, same time
   selection for every camera, so they all start at the same timeline
   position) — `cam0_audio.wav`, `cam1_audio.wav`, ... in Take order.
2. **Run the analyzer:**
   ```
   pip install numpy
   python analyze_audio_switch.py \
       --inputs cam0_audio.wav cam1_audio.wav cam2_audio.wav \
       --window 0.5 --hysteresis-db 3 --min-hold 1.5 --lead-time 0.3 --sustain-time 0.15 \
       --output switches.csv
   ```
   Open `switches.csv` to sanity-check it before touching VEGAS.
3. **Run `AutoSwitchMulticam.cs`** in VEGAS (same install steps as above).
   It asks for your multicam track and the CSV, then applies the cuts.

## Limitations (apply to both options)

- This is volume-based ("who's loudest"), not speech/voice-activity
  detection — background noise, music, or off-mic laughter can fool it.
  Hysteresis, min-hold, and the silence floor soften that, but review the
  cuts afterward.
- Camera index must match Take order in VEGAS (Option A's dialog shows
  track names so this is less error-prone than Option B's numeric CSV).
- Pre-roll pulls cuts earlier uniformly; it doesn't detect an in-breath or
  a turn-to-speak specifically, so treat 0.2-0.4s as a good default rather
  than a precise "anticipation" model.
- The click/keystroke guard works by requiring a candidate to win several
  *consecutive* windows before switching — a real guard against one-off
  transients, but it adds a small delay (roughly one guard-length) to every
  real speaker change too. If your mics never pick up keyboard/mouse noise,
  you can set it to 0 for the snappiest possible response.
- Every switch is guaranteed to produce a segment at least `min-hold`
  seconds long, **including the very last segment of the whole sequence**
  (from the final switch to the end of the analyzed range). An earlier
  version of this guarantee only checked gaps *between* switches and missed
  that last one — confirmed and fixed via a 5000-trial randomized test
  covering a wide range of window/min-hold/lead/sustain combinations, with
  zero violations after the fix. If you want genuinely fast back-and-forth
  cuts, that's what min-hold is for — lower it deliberately rather than
  hitting a stray short segment as a side effect.

## declick_audio.py — actually removing clicks from the audio

The switcher's "click guard" above only stops a click from *triggering a
camera switch* — the click is still audible in whatever audio ends up in
your mix. If you want the clicks gone from the audio itself, that's a
different, offline tool: `declick_audio.py`.

**Why this can't be a VEGAS "plugin":** the scripting API has no access to
raw audio samples, so it can't repair a waveform — only compiled VST/OFX
audio effects (a different C++ toolchain) can do that inside VEGAS. This
script does the repair externally on rendered WAV files; you then drop the
cleaned file back onto the track yourself (drag the new file onto the
track's media, or use VEGAS's "Replace Media" — no scripting needed for
that part, and doing it manually is safer than a script guessing how to
swap media on an already-set-up multicam group).

### How it works
A click is a short, sharp, broadband jump in the waveform — very different
from continuous speech. The script finds spots where a track's
sample-to-sample derivative spikes far above what's locally normal (using a
robust per-block statistic, so it adapts to quiet vs. loud passages), then:
- **Short spikes** (a click) get linearly interpolated over — removed.
- **Longer loud stretches** (a real word, a knock, a cough) are left
  completely untouched and just reported, so nothing that isn't actually a
  click gets eaten.

### Usage
```
pip install numpy

# Preview first — always do this before committing to a sensitivity setting
python declick_audio.py --inputs cam0_audio.wav --dry-run

# Then actually repair it
python declick_audio.py --inputs cam0_audio.wav --output-dir cleaned/
```

Batch multiple tracks with **per-track customization** via a JSON config
(any track not listed just uses the command-line defaults):
```
python declick_audio.py \
    --inputs cam0_audio.wav cam1_audio.wav cam2_audio.wav \
    --config track_settings.json --output-dir cleaned/
```
```json
{
  "cam1_audio.wav": { "sensitivity": 4.0, "max_click_ms": 25 },
  "cam2_audio.wav": { "sensitivity": 8.0 }
}
```
(cam1 here has a clacky mechanical keyboard nearby, so it's tuned more
aggressive; cam2's mic barely picks up clicks, so it's tuned to leave more
alone.)

### Tuning knobs
| Setting | What it does | Default |
|---|---|---|
| `sensitivity` | Lower = catches more (more false positives on real transients); higher = more conservative | 6.0 |
| `max_click_ms` | Longest region it will auto-repair; longer candidates are reported, not touched | 15 ms |
| `min_gap_ms` | Nearby flagged samples within this gap get merged into one region | 5 ms |
| `pad_ms` | Extra context blended in on each side of a repair for a smoother splice | 1.0 ms |
| `block_ms` | Window size for computing "what's normal here" | 50 ms |

Every run also writes a `<name>_declick_report.csv` listing every repaired
click's timestamp and every skipped (too-long) candidate — worth a quick
look/listen before you trust the output on an important take.

I tested this against synthetic audio with real inserted clicks, a
genuinely loud 60ms word, and a 30ms broadband noise burst: it correctly
repaired the clicks, left the loud word essentially untouched, and flagged
(rather than deleted) the longer noise burst for manual review.

## DeclickTrackAudio.cs — the same repair, scripted inside VEGAS

`declick_audio.py` requires exporting audio and dragging the cleaned file
back in yourself. `DeclickTrackAudio.cs` does the same detection/repair
algorithm (ported directly to C#, verified to produce matching results) but
runs it inside VEGAS end-to-end:

1. You pick an audio track and a sensitivity preset (or customize the
   individual settings — same knobs as the Python tool).
2. It solos + renders each of that track's events, detects and repairs
   clicks, and adds the cleaned audio back as a **new Take** on that same
   event — non-destructively. Your original audio is still there as
   another take; nothing is overwritten.
3. Cleaned WAV files are saved to a folder you choose (defaulting to a
   "Declicked Audio" folder next to your project file), **not** a temp
   folder — VEGAS references media by file path rather than embedding it,
   so that folder needs to stick around for as long as the project does.

Install/run the same way as the other scripts (copy to the Script Menu
folder, Rescan, run from Tools > Scripting). Work on a copy of your project
first, as with everything else here.

## AutoCaptions.cs — automatic captions from an audio track

This one's grown into its own standalone script with its own dialog UI —
see **AutoCaptions_README.md** for install steps, usage, and tuning.
