# Recorder

Instant replay, recording and lossless clip trimming/cropping for Windows 10/11.

**Install:** download the zip from [Releases](../../releases/latest), unzip it anywhere and run `Recorder.exe`. It isn't code-signed, so Windows may warn you: click *More info* → *Run anyway*.

**Use:** Alt+F10 saves a clip, Alt+F9 starts/stops recording. Clips go to `Videos\Recorder\<game>`. Turn off NVIDIA's Instant Replay hotkeys if you use them.

**Build:** `.\get-ffmpeg.ps1`, then `dotnet publish src\Recorder -c Release` (needs the .NET 11 SDK).
