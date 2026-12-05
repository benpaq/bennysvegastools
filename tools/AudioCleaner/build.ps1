# Builds the VST3 plugin + command-line tool into build\dist (installed to %LOCALAPPDATA%\BennysVegasTools\AudioCleaner).
# Run by the release workflow via tool.json "build". Needs Rust (rustup), which GitHub's windows-latest image has.
$ErrorActionPreference = "Stop"
Set-Location "$PSScriptRoot\src"

cargo xtask bundle bclean_plugin --release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
cargo build --release -p bclean_cli
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$dist = "$PSScriptRoot\build\dist"
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Force "$dist\VST3" | Out-Null
Copy-Item -Recurse "target\bundled\Bennys Audio Cleaner.vst3" "$dist\VST3\"
Copy-Item "target\release\bclean_cli.exe" "$dist\bclean_cli.exe"
Copy-Item "$PSScriptRoot\README.md" "$dist\README.md"
