# Measuring the D3D9 and D3D11 viewers

Use a Windows x64 machine running its local desktop, the .NET 8 SDK, the Visual C++ x64 tools, Python 3.10 or newer, and the PresentMon 2.6 CLI. The recorded setup uses a 2560 × 1440 display at 240 Hz and 100% scaling. Use the configured display refresh rate for the interval thresholds.

From the checkout root, build both renderers into a fresh diagnostic copy. Preparation extracts the recorded production baseline from Git commit `6a3e1b6cd7d1c45cd911bd54bd65351c22e1e4d7` and applies the historical prototype and measurement code in this folder. The local checkout must contain that commit.

```powershell
$copy = Join-Path $env:TEMP 'millbeam-renderer-comparison'
python tools/renderer-comparison/measure-prepare.py $copy --with-d3d11
$exe = Join-Path $copy 'GenmitsuControl.Desktop/bin/Release/net8.0-windows/MillBeam.exe'
```

Use the existing local CaptureStamp executable or build the bundled helper in an x64 Native Tools Command Prompt. The helper copies a 192 × 4 pixel rectangle and writes decoded camera IDs, render IDs, checksums and desktop-update QPC timestamps.

```bat
cl /nologo /O2 /EHsc /std:c++17 tools\renderer-comparison\measure_capture.cpp /Fe:CaptureStamp.exe /link d3d11.lib dxgi.lib user32.lib
```

Run one local G-code file through both backends, sequentially, using the same diagnostic executable. Supply local observer paths. The output directory can exist, but its requested arm subdirectories must be new. Make the benchmark viewport available to the foreground for the duration.

```powershell
python tools/renderer-comparison/measure.py --exe $exe --fixture tools/renderer-comparison/asymmetric-check.nc --output "$env:TEMP/MillBeam-asymmetric-AB" --arm both --seconds 15 --refresh-hz 240 --capture .\CaptureStamp.exe --presentmon C:\Tools\PresentMon.exe
```

Each arm starts a fresh disconnected, maximized MainWindow. It imports the original file normally, verifies the selected backend, fits the same ISO view and enables rapids. It saves one PNG of the foreground viewport after checking its bounds for occlusion. The PNG includes the assembled view. The timing observer saves only decoded stamp values. The driver can bring the test window forward and briefly raise it above other windows during the still capture. Camera input is process-local and does not move or capture the system pointer. The two environment switches are scoped to each child process.

Each phase feeds the same nominal 240 Hz trajectory through the normal orbit, pan and wheel methods. If the UI dispatcher misses input slots, the next dispatch applies those slots in order. The CSV records the before and after QPC of the dispatch, the final camera and the most recent published view and cut count. The comparison measures projection differences in pixels at all eight corners of the job bounds for shared trajectory slots.

The results are under `d3d9` and `d3d11`. Each includes `settled-iso.png`, its decoded stamp, immutable file and binary hashes, input/output traces, process CPU time, memory snapshots and interval summaries. `average_cpu_cores` is the phase’s process CPU seconds divided by elapsed seconds. Software event-to-desktop age brackets the command API call for camera IDs observed in the displayed stamp. It excludes hardware mouse latency and panel response. PresentMon sometimes returns zero rows on this host. Preserve its log and separate the ETW result from the desktop camera-stamp measurements.

`paired-checks.json` records camera, file, binary and viewport agreement. It also reports how frequently both backends chose the same number of cuts on matched published slots. `paired-phases.csv` contains side-by-side displayed cadence and CPU results. To alternate run order, invoke `--arm d3d11` followed by `--arm d3d9` with the same output root. Use a fresh directory for each new pair.
