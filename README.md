# Benny's VEGAS Tools

A Windows installer plus a small companion app for my VEGAS Pro editing tools.

- **Installer** (`BennysVegasToolsSetup.exe`, also listed on downloads.armeniabot.com): per-user, no admin prompt. Puts VEGAS scripts in
  `Documents\Vegas Script Menu\` (VEGAS shows them under **Tools > Scripting**) and the app plus any tool
  helpers in `%LOCALAPPDATA%\BennysVegasTools\`.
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

Nothing to click: every push to `main` builds the installer and publishes it as the latest
GitHub Release, tagged `build-<number>` (changes to `.md` files only are skipped). Watch it in the
repo's **Actions** tab; it takes about 10 minutes.

Every copy of the app sees the new build the next time it opens, and the download button on
downloads.armeniabot.com always points at the newest `BennysVegasToolsSetup.exe`.
To rebuild without a code change, use **Actions > Release > Run workflow**.

The app finds updates through the public GitHub API, so **the repo must be public** (or at least its
releases must be downloadable without signing in).

## Building on your own PC

Install the .NET 8 SDK, Python 3 and Inno Setup 6, then:

```
.\build\build-local.ps1 -Version 1.0.0 -Repo benpaq/bennysvegastools
```

## First install

The installer isn't code-signed, so Windows SmartScreen may say "Windows protected your PC" the first
time. Click **More info > Run anyway**. Updates started from the app don't show that warning.
