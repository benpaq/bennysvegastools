# Fetches an LGPL ffmpeg.exe into build\dist so the switcher can read camera audio
# (.mp4/.mov/.m4a/...) directly instead of rendering it. WAV files never need it.
# Run by the release workflow via tool.json "build".
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$dist = "build\dist"
New-Item -ItemType Directory -Force $dist | Out-Null
if (Test-Path "$dist\ffmpeg.exe") { exit 0 }

$zip = "build\ffmpeg.zip"
Invoke-WebRequest -UseBasicParsing -OutFile $zip `
  -Uri "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-lgpl.zip"
$tmp = "build\ffmpeg-unzip"
if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
Expand-Archive -Path $zip -DestinationPath $tmp
$exe = Get-ChildItem -Recurse -Path $tmp -Filter ffmpeg.exe | Select-Object -First 1
if (-not $exe) { throw "ffmpeg.exe not found in the downloaded archive" }
Copy-Item $exe.FullName "$dist\ffmpeg.exe"
$lic = Get-ChildItem -Recurse -Path $tmp -Filter "LICENSE*" | Select-Object -First 1
if ($lic) { Copy-Item $lic.FullName "$dist\FFMPEG-LICENSE.txt" }
Set-Content -Path "$dist\FFMPEG-README.txt" -Value "ffmpeg.exe (LGPL build from https://github.com/BtbN/FFmpeg-Builds) is used by Auto Switch Multicam to read mic audio. Source: https://ffmpeg.org"
Remove-Item -Recurse -Force $tmp, $zip
