# Builds facetrack.exe (PyInstaller, one folder) into build\dist\facetrack.
# Run by the release workflow via tool.json "build"; also works on your PC with Python 3.10-3.12 on PATH.
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
New-Item -ItemType Directory -Force build | Out-Null

python -m pip install -q "opencv-python-headless==4.10.0.84" "numpy<2.3"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# PyInstaller's prebuilt launcher is shared by countless exes and often gets flagged by Windows Defender.
# Compile our own launcher from the PyInstaller source (needs the MSVC build tools, which windows-latest has).
$pyiVersion = "6.11.1"
$pyiSrc = "build\pyinstaller-src"
if (Test-Path $pyiSrc) { Remove-Item -Recurse -Force $pyiSrc }
python -m pip download --no-binary :all: --no-deps "pyinstaller==$pyiVersion" -d $pyiSrc
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
tar -xzf (Get-ChildItem "$pyiSrc\pyinstaller-*.tar.gz").FullName -C $pyiSrc
$pyiDir = (Get-ChildItem -Directory "$pyiSrc\pyinstaller-*").FullName
Push-Location "$pyiDir\bootloader"
Write-Host "Compiling PyInstaller bootloader from source (waf)..."
python ./waf all --target-arch=64bit
$waf = $LASTEXITCODE
Pop-Location
if ($waf -ne 0) { throw "PyInstaller bootloader compile failed" }
python -m pip install -q $pyiDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$model = "build\face_detection_yunet_2023mar.onnx"
if (-not (Test-Path $model)) {
  try {
    Invoke-WebRequest -UseBasicParsing -OutFile $model `
      -Uri "https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx"
  } catch { Write-Warning "YuNet model download failed; helper will use the Haar fallback." }
}
$addModel = @()
if ((Test-Path $model) -and (Get-Item $model).Length -gt 100000) { $addModel = @("--add-data", "$((Resolve-Path $model).Path);.") }

python -m PyInstaller --noconfirm --clean --onedir --console --name facetrack `
  --collect-data cv2 @addModel `
  --distpath build\dist --workpath build\work --specpath build `
  helper\facetrack.py
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
