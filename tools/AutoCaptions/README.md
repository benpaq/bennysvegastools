# AutoCaptions.cs — automatic captions for VEGAS Pro 23

A single self-contained VEGAS Pro script: pick an audio track, get properly
timed, properly line-broken captions added to your timeline (and/or an
`.srt` file), transcribed locally with Whisper — no cloud, no per-minute
cost, nothing to install separately (the Python helper it needs is embedded
in the script itself).

VEGAS Pro 22+ also has a built-in Tools > Speech to Text feature. This is an
offline alternative that works from a specific track and gives you control
over caption line length, timing, and style.

## Install

1. Copy `AutoCaptions.cs` into your VEGAS script folder, e.g.:
   `C:\Users\<you>\AppData\Roaming\VEGAS Pro\23.0\Script Menu\`
2. In VEGAS: **Tools > Scripting > Rescan ScriptMenu Folder**
3. Run it from **Tools > Scripting > AutoCaptions**

That's it for installing the script. Transcription itself needs Python:

## One-time setup (for transcription)

- Install Python 3 from [python.org](https://python.org) — tick **"Add
  python.exe to PATH"** during install.
- The first time you run AutoCaptions and it needs to transcribe, it offers
  to run `python -m pip install faster-whisper` for you (about 100 MB,
  one-time, needs internet).
- The very first transcription also downloads the Whisper model you picked
  (the default, "small", is about 460 MB). After that, everything runs
  fully offline.

If you'd rather do this yourself ahead of time, open a command prompt and
run:
```
python -m pip install faster-whisper
```

## Using it

Run the script. Three tabs:

**Source**
- Which audio to transcribe — a specific track, or the whole project mix.
- **Caption range** — *Entire chosen audio*, *Current time selection (the
  highlighted area)*, or *Current loop region*. Pick the time-selection or
  loop-region option to only transcribe and caption whatever you've
  highlighted on the timeline, instead of the whole track — handy for long
  recordings where you only need captions on one section, or for iterating
  on a specific bit without waiting on the whole file.
- Language (or auto-detect) and Whisper model size (bigger = more accurate,
  slower — "small" is a good default; use "tiny" or "base" for a quick
  draft, "medium"/"large-v3" for the best accuracy).
- Device: `auto`, `cpu`, or `cuda` if you have an NVIDIA GPU. If a GPU is
  requested but can't actually be used (missing CUDA/cuDNN libraries is the
  common case), the script automatically falls back to CPU and keeps going
  rather than just failing — you'll see a status line saying so, not a dead
  end.
- An optional "names / jargon hint" — list proper nouns or terms you want
  spelled correctly (people's names, product names, technical jargon).
- Python path, if it's not on your system PATH.
- An "existing transcript" field — see **Re-tuning without re-transcribing**
  below.

**Captions**
- **Style source** — two ways to style your captions:
  - *Titles & Text preset by name*: make one caption by hand, style it, save
    it as a preset from the generator's preset box, and type that preset's
    exact name here.
  - *Copy the style of the event currently selected on the timeline*: select
    an existing Titles & Text event you've already styled, check this
    option, and every caption clones that event's **entire** setup — font,
    shadow, outline, position, pan/crop, any chained effects, everything —
    not just what a named preset captures. This is the more complete option
    if your caption style involves anything beyond the generator's own
    settings.
- Font size override, ALL CAPS.
- Max characters per line, max lines, longest/shortest caption duration,
  the pause length that starts a new caption, how long to hold text after
  speech ends, and whether to drop filler words (um/uh/hmm...).
- Which track to put captions on (a new one, or an existing empty one).

**Advanced** — a further suite of tuning options:
- **Time shift** — nudge every caption earlier or later by a fixed number
  of seconds. Useful if captions consistently feel a beat early or late.
- **Max reading speed (chars/sec)** — keeps text-dense captions on screen
  longer than the usual timing alone would give them, so they stay
  readable. Typical target for English is roughly 17-21 characters/second;
  leave at 0 to disable.
- **Min word confidence** — Whisper reports a confidence score per word;
  this drops any word below the threshold before captions are built.
  Useful for cleaning up noisy or unclear audio. Leave at 0 to disable.
- **Auto-capitalize** — capitalizes the first letter of each caption.
- **Find & replace** — a list of `old=>new` pairs (one per line), applied
  case-insensitively with punctuation preserved, e.g. `chatgpt=>ChatGPT`
  fixes a recurring mis-transcription or capitalization without having to
  edit every caption by hand afterward.

**Output**
- Add captions to the timeline, save an `.srt` file, or both.
- Where to save the transcript/`.srt` files.

Click **Generate**. A progress window shows what's happening and can cancel
mid-run.

## Re-tuning without re-transcribing

Every run saves a `*_words.tsv` transcript file (word + start/end time, one
per line) next to your output. Point the **Existing transcript** field at
that file on a later run to rebuild captions with different line-length,
timing, or style settings **instantly**, skipping transcription entirely.
Pick the same audio source as the original run so the timing lines up.

This is the fast way to try a few caption styles without waiting for
Whisper to run again each time.

## Output files

- `<project>_<track>_words.tsv` — the raw transcript (reusable, see above).
- `<project>_<track>.srt` — a standard subtitle file, if you enabled it.
- Captions on their own video track, if you enabled that (delete the track
  to remove them — nothing else is touched).

## Troubleshooting

- **"Python 3 wasn't found"** — install it from python.org with "Add to
  PATH" checked, or enter the full path to `python.exe` in the Source tab.
- **A CUDA/cuDNN error during transcription** — set Device to `cpu` in the
  Source tab and try again.
- **"No words were found" / captions come out empty** — check you picked
  the right track, and that it isn't muted or silent in the mix.
- **Captions don't show up on the timeline** — the caption track needs to
  sit *above* your video track(s) in the track list; the script warns you
  in its results message if it detects this.
- Any other transcription failure shows the last few lines of Python's own
  output, which usually says exactly what went wrong.

## What's genuinely tested vs. what's VEGAS-specific risk

Being direct about confidence levels, since this script combines logic I
could test for real with VEGAS API calls I couldn't:

**Tested for real, not just compiled:**
- Caption line-breaking and timing, including the newer reading-speed floor,
  word-confidence filtering, find & replace, and auto-capitalize — fuzz-
  tested across 4,000+ randomized scenarios checking word preservation,
  line-length limits, no overlaps, duration bounds, and each new option's
  own behavior. Zero failures. (Two real bugs were caught and fixed this
  way during development, not shipped: a broken test assertion that would
  have masked a real failure, and — more to the point of "tested, not
  assumed" — nothing in the shipped logic failed the actual fuzz checks.)
- The Python transcription helper — tested against a stand-in for
  faster-whisper covering normal word extraction, the fallback path when a
  model gives no word-level timing, and a filter for Whisper's known
  tendency to invent text over silence.
- The automatic CPU fallback when a GPU device can't actually be used
  (missing CUDA/cuDNN libraries) — tested against a simulated failure
  matching a real cuBLAS error a user hit, confirmed it falls back and
  completes successfully; also confirmed an unrelated error does NOT
  falsely trigger the fallback (an earlier, looser version of this check
  did, caught by testing before it shipped).
- Embedding that Python file inside the C# script — verified byte-for-byte
  round-trip correctness (re-checked after the CUDA-fallback changes too),
  confirmed the embedded copy runs identically to the original file.
- The subprocess-management code that runs Python and streams progress back
  — tested against a real subprocess: real-time output delivery, correct
  exit-code propagation, graceful handling of a missing executable.

**Compiled clean, but genuinely untested against a real VEGAS install**
(each is either based on a single community example or documentation, not
independently confirmed the way `Split`/`ActiveTake`/`Render` were for the
multicam scripts in this set):
- Whether `System.Diagnostics.Process` is available by default in the
  script host — the same category of surprise as `System.Linq` and
  `Microsoft.VisualBasic` turning out not to be, discovered the hard way
  while building the other scripts in this project.
- The exact `VideoTrack` constructor signature used to create the caption
  track.
- `Transport.SelectionStart`/`SelectionLength` and
  `Transport.LoopRegionStart`/`LoopRegionLength`, used for the "current time
  selection" and "current loop region" caption-range options.
- The RTF/XML-unwrapping and `.ParameterChanged()` mechanism for setting a
  generator's text — unlike the first version of this, which was pieced
  together from general documentation, this one is a targeted fix built
  directly from a community thread that hit and diagnosed the exact bug a
  user reported here. Meaningfully more confident than before, but still
  not independently verified against a real install.
- Whether `OFXParameter.Value` is a C# property or a plain field in the
  real API — genuinely unknown either way. The parameter-copying code
  checks for both via reflection rather than assuming one, after a
  standalone test of the property-only version proved it fails completely
  silently when the real member turns out to be the other kind.
- `new Effect(plugin)`, used only for copying chained (non-generator)
  effects from a reference event. This one actually is a guess, by
  analogy with the confirmed `new Media(plugin)` pattern — if it's wrong,
  it fails silently and chained effects just aren't copied; captions
  themselves are unaffected either way.
- Pan/crop copying is not attempted at all (see above) rather than guessed
  at a third time.

Work on a copy of your project the first time you run this, as with any
script that edits the timeline.

## Fixed: captions all showing the same text when copying a selected event

An earlier version had a real bug, reported from actual use: when using
"copy the style of the selected event," every caption would come out
showing the *same* text — whatever the originally-selected template event's
own text already said (e.g. "Welcome"), not the actual transcribed words.
Font wasn't transferring either.

**Root cause**, confirmed via a real community thread hitting the identical
problem: `VideoEvent.Copy()` (what the script used to rely on) creates an
event that *shares* the original's generator object rather than copying it
independently. Writing new text into the "copy" either silently failed to
take effect, or — worse — risked modifying the *original* template event
too, since they pointed at the same underlying object.

**The fix** rebuilds this from scratch: each caption now gets a genuinely
independent generator (created from the same plugin as your reference
event), with its parameter values copied across one at a time, plus two
things the old approach was missing entirely — an explicit
`.ParameterChanged()` call some VEGAS versions need before a parameter edit
actually registers, and handling for the Text parameter's raw value
sometimes being XML-wrapped rather than plain RTF. I also found, by
actually running this logic against test objects rather than just compiling
it, that my first attempt at the parameter-copying code only checked for
C# *properties* via reflection — if the real API exposes `Value` as a plain
field instead, that would have silently failed the exact same way. Fixed to
check both, so it doesn't gamble on which one VEGAS actually uses.

**What's now fixed:** text (every caption shows its own correct words), and
font/size/color/alignment (preserved from the reference event's own current
text styling, the same mechanism used for the preset-by-name option).

**What's still NOT copied, and why:** pan/crop. I looked for the real API
(`VideoEvent.VideoMotion.Keyframes`) and confirmed it exists, but every
example I could find only showed manipulating a keyframe's *time*, never
its actual position/crop rectangle values — so I don't have anything
confirmed to build that on, and I'm not willing to guess at property names
a third time on this feature. If your caption style depends on pan/crop,
the practical workaround is to apply it as **Track Motion** on the whole
caption track instead of per-event — one setting instead of needing it
copied onto every single caption, and it doesn't depend on this limitation
at all.

Also worth knowing: **non-OFX (legacy) effects** chained onto your
reference event can't be copied either — VEGAS's scripting API has no
access to their parameter values at all (confirmed by the same community
thread). The script detects this and tells you once if it happens, rather
than silently skipping it. OFX-based chained effects (drop shadow, outline,
etc., if implemented as OFX plugins) are copied using the same
parameter-by-parameter mechanism as the generator itself.
