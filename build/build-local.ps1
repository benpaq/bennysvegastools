# Build the installer on your own Windows PC (same steps as the GitHub release workflow).
# Needs: .NET 8 SDK, Python 3, Inno Setup 6.   Usage:  .\build\build-local.ps1 -Version 0.1.0 -Repo benpaq/benny-vegas-tools
param(
  [string]$Version = "0.0.0",
  [string]$Repo = "OWNER/REPO"
)
$ErrorActionPreference = "Stop"
Set-Location (Split-Path $PSScriptRoot -Parent)

python build/gen_tools_iss.py --build
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

dotnet build app/BennysVegasTools.csproj -c Release "-p:Version=$Version" "-p:UpdateRepo=$Repo" "-p:IncludeSourceRevisionInInformationalVersion=false"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" "/DAppVersion=$Version" installer\BennysVegasTools.iss
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Done: dist\BennysVegasToolsSetup-$Version.exe"
