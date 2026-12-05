# Sync Lav Mics (Benny's VEGAS Tools)

Lines up two (or more) mics that recorded the same conversation, usually two lav mics close to
each other, so playing them together sounds full instead of hollow, phasey or "underwater".

That bad sound is comb filtering: the same voice arrives in both mics a little apart in time, and
when the two are mixed some frequencies cancel. A gap of just 1 ms already notches out 500 Hz,
1.5 kHz, 2.5 kHz and so on. Lining the clips up by eye in the timeline can't get close enough.

## What it fixes

| Problem | What the script does |
|---|---|
| Clips a few ms (or seconds) apart | Finds the exact offset by cross-correlation (accurate to a few microseconds, a fraction of a sample) and slips the event's audio. The event itself doesn't move, so anything grouped with it stays put. |
| Drift: in sync at the start, off by the end | Recorders with separate clocks run at slightly different speeds (20-50 ppm is normal, about 70-180 ms per hour). It measures the offset all through the take and corrects the speed with the event's playback rate, using plain resampling (no time-stretch artefacts; the pitch change is far below hearing). |
| One mic upside-down (polarity) | Turns on that event's Invert Phase. |
| Two people, one lav each | Your voice reaches the other person's lav ~1 ms late for every 34 cm between you, and theirs reaches yours just as late, so no single offset fixes both. When it detects this, it splits the synced mic at quiet moments between turns and lines up each part to whoever is talking, so the bleed adds up instead of phasing. |

| The other lav still picks you up | Optional, on by default: **lower the mic that isn't being talked into** (10 dB). A mic is only lowered when it is clearly just carrying the other person's voice; whoever is talking is never turned down, and when you both talk at once both stay up. In VEGAS this is a volume envelope on each mic track; in the app it's baked into the files. |

## Audition (or any editor): the Sync Lav Mics app

Start menu > **Sync Lav Mics** (or the button in the Benny's VEGAS Tools app). Drop the recorders'
WAV files on it: the first is the reference and is left alone, every other mic is written as
`<name> (synced).wav` next to the original, lined up with the reference from the very first sample
(offset, drift, polarity, per-talker, and the same length as the reference). With the "lower" option
on, the reference is also written as `<name> (ducked).wav`. In Audition's Multitrack, put the
reference (or its ducked copy) and the synced file(s) on their own tracks at the same start time.

The recorders can have started up to a minute apart (adjustable up to 10 minutes). Talker
changes get a 20 ms crossfade, and drift is fixed by high-quality resampling, so no clicks or
time-stretch sound. The originals are never changed.

## Install

Installed by the Benny's VEGAS Tools installer: the VEGAS script to `Documents\Vegas Script Menu\Sync Lav Mics.cs`,
and the app window as a Start menu shortcut (it's part of the Benny's VEGAS Tools app, which compiles the same
engine file).
It reads non-WAV audio with the ffmpeg that comes with Auto Switch Multicam (or one on your PATH).
WAV files never need it.

## Use in VEGAS

1. Put each mic on its own audio track, roughly lined up (within the search range, 5 s by default).
   Two mics recorded onto the left/right of one stereo file work too, as long as each track's
   event is set to left only / right only.
2. Select the mic events to sync: at least one on each of two tracks.
3. **Tools > Scripting > Sync Lav Mics**. Pick the reference mic (it never changes; the others are
   lined up to it), then **Sync**.
4. Read the report: how far each mic moved, the drift it fixed, whether it flipped polarity, and
   whether it found two talkers. **Edit > Undo** puts everything back in one step.

To re-run with different settings, undo first: it measures the source files, not what's already
been changed, but per-talker pieces are each measured on their own and short ones may be skipped.

## Settings

- **Search range**: how far apart (in seconds) the clips may be before syncing. Raise it if the
  mics weren't lined up roughly first.
- **Fix drift**: on by default. Only touches the playback rate if the drift is more than 0.05 ms
  over the take.
- **Fix polarity**: on by default.
- **Lower the mic that isn't being talked into**: on by default, 10 dB. In VEGAS it writes volume
  envelope points on both mic tracks over the synced range (existing points there are replaced).
  With more than two mic tracks, only the synced ones are lowered.
- **Two people, one lav each**: on by default. It only splits anything if it clearly finds two
  talkers whose voices reach the mics at different delays. With both lavs on one person it
  just applies a single offset.

Settings are kept in `%APPDATA%\BennysVegasTools\SyncMics\settings.txt`.

## How it works

1. Reads each mic straight from its source file at 16 kHz mono (WAV natively, anything else
   through ffmpeg), so it's quick even for long takes (about 15 s for 40 minutes).
2. Coarse search: a few 30 s chunks across the take at 2 kHz, across the whole search range,
   with a robust line through the results.
3. Fine search: about one-second windows across the whole take, GCC-PHAT cross-correlation at
   16 kHz with sub-sample peak interpolation.
4. A robust straight-line fit gives the offset and drift. If the windows split into two groups
   with different delays depending on which mic is louder, that's two talkers: each group gets
   its own offset (same drift), and the event is cut where the talk passes from one person to
   the other, at the quietest 20 ms nearby.

Tested on synthetic two-lav recordings (talkers 40-60 cm apart, 0.03-0.25 bleed, 0-50 ppm
drift, 0-3 s offset, inverted polarity, WAV and ffmpeg reading, 4 to 40 minute takes):
drift was found to 0.01 ppm and the timing error was under 5 microseconds at over 99% of
points. The app's WAV output was checked the same way (per-talker lag under 1.5 µs, polarity restored, talker's mic never lowered, the other lowered ~90% of the time). Not yet tried inside VEGAS or on Windows.

## Known limits

- Where both people talk at once, the bleed can only be lined up for one of them (the louder).
- If one mic is a camera file (.mp4/.mov) and the other a WAV, VEGAS and ffmpeg might not agree
  on where the compressed file's audio starts (encoder delay, ~20-45 ms). If a synced camera mic
  sounds clearly off, tell me.
- Events with volume envelopes, fades and FX keep them; each per-talker piece is a normal event.
