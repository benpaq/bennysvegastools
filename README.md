# Benny's VEGAS Tools

A Windows installer plus a small companion app for my VEGAS Pro editing tools.

- **Installer** (`BennysVegasToolsSetup-x.y.z.exe`): per-user, no admin prompt. Puts VEGAS scripts in
  `Documents\Vegas Script Menu\` (VEGAS shows them under **Tools > Scripting**) and the app plus any tool
  helpers in `%LOCALAPPDATA%\BennysVegasTools\`.
- **Premiere Pro panel**: the same tools for Premiere (**Window > Extensions > Benny's Tools**), installed to
  `%APPDATA%\Adobe\CEP\extensions\`. See [tools/PremiereTools](tools/PremiereTools/README.md).
- **Companion app**: lists the installed tools, checks GitHub for a newer release every time it opens,
  and has a **Check for updates** button. Updating downloads the new installer, runs it silently, and
  reopens the app.

## Repo layout

```
app/                 companion app (C# WinForms, .NET Framework 4.8: built into Windows 10/11)
installer/           Inno Setup script
build/               gen_tools_iss.py (turns tools/*/tool.json into the installer's file list), build-local.ps1
tools/<ToolId>/      one folder per tool, see tools/README.md
.github/workflows/   release.yml: builds and publishes the installer when you push a version tag
```

## Publishing a release

1. Bump things you changed (the tool's `version` in its `tool.json`).
2. Commit and push to `main`.
3. Start the release, either way works:
   - On GitHub: **Actions > Release > Run workflow**, type the version (like `0.1.0`), click **Run workflow**.
   - Or from git: `git tag v0.1.0` then `git push origin v0.1.0`.
4. GitHub Actions builds the installer and creates a Release with `BennysVegasToolsSetup-0.1.0.exe`
   attached (watch it in the repo's **Actions** tab, about 3 to 5 minutes).

Every copy of the app sees the new release the next time it opens. Tags with a dash (`v0.2.0-beta`) are
published as pre-releases, which the app ignores, so you can test an installer before shipping it.

The app finds updates through the public GitHub API, so **the repo must be public** (or at least its
releases must be downloadable without signing in).

## Building on your own PC

Install the .NET 8 SDK, Python 3 and Inno Setup 6, then:

```
.\build\build-local.ps1 -Version 0.1.0 -Repo <you>/<repo>
```

## First install

The installer isn't code-signed, so Windows SmartScreen may say "Windows protected your PC" the first
time. Click **More info > Run anyway**. Updates started from the app don't show that warning.
