# Adding a tool

Each tool is a folder here with a `tool.json`. The installer picks up every folder automatically
(folders starting with `_` are skipped, so `_template` is just an example to copy).

```
tools/
  FaceTrack/
    tool.json
    scripts/FaceTrack.cs        -> Documents\Vegas Script Menu\
    scripts/FaceTrack.png       -> (optional menu icon, same name as the script)
    helper/...                  -> source for anything the script calls
```

## tool.json

```json
{
  "id": "FaceTrack",
  "name": "Face Track 9:16",
  "version": "1.0.0",
  "description": "Moves the 9:16 Pan/Crop window to follow your face.",
  "scripts": ["scripts/*.cs", "scripts/*.png"],
  "helper": "helper/dist/facetrack",
  "build": [
    "python -m pip install -r helper/requirements.txt pyinstaller",
    "python -m PyInstaller --noconfirm --distpath helper/dist --workpath helper/build helper/facetrack.spec"
  ]
}
```

| Field | Required | What it does |
|---|---|---|
| `id` | yes | Must match the folder name. Letters, digits, `_`, `-`. |
| `name`, `version` | yes | Shown in the app's tool list. |
| `description` | no | Shown in the app's tool list. |
| `scripts` | no | Globs (relative to the tool folder). Matching files go to `Documents\Vegas Script Menu\`, where VEGAS lists them under **Tools > Scripting**. Script file names must be unique across all tools. |
| `helper` | no | A folder whose contents go to `%LOCALAPPDATA%\BennysVegasTools\<id>\`. A script finds it with `Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BennysVegasTools", "<id>")`. |
| `files` | no | Anything else: `[{"source": "glob", "dest": "{app}\\FaceTrack\\models"}]`. `dest` uses Inno Setup constants (`{app}` is `%LOCALAPPDATA%\BennysVegasTools`). |
| `build` | no | Shell commands run inside the tool folder on the release build (Windows) before packaging, e.g. PyInstaller for a Python helper. |

Tips
- Keep user settings out of the helper folder (use `%APPDATA%`), so updates never overwrite them.
- Bump the tool's `version` when it changes, then tag a new release (see the main README).
- Check your manifest locally with `python build/gen_tools_iss.py` (it lists the tools it found and stops on mistakes).
