# AudioFlow

**Effortless audio output routing for Windows.**

AudioFlow is a lightweight background controller for people who switch between a wireless headset, desktop speakers, and a TV. It combines manual output hotkeys with automatic headset detection and matching microphone selection in one small Windows application.

- **Automatic:** when your INZONE Buds connect over their 2.4 GHz USB transceiver, AudioFlow selects them. When they disconnect, it returns to the speakers or TV you used last.
- **Manual:** `Page Up` / `Page Down` cycle through active outputs at any time.
- **Microphones follow outputs:** the headset microphone is used with the headset; your desk microphone is used with speakers/TV.
- **One process:** hotkeys, automatic routing, microphone selection, volume policy, and notifications share one worker and one configuration.

AudioFlow is open source under the [MIT License](LICENSE).

## Features

- Automatic output switching based on the real **2.4 GHz wireless link status** of Sony INZONE Buds — not merely whether the USB dongle is plugged in.
- Manual output cycling with `Page Up` / `Page Down` (configurable).
- Automatic microphone switching for all three Windows input roles.
- Remembers the last manually selected non-headset output across restarts.
- Optional volume carrying or per-device volume pinning.
- Clean, non-activating on-screen notification for **2 seconds** after an output change.
- Elevated sign-in task for hotkeys inside administrator-level applications.
- No recording, telemetry, network access, or background cloud service.
- Built with the .NET Framework already included with Windows — no runtime download required.

## Requirements

- Windows 10 or Windows 11 (x64).
- .NET Framework 4.x (included with Windows 10/11).
- For automatic link detection: **Sony INZONE Buds** with their USB transceiver (`VID_054C`, `PID_0EC2`).
- For manual switching and microphone sync: any active Windows playback/capture devices.

> Automatic link detection is intentionally specific to the INZONE Buds USB transceiver. Other headsets can still use manual output cycling and microphone synchronization.

## Quick start

