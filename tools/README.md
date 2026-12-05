# Adding a tool

Each tool is a folder here with a `tool.json`. The installer picks up every folder automatically
(folders starting with `_` are skipped, so `_template` is just an example to copy).

```
tools/
  FaceTrack/
    tool.json
    script/Face Track 9x16.cs   -> Documents\Vegas Script Menu\
    helper/facetrack.py         -> built by build.ps1 into build/dist/facetrack
    build/dist/facetrack/*      -> %LOCALAPPDATA%\BennysVegasTools\FaceTrack\
```

## tool.json

Real example: [FaceTrack/tool.json](FaceTrack/tool.json)

```json
{
  "id": "FaceTrack",
  "name": "Face Track 9x16",
  "version": "1.0.0",
  "description": "Moves your 9:16 Pan/Crop window to follow your face.",
  "scripts": ["script/*.cs"],
  "helper": "build/dist/facetrack",
  "build": ["pwsh -NoProfile -ExecutionPolicy Bypass -File build.ps1"]
}
```


| Field | Required | What it does |
|---|---|---|
| `id` | yes | Must match the folder name. Letters, digits, `_`, `-`. |
| `name`, `version` | yes | Shown in the app's tool list. |
| `description` | no | Shown in the app's tool list. |
| `scripts` | no | Globs (relative to the tool folder). Matching files go to `Documents\Vegas Script Menu\`, where VEGAS lists them under **Tools > Scripting**. Script file names must be unique across all tools. |
| `helper` | no | A folder whose contents go to `%LOCALAPPDATA%\BennysVegasTools\<id>\`. A script finds it with `Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BennysVegasTools", "<id>")`. |
| `vst3` | no | A subfolder of the installed tool folder (e.g. `"VST3"`) holding `.vst3` bundles. They're copied to `C:\Program Files\Common Files\VST3`, the only VST3 folder Adobe apps scan. That needs admin: the installer offers it as a checkbox, and the app shows an "Install plug-in" banner whenever the system copy is missing or out of date. |
| `files` | no | Anything else: `[{"source": "glob", "dest": "{app}\\FaceTrack\\models"}]`. `dest` uses Inno Setup constants (`{app}` is `%LOCALAPPDATA%\BennysVegasTools`). |
| `build` | no | Shell commands run inside the tool folder on the release build (Windows) before packaging, e.g. PyInstaller for a Python helper. |

Tips
- Keep user settings out of the helper folder (use `%APPDATA%`), so updates never overwrite them.
- Bump the tool's `version` when it changes. Pushing to `main` publishes a new build automatically.
- Check your manifest locally with `python build/gen_tools_iss.py` (it lists the tools it found and stops on mistakes).
