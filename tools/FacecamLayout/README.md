# Facecam Layout (Benny's VEGAS Tools)

Builds the facecam + gameplay layout for the whole project in one click.

| Layout | Frame | What you get |
|---|---|---|
| Corner cam | 16:9 | Gameplay full screen, facecam box in a corner (16:9, 4:3, 1:1 or 9:16 box) |
| Side split | 16:9 | Facecam column on the left or right, gameplay in the rest |
| Vertical stack | 9:16 | Facecam on top or bottom, gameplay in the other part |

Anywhere the facecam track has no clip (or you pick **none: this video has no facecam**),
the gameplay goes full screen automatically. Nothing is split: the switch uses hold keyframes.

## Install

Installed by the Benny's VEGAS Tools installer to `Documents\Vegas Script Menu\Facecam Layout.cs`.
Without the installer, copy that file there yourself. Restart VEGAS; it is under
**Tools > Scripting > Facecam Layout**.

## Use

1. Put the facecam on its own video track **above** the gameplay track(s). Naming the track
   "Cam" or "Facecam" lets the script pick it automatically.
2. Optional: frame your face in the facecam clip's Pan/Crop (any size). The script keeps where
   you framed it and how far you zoomed, and only changes the box's shape to fit the slot.
3. Run **Facecam Layout**, pick the facecam track, the gameplay/angle tracks, the layout and size,
   then **Build layout**. Ctrl+Z undoes the whole thing in one step.
4. Optional: run **Face Track 9x16** on a facecam clip so the crop follows your face. It keeps the
   box size this script set.

Re-running is safe: it rebuilds the layout from scratch each time (handy after you add or move
facecam clips). Settings are remembered in `%APPDATA%\BennysVegasTools\FacecamLayout\settings.ini`.

## What it changes

- Facecam clips: Pan/Crop box shape (every keyframe, around its own centre), Maintain aspect ratio on.
- Facecam track: Track Motion (one keyframe, places the cam in its slot).
- Gameplay clips (split/stack only): Pan/Crop replaced with the slot framing (asks first if a clip
  had zoom/move animation). The corner layout leaves gameplay alone.
- Gameplay tracks (split/stack only): Track Motion, with hold keyframes where the facecam starts/stops.
- Optionally the project frame size (1920x1080 or 1080x1920).
