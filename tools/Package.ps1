# Builds the release zip: release\CameraPopup-<version>.zip
# It holds the stand-alone program (no .NET needed), its ui folder, Setup.cmd, Uninstall.cmd, README.md and LICENSE.
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
[xml]$proj = Get-Content "$root\src\CameraPopup\CameraPopup.csproj"
$version = ($proj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
$stage = "$root\release\CameraPopup"
Remove-Item "$root\release" -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish "$root\src\CameraPopup" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o $stage -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
foreach ($f in "Setup.cmd", "Uninstall.cmd", "README.md", "LICENSE") { Copy-Item "$root\$f" $stage }
$zip = "$root\release\CameraPopup-$version.zip"
Compress-Archive -Path "$stage\*" -DestinationPath $zip
Get-ChildItem $stage -Recurse -File | ForEach-Object { "{0,12:N0}  {1}" -f $_.Length, $_.FullName.Substring($stage.Length + 1) }
"{0}  {1:N1} MB" -f $zip, ((Get-Item $zip).Length / 1MB)
