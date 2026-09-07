# Isolated performance comparison

This Windows-only probe compares two actual published player assemblies with the
same host, .NET runtime, mpv executable and synthetic local media. It creates a
separate non-input desktop with `CreateProcess.lpDesktop` and never switches the
user's desktop, sends input, or starts the product updater.

The host creates real WPF windows and the real mpv child, but supplies empty test
settings and detaches the product settings-save handler. The product `App` and
logger are not started. An existing, validated mpv runtime is required. A failed
desktop-isolation check aborts instead of falling back to the user's desktop.

## Build and run

Publish A and B with equivalent release settings and use the same runtime
version for the probe. `PlayerDirectory` is the A assembly reference for building
the probe; the run-time directory argument selects which assembly is loaded.

```powershell
dotnet publish tests/DenoVideoPlayer.PerformanceProbe -c Release -r win-x64 `
  --self-contained true -p:RuntimeFrameworkVersion=8.0.30 `
  -p:PlayerDirectory=C:\absolute\path\to\A -o out/performance-probe

tests/DenoVideoPlayer.PerformanceProbe/run-ab.ps1 `
  -ProbeExe out/performance-probe/DenoVideoPlayer.PerformanceProbe.exe `
  -PlayerA C:\absolute\path\to\A -PlayerB C:\absolute\path\to\B `
  -Fixture C:\absolute\path\to\synthetic-fixtures\sample.mp4 `
  -ResultsDirectory out/ab-results -Pairs 5
```

Use a dedicated synthetic fixture folder, not a user's media library. A large
folder test can contain one valid sample and many empty supported-extension
files; only the selected sample is played. Automatic next playback and audio
output are disabled in the injected test settings. The script refuses to
overwrite existing result files. Runs alternate AB/BA order, with fresh host and
mpv processes; filesystem caches are not forcibly cleared.

## Interpretation

- `openToPlaybackRestartMs`: selected-file request to mpv's playback-restart
  event, not a measurement of photons on the user's monitor.
- `firstWpfRenderMs` / `backendReadyMs`: probe entry to WPF/backend readiness;
  excludes OS/CLR bootstrap, Velopack, real profile loading and updates.
- Private memory and working-set values sum the host and mpv processes. Working
  sets can count shared pages more than once. CPU time is normalized by measured
  wall time; divide milliseconds/second by 10 and logical CPU count for an
  approximate whole-machine CPU percentage.
- Panel/fullscreen figures use synthetic in-app actions and a render-priority
  dispatcher checkpoint after a verified mpv pause. They are not physical input
  latency or a direct measurement of animation completion.
- WPF PNG captures intentionally cannot include the native mpv video surface.
- No cross-player, low-end-PC, battery-life, GPU-utilization or leak guarantee
  can be inferred from this short same-machine comparison.
