# Face Track 9x16 (Benny's VEGAS Tools)

Keeps a 9:16 Pan/Crop window on a face in 16:9 footage. The window **holds still**
while the face stays near the middle, and **eases over** only when the face has
clearly left. No jitter, no constant drifting.

## Install (VEGAS Pro 23, Windows)

Installed by the Benny's VEGAS Tools installer:
- helper: `%LOCALAPPDATA%\BennysVegasTools\FaceTrack\facetrack.exe`
- script: `Documents\Vegas Script Menu\Face Track 9x16.cs`

Restart VEGAS. The script is under **Tools > Scripting > Face Track 9x16**.
To build only the helper on your PC: `pwsh tools\FaceTrack\build.ps1` (needs Python 3.10-3.12).

## Use

1. Put your 16:9 clip on the timeline and set your 9:16 crop in Pan/Crop as usual
   (the **first** keyframe's box size is what gets used).
2. Select that one event and run **Face Track 9x16**.
3. Adjust settings if you like, press **Track face**. It replaces the event's other
   Pan/Crop keyframes. Undo (Ctrl+Z) reverts it in one step.

| Setting | Default | What it does |
|---|---|---|
| Deadzone | 50% | Middle part of the window the face can move around in without the crop moving. Bigger = calmer. |
| Wait before moving | 0.3 s | Face must stay outside the deadzone this long. Ignores quick leans and glances. |
| Recenter amount | 100% | 100 = face goes back to the middle; 60 = only part way (more subtle). |
| Shortest / longest move | 0.35 / 1.2 s | Ease duration; small hops are quick, big ones take longer. |
| Face checks per second | 8 | Higher = more precise timing, slower analysis. |

Settings are remembered in `%LOCALAPPDATA%\BennysVegasTools\FaceTrack\settings.ini`.

## How it works

- `helper/facetrack.py` (built into `facetrack.exe`) decodes the clip's used range, detects
  faces with OpenCV's YuNet model (Haar fallback), follows the same person, smooths out
  single-frame misses, then simulates a "lazy camera" and prints keyframes.
- Back-to-back moves in the same direction (someone walking across) are merged into one glide.
- `script/Face Track 9x16.cs` reads the window size from your first Pan/Crop keyframe,
  runs the helper with a progress bar, and writes Smooth (moving) / Hold (resting) keyframes.
  Trimmed events and playback-rate changes are accounted for; velocity envelopes are not.

## Folder layout

```
FaceTrack/
  tool.json                      installer manifest (see tools/README.md)
  build.ps1                      builds facetrack.exe into build/dist/facetrack
  helper/facetrack.py            source of facetrack.exe
  script/Face Track 9x16.cs      VEGAS script
```
