# Contributing to AudioFlow

Thanks for considering a contribution.

## Development setup

- Windows 10/11 x64 with .NET Framework 4.x.
- No SDK or package restore is required; `build.ps1` uses the built-in C# compiler.
- Build with:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

The build must complete with zero errors and zero warnings.

## Guidelines

- Keep the application focused on audio output/microphone routing and output hotkeys.
- Preserve the single-worker design so manual and automatic audio changes cannot race.
- Do not commit generated binaries, logs, `settings.json`, `preferences.json`, `status.json`, or `verification.json`.
- Do not add personal device IDs or machine-specific paths to source or documentation.
- Automatic link detection is intentionally limited to the documented INZONE Buds USB transceiver unless another device's protocol is verified.
- If you change behavior, update the README and test with `/selftest` plus a real headset power cycle where possible.

## Reporting issues

Please include:

- Windows version and AudioFlow version.
- The output of `AudioFlow.CommandLine.exe /devices` (device names are fine; avoid sharing unrelated personal information).
- Relevant lines from `activity.log` with any personal paths removed.
- Whether the app was running normally or elevated.
