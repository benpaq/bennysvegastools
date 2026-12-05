# Benny's Tools for Premiere Pro

Premiere Pro versions of the VEGAS tools, in one panel: **Window > Extensions > Benny's Tools**.

| Tab | VEGAS original | What it does in Premiere |
|---|---|---|
| Face Track | Face Track 9x16 | Keyframes the framing of one selected clip so it follows your face, holding still until you clearly move. |
| Layout | Facecam Layout | Builds the corner / side split / vertical stack layout; gameplay goes full screen wherever there is no facecam. |
| Auto Switch | Auto Switch Multicam 1.2 | Cuts stacked camera tracks to whoever is talking (mic balancing, click guard, pre-roll), split screen when people talk over each other. |
| Captions | Auto Captions 1.1 | Offline Whisper transcription, same line breaking and timing, onto a caption track or your own .mogrt style. |

## Install

The Benny's VEGAS Tools installer puts the panel in
`%APPDATA%\Adobe\CEP\extensions\com.benpaq.bennystools\` and sets `PlayerDebugMode=1` under
`HKCU\Software\Adobe\CSXS.9` to `CSXS.14` (needed for panels that aren't sold through Adobe Exchange).
Restart Premiere, then open **Window > Extensions > Benny's Tools**.

It reuses the other tools' helpers, so keep those installed too:
- `%LOCALAPPDATA%\BennysVegasTools\FaceTrack\facetrack.exe` (Face Track)
- `%LOCALAPPDATA%\BennysVegasTools\AutoSwitchMulticam\ffmpeg.exe` (Auto Switch and Captions read audio with it)
- Python 3 + faster-whisper for Captions (the panel offers to install faster-whisper the first time).

Settings are remembered in `%APPDATA%\BennysVegasTools\Premiere\`.

## Using each tab

**Face Track.** Set up your 9:16 framing first: either a vertical sequence with the 16:9 clip scaled up
(Motion > Scale) and moved to your face, or a Crop box plus Motion (what the Layout tab makes). Select that
one clip and press **Track face**. The framing size stays; Position (and the Crop box, if there is one) get
keyframes. Hold keyframes while still, Bezier while moving.

**Layout.** Put the facecam on its own track above the gameplay (higher V number). Pick the facecam track,
tick the gameplay tracks, choose the layout and press **Build layout**. Each clip gets a Crop effect plus
Motion (Premiere has no track motion), with hold keyframes where the facecam starts or stops. Re-run any time.
Run Face Track on facecam clips **after** Layout; re-running Layout resets their framing.

**Auto Switch.** Put each synced camera on its own video track (V1, V2, ...) and each person's mic on its own
audio track. In the table, pick the mic for each camera track, then **Switch cameras**. The camera tracks are
cut at every switch and the clips that shouldn't show are **disabled** (not deleted), so you can fix any cut
by re-enabling a clip (Shift+E). Split screen clips get Crop + Motion to sit side by side (stacked in a
vertical sequence, 2x2 for four people). Presets work like the VEGAS version (Save as / Delete).

**Captions.** Pick the audio (one track, or every unmuted track mixed), language, model and device, as in
VEGAS. Choose where captions go:
- *A Premiere caption track*: style it once in Essential Graphics (Track Style) and every caption follows.
- *Motion Graphics template clips*: style one text graphic, right-click it > **Export As Motion Graphics
  Template**, pick that `.mogrt`. Each caption becomes a copy with its own text (the closest match to VEGAS's
  "copy the style of the selected event").
The `.srt` and the `_words.tsv` transcript are saved in the folder you pick (default `Documents\Benny's
Captions`). Point **Existing _words.tsv** at a transcript to rebuild captions instantly.

## Differences from the VEGAS versions

- **Multicam**: Premiere's API can't switch angles inside a multicam source sequence, so Auto Switch works
  on stacked camera tracks (cut + disable) instead of a multicam clip. There is no separate "multicam
  audio" track to switch: every mic keeps playing.
- **Split screen** framing is put on the camera clips themselves (VEGAS put copies on "Split screen N" tracks).
- **Undo**: Premiere records each change separately, so there is no single "undo the whole tool" step.
  Save (or duplicate the sequence) before a big Auto Switch or Layout run.
- **Captions styling**: no Titles & Text presets in Premiere; use a caption Track Style or a .mogrt.
- **Mic channels**: VEGAS's per-event "left only / right only" channel setting isn't readable in Premiere,
  so each mic clip is analysed as a mono mix of its channels.
- **Layout**: works per clip (Crop + Motion) because Premiere has no track motion.

## How it's built

- CEP panel (HTML/JS with Node.js) + ExtendScript (`jsx/host.jsx`). Adobe's newer UXP API can't run helper
  programs (no process launching) or make caption tracks yet, both of which these tools need. CEP still
  works in Premiere 2026; Adobe plans to turn CEP off by default in December 2028, so a UXP port can follow
  once UXP covers these.
- `js/core/*.js` are line-for-line ports of the VEGAS logic (caption builder, switch decisions, mic
  balancing, overlap detection, layout geometry). No Premiere APIs, so they're tested in plain Node.
- `js/node/media.js` runs ffmpeg / Python / facetrack.exe and reads audio.

## Tests

```
node tools/PremiereTools/tests/test_core.js        # logic: captions fuzz, switching, framing
npm i jsdom@24 && node tools/PremiereTools/tests/panel_sim.js   # whole panel against a mock Premiere + real ffmpeg
```
The simulation runs the real panel and host.jsx against a fake Premiere object model. It catches wiring
bugs but can't prove Premiere behaves like the mock; see "Not yet checked in Premiere" below.

## Not yet checked in Premiere

Written against Adobe's documented ExtendScript API, not yet run inside Premiere. The spots most likely
to need a tweak:
- Keyframe times: `host.jsx keyTime()` assumes clip keyframes use the source-media clock (same as `inPoint`).
- Motion Position is read/written normalized (0-1) and the Anchor Point is assumed to be the default (centre).
- QE calls (undocumented): adding the Crop effect (`getVideoEffectByName("Crop")`, English name), razor, adding a track.
- Setting text inside a .mogrt (`textEditValue` JSON for Premiere-made templates, plain text for After Effects ones).
- `Sequence.setSettings` for the frame size.
