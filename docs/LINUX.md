# WPods on Linux

The Linux build uses BlueZ for the existing Bluetooth connection and a native L2CAP packet socket for AirPods controls. Its dashboard opens in your default browser. It runs as your user: no Windows service, WebView2, Wine, usbip-win2, driver replacement or root access is needed.

This is experimental Linux support. Automated checks cover the native packet transport and simulated AirPods sessions; **it has not yet been validated with physical AirPods**. The Windows installer and Windows feature descriptions in the main README apply to Windows.

## Requirements

- A Linux desktop supported by .NET 10, with a Bluetooth adapter and BlueZ running.
- `busctl` with JSON support (systemd 243 or newer) and `xdg-open` (xdg-utils).
- A browser. The dashboard follows its light/dark preference and works on X11 and Wayland.
- AirPods paired using the desktop's Bluetooth settings. WPods lists paired devices advertising AAP, known Apple AirPods product IDs, or a name containing AirPods. Renaming a known model is supported.
- Your usual Linux Bluetooth audio setup (PipeWire or PulseAudio) for playback and the standard hands-free microphone.

The packaged app includes .NET and ASP.NET Core; the SDK is needed only to build it. Their licenses and notices are retained under `notices/` in the archive. Linux x64 and ARM64 build targets are provided.

On Debian/Ubuntu, the core tools can be installed with `sudo apt install bluez systemd xdg-utils`. The optional ear pause feature additionally needs `playerctl` and `pactl` (`sudo apt install playerctl pulseaudio-utils`). The HQ mic needs `ffmpeg` and `pactl` (`sudo apt install ffmpeg pulseaudio-utils`); without them WPods logs a mic error and everything else keeps working. With PipeWire, its PulseAudio compatibility server must be running for `pactl` to work. Use your distribution's Bluetooth settings to turn Bluetooth on and pair the AirPods before opening WPods.

## Build and install

Install the .NET SDK specified in `global.json` (a newer patch in that SDK feature band also works), then from the repository root:

```sh
./build-linux.sh              # native architecture
# or ./build-linux.sh linux-arm64
```

This creates `dist/WPods-<version>-linux-x64.tar.gz` or `dist/WPods-<version>-linux-arm64.tar.gz`. The version comes from `build.ps1`, as on Windows. Extract the archive, then run its installer **without sudo**:

```sh
mkdir wpods-package
tar -xzf dist/WPods-<version>-linux-x64.tar.gz -C wpods-package
cd wpods-package
./install.sh
# Optional: ./install.sh --autostart
```

Open **WPods** from your applications menu. Choose your paired AirPods and press **Connect**. Already connected AirPods are attached automatically. With several pairs, Connect selects the pair to control. Disconnect also disconnects the selected pair from BlueZ; reconnecting it in Bluetooth settings enables automatic attachment again.

Before updating, quit WPods using the dashboard's **Quit WPods** button, install the new archive and reopen it. Running the installer again preserves your preferences and existing autostart choice. Use `./install.sh --no-autostart` to remove autostart. Closing a browser tab leaves WPods running; launching WPods again reopens the running dashboard. The terminal equivalent is `<install-dir>/WPods.Linux`; `--no-browser` starts it without opening a tab.

For development without packaging:

```sh
dotnet run --project src/WPods.Linux/WPods.Linux.csproj -c Release
```

## Features

The Linux build shares the Windows app's AAP packet builder/parser, device state and model table. Controls appear only for the connected model's known or reported capabilities.

| Feature | Linux behavior |
| --- | --- |
| Connect, disconnect, switching pairs | BlueZ Device1 API; automatic reattachment after channel/link loss |
| Battery and charging | Left, right, case; single battery for AirPods Max |
| Ear/head state | Live AAP reports |
| Ear detection | Per-host preference, reapplied on connection; optional MPRIS pause/resume |
| Noise control | Off, Transparency, Noise Cancellation, Adaptive where supported |
| Controls | Stem cycle, microphone side, press speed, hold duration, tone volume, one-bud ANC, Allow Off |
| Conversation awareness, Personalized Volume | AirPods controls; Linux host media ducking is not implemented |
| Hearing Aid / Media Assist | Shown only after enrollment/record reports; preserves the reported hearing curves; configure hearing settings on an Apple device first |
| Heart rate | AirPods Pro 3 stream and BPM; not for medical use |
| Audio and hands-free microphone | Provided by the Linux audio stack; hands-free may reduce playback quality |
| Studio-quality mic (AirPods 4, 4 ANC, 5, Pro 2, Pro 3, Max 2) | Source **"<AirPods name> HQ Mic"** (`wpods_mic`): AAP 0x58 AAC-ELD stream decoded by `ffmpeg`, so playback stays A2DP stereo. Streams only while an app records from it; +12 dB make-up gain |
| HD voice takeover and mic processing (noise models, voice enhancement) | Not implemented in the Linux build |
| Mixer, low latency keep-alive, global hotkeys, tray icon, nearby popup | Not implemented in the Linux build |
| Languages | Linux dashboard is currently English |
| Updates | Install a newly built/extracted archive manually |