1. Download or clone this repository into a folder of your choice.
2. Build the two executables (see [Building](#building)) or use the binaries from a release.
3. Run **`Setup AudioFlow.cmd`**. It lists your active Windows devices and asks you to choose:
   - the headset output,
   - the fallback output (speakers or TV),
   - the headset microphone,
   - the default microphone.
4. Run **`Start AudioFlow.cmd`**.
5. For automatic elevated startup at sign-in, run **`Install AudioFlow startup.cmd`** once and approve the UAC prompt.

The setup wizard writes a local `settings.json` containing your device IDs. That file is ignored by Git and is never uploaded to GitHub.

### Default keys

| Key | Action |
| --- | --- |
| `Page Down` | Select the next active output device. |
| `Page Up` | Select the previous active output device. |

`Page Up` / `Page Down` are fully intercepted, including with modifier keys. The default configuration does **not** intercept `F10`, `F11`, or `F12`; those remain ordinary function keys.

Keys are configurable in `settings.json`. The only built-in actions are `OutputNext` and `OutputPrev`.

## How automatic routing works

AudioFlow polls the INZONE transceiver's vendor HID control channel approximately once per second with a read-only `ConnectStatus2Ghz` request.

- `link = 1`: earbuds are connected over 2.4 GHz.
- `link = 0`: earbuds are off or out of range.

The USB audio endpoints stay present even when the earbuds are off, so endpoint presence alone is not used as the trigger. No headset settings are written.

When the link changes:

1. **Headset connects:** AudioFlow selects the configured headset output for Console, Multimedia, and Communications.
2. **Headset disconnects:** AudioFlow returns to the last manually selected non-headset output if it is still available, otherwise to the configured fallback output.
3. **Microphone:** AudioFlow selects the configured headset microphone while the headset output is active, otherwise the default microphone. If the headset microphone is unavailable, the default microphone is used as a fallback.

Manual selection is respected while the headset remains connected. Selecting speakers or TV manually also updates the output that will be restored next time the headset disconnects.

### Limitations

- Applications must use the Windows **system default** output/input to follow AudioFlow. Apps pinned to a specific device can override Windows defaults and may need their audio restarted after a change.
- Some games lock their audio device at launch; changing the Windows default may not move their already-open audio stream.
- `Page Up` / `Page Down` use a low-level keyboard hook. Windows UIPI prevents a normal-privilege hook from seeing keys in elevated applications. Use **`Start AudioFlow (as admin).cmd`** or install the elevated startup task if you need hotkeys in those apps.
- Automatic microphone selection writes the Windows default capture roles; it does not change per-app microphone settings or hardware mute state.

## Configuration

`settings.json` lives next to the executables. Run `Setup AudioFlow.cmd` to create it, or copy `settings.example.json` and edit it manually.

| Field | Meaning |
| --- | --- |
| `Mappings` | Key-to-action list. Default: `PageDown → OutputNext`, `PageUp → OutputPrev`. |
| `PassThroughWithModifiers` | Global default for whether modified key presses pass through. |
| `OutputCycle` | Optional ordered list of output-name fragments. Empty means all active outputs in Windows order. |
| `ShowDeviceToast` | Show the 2-second output notification. |
| `CarryVolumeAcrossDevices` | Carry current volume/mute to the newly selected output. Default `false` (each device keeps its own level). |
| `DeviceVolume` | Optional per-output volume pins, matched by name fragment. |
| `AutoSwitchOutput` | Enable automatic headset output routing. |
| `AutoSwitchMicrophone` | Enable automatic microphone routing. |
| `HeadsetOutputId` / `HeadsetOutputNameContains` | Headset playback endpoint. Exact ID is preferred; name fragment is a fallback. |
| `FallbackOutputId` / `FallbackOutputNameContains` | Output used when the headset disconnects and no previous external output is available. |
| `DefaultMicrophoneId` / `DefaultMicrophoneNameContains` | Microphone used for speakers/TV. |
| `HeadsetMicrophoneId` / `HeadsetMicrophoneNameContains` | Microphone used with the headset. |

Restart AudioFlow after editing `settings.json`.

`preferences.json`, `status.json`, and `activity.log` are local runtime files. They are created automatically and ignored by Git.

## Commands

Use `AudioFlow.CommandLine.exe` for status and control:

```powershell
$af = ".\AudioFlow.CommandLine.exe"

& $af /setup      # Interactive first-time device setup
& $af /devices    # List active outputs and inputs with endpoint IDs
& $af /status     # Running state, mappings, current output/input, INZONE link, CPU usage
& $af /toggle     # Pause/resume the output hotkeys; automatic routing stays enabled
& $af /stop       # Stop hotkeys and all automatic audio routing
& $af /probe 10   # Observe key codes for 10 seconds without swallowing keys
& $af /selftest   # Stop AudioFlow first; tests mapped/unmapped keys and restores audio state
```

Start again with `Start AudioFlow.cmd` or:

```powershell
schtasks /Run /TN "AudioFlow"
```

## Building

The project uses the C# compiler included with .NET Framework 4.x and requires no NuGet packages or SDK.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

This produces:

- `AudioFlow.exe` — background controller with no console window.
- `AudioFlow.CommandLine.exe` — console host for setup, status, control, and self-test.

The build treats warnings as errors. Binaries are not committed to the repository.

## Project layout

```text
AudioFlow/
├─ src/
│  ├─ AudioFlow.cs          # hotkey engine, routing controller, CLI, setup, self-test
│  ├─ AudioOutput.cs        # Windows Core Audio interop, volume, toast notification
│  └─ InzoneHid.cs          # read-only INZONE 2.4 GHz link-status query
├─ build.ps1                # warning-free .NET Framework build
├─ settings.example.json    # generic configuration template
├─ Setup AudioFlow.cmd      # first-run device wizard
├─ Start AudioFlow.cmd      # start normally
├─ Start AudioFlow (as admin).cmd
├─ Stop AudioFlow.cmd
├─ Install AudioFlow startup.cmd / Remove AudioFlow startup.cmd
├─ startup.ps1              # scheduled-task implementation
├─ LICENSE                  # MIT
└─ README.md
```

## Privacy and safety

- AudioFlow does not record audio, connect to the internet, or send telemetry.
- It changes only Windows default audio endpoints, optional volume levels when configured, and its own local settings/runtime files.
- The INZONE query is read-only. AudioFlow does not modify headset firmware, equalizer, ANC, or other device settings.
- `settings.json`, `preferences.json`, `status.json`, `activity.log`, and `verification.json` are local-only and excluded from Git.

## Credits and references

- The INZONE 2.4 GHz link-status packet format is based on the publicly documented [OpenInzone protocol notes](https://github.com/penguinwokrs/openinzone/blob/main/docs/PROTOCOL.md). No OpenInzone code is included; `InzoneHid.cs` is an independent C# implementation of the documented read-only query.
- INZONE and Sony are trademarks of their respective owners. AudioFlow is an independent project and is not affiliated with or endorsed by Sony.

## Contributing

Issues and pull requests are welcome. Please keep changes focused, preserve the warning-free build, and avoid committing personal device IDs, logs, or binaries. See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

MIT — see [LICENSE](LICENSE).
