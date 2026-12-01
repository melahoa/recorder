# Downloads the FFmpeg 8.1 shared libraries (LGPL build) the app needs into third_party\ffmpeg.
$ErrorActionPreference = 'Stop'
$url = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.1-latest-win64-lgpl-shared-8.1.zip'
$root = $PSScriptRoot
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("ffmpeg-" + [guid]::NewGuid())
New-Item -ItemType Directory $tmp | Out-Null
try {
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest $url -OutFile "$tmp\ffmpeg.zip"
    Expand-Archive "$tmp\ffmpeg.zip" -DestinationPath $tmp
    $src = (Get-ChildItem $tmp -Directory | Select-Object -First 1).FullName
    $dst = Join-Path $root 'third_party\ffmpeg'
    New-Item -ItemType Directory -Force $dst | Out-Null
    Copy-Item "$src\bin\*.dll" $dst
    Copy-Item "$src\LICENSE.txt" $dst
    "FFmpeg libraries copied to $dst"
}
finally { Remove-Item $tmp -Recurse -Force }