Some hearing features also require Apple-compatible host Device ID advertising, as described in [LibrePods' Linux hearing-aid notes](https://github.com/librepods-org/librepods/blob/main/linux/README.md#hearing-aid). This host does not change BlueZ's Device ID configuration. Availability depends on what the AirPods report for the existing host configuration and firmware.

Optional ear pause is off by default. It requires the AirPods to be the default PulseAudio/PipeWire output. It never acts on the initial report, pauses only playing MPRIS players, and resumes only players WPods paused, within 15 seconds, if no other player is playing. Changing pair, disabling the feature, or changing default output discards the pending resume. Players without MPRIS support cannot be controlled.

## Local data and access

- Installation: `$XDG_DATA_HOME/wpods` (default `~/.local/share/wpods`).
- Preferences: `$XDG_CONFIG_HOME/wpods/settings.json` (default `~/.config/wpods/settings.json`).
- Autostart, if enabled: `$XDG_CONFIG_HOME/autostart/wpods.desktop`.
- Logs: the shared logger uses .NET's local application data directory, normally `~/.local/share/WPods/logs` on Linux. They may contain Bluetooth diagnostics; no pairing keys or audio are logged by this host.

The server listens on a random `127.0.0.1` port and rejects other Host/Origin values. API requests require a random per-run bearer token, passed to the browser in a URL fragment and saved in its session storage. The instance descriptor is private to your user (directory 0700, file 0600); it is removed on normal exit. Do not share it or the dashboard URL. The app does not load remote scripts or listen on other network interfaces. No BlueZ keys are read or stored.

To uninstall, quit WPods, run the extracted archive's `./install.sh --uninstall`, then delete the extracted archive directory. Preferences and logs are retained; remove the directories above separately if wanted.

## Troubleshooting

- **No adapter / Bluetooth off:** enable Bluetooth in desktop settings; check `systemctl status bluetooth` and any airplane-mode switch.
- **No AirPods listed:** pair them first. For an unfamiliar renamed model, keep AirPods in its Bluetooth name until AAP/Device ID services are discovered.
- **Cannot open AAP / connection timeout:** open the case or wear the AirPods, connect in Bluetooth settings, stop another app using AAP, then retry Connect. Apple-device automatic switching can take the link away. Reconnecting may be needed after suspend. Report the model, distribution, BlueZ version and full error.
- **Permission denied:** use a normal logged-in desktop session with access to BlueZ's system D-Bus API. Do not run WPods as root or grant capabilities to the .NET host. System Bluetooth policy can restrict Device1.Connect or custom L2CAP sockets; consult your distribution's Bluetooth policy.
- **Expired dashboard session:** launch WPods again from the menu. A previous browser tab cannot reuse its token after a restart.
- **No HQ Mic source / silent HQ Mic:** install `ffmpeg` and `pactl`, then reconnect. Pick "<AirPods name> HQ Mic" as the app's input, not the Hands-Free headset mic, and keep the card on an A2DP profile. If you previously set `bluetooth.autoswitch-to-headset-profile = false` in WirePlumber to avoid mono audio, keep it: the HQ Mic does not need Hands-Free.
- **No automatic pause:** install `playerctl` and `pactl`, enable the checkbox, select AirPods as default output and use an MPRIS-compatible player. WPods deliberately does not pause audio on a different output.

## Automated checks and hardware validation

The dependency-free test runner exercises BlueZ discovery (including renamed devices and adapter choice), real Linux `SOCK_SEQPACKET` sockets, AAP initialization and settings validation, channel cancellation/loss, controller disconnect/reconnect/switching, MPRIS restrictions, and the running HTTP server's authentication, origin/host checks and shutdown. It does not contact or connect physical AirPods.

```sh
dotnet build WPods.Linux.slnx -c Release
dotnet run --project tests/WPods.Linux.Tests/WPods.Linux.Tests.csproj -c Release -- \
  src/WPods.Linux/bin/Release/net10.0/linux-x64/WPods.Linux.dll
```

On ARM64, pass `--runtime linux-arm64` to both commands and use the `linux-arm64` output path. CI runs this on both architectures and packages both builds.

Before treating the Linux host as stable, validate on physical AirPods: pairing, connect/disconnect, each battery and charging state, noise controls and stem cycle, ear transitions with/without MPRIS, suspend/resume, another-device takeover, and any available hearing/heart-rate functions. Record the AirPods model/firmware, distro, kernel, BlueZ and PipeWire/PulseAudio versions with the results.
