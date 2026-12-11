# Twinlane

Two PCs. One link.

[Download Twinlane](https://github.com/Zeeroz/Twinlane/releases) · [Changelog](CHANGELOG.md) · [Version française](README.md)

Twinlane is an open-source Windows application that streams your gaming PC's screen and audio to OBS Studio on your streaming PC over your local network with **~3 ms latency**, **< 0.2% CPU usage**, and **no capture card**. No account, no NDI Runtime, no DistroAV, and no Sunshine required.

![Twinlane interface](docs/Twinlane-apercu.png)

## Install

Download **Twinlane-…-Setup-x64.exe** from the [official releases](https://github.com/Zeeroz/Twinlane/releases) and run it on both PCs. It installs per-user in `%LocalAppData%\Programs\Twinlane` with no administrator rights required, and bundles the .NET runtime.

The first public release is a **preview** (`0.1.0-preview.1`). Each release includes a SHA-256 checksum (`Twinlane-…-Setup-x64.exe.sha256`). Settings and logs are stored in `%AppData%\Twinlane`. Existing **FenixLink** installations, settings, autostart entries, OBS plugins, and OBS scenes are migrated automatically.

## First stream

1. **On the streaming PC**: open Twinlane, choose **Streaming PC** in the title bar, and click **Install** next to **Twinlane Direct OBS Plugin** (installs `twinlane-obs.dll` into OBS Studio in one click).
2. Restart OBS Studio, add a **Twinlane (Direct GPU)** source (`Sources → + → Twinlane (Direct GPU)`), and leave it on **Automatic**.
3. **On the gaming PC**: open Twinlane (**Gaming PC**), pick your display, output resolution, and frame rate.
4. Click **Go live** (`Ctrl+L`). Allow Twinlane through Windows Firewall (private networks) if prompted.

Both PCs should be on the same local network (Gigabit Ethernet recommended; UDP ports `47810–47812` and `47816`). When OBS is closed, the gaming PC sleeps at **0% GPU / 0% CPU**.

## Bidirectional audio

- **Streaming PC audio in your gaming headset**: keep **Share audio** on in **Streaming PC** and **Stream PC return** on in **Gaming PC**. OBS Studio is automatically excluded so game audio never echoes back.
- **Gaming PC microphone in Discord (streaming PC)**: click **Install** next to **VB-CABLE** in **Components**, then pick **CABLE Output** as your microphone in Discord.
- **Virtual camera for Discord without OBS (`Twinlane Camera`)**: click **Install** next to **Twinlane Camera (Discord)** in **Components**, then pick **Twinlane Camera** in Discord, browsers, or Zoom (automatic LAN discovery, D3D11VA hardware decode, **0% CPU/GPU** when closed).
- **Per-app audio filter (gaming PC)**: in **Settings → Audio devices → Captured apps**, list one or more apps (e.g. `cs2.exe, spotify.exe`) to capture only those apps via WASAPI process-tree loopback (auto-reconnects if the app restarts). Unplugged or blocked audio devices never stop the stream and retry automatically every 2 s.
- **Firewall & diagnostics**: in **Settings → Troubleshooting**, **Firewall** opens UDP ports `47810–47812` and `47816` in one click (Private & Public networks), and **Detailed telemetry** logs CPU, GPU, latency, network, and audio metrics every 5 s.

## CLI remote control (Stream Deck / shortcuts)

```powershell
Twinlane.exe --start    # Go live (or resume audio sharing)
Twinlane.exe --stop     # Stop streaming (or pause sharing)
Twinlane.exe --toggle   # Toggle live / offline
Twinlane.exe --show     # Bring the window to the front
Twinlane.exe --exit     # Quit Twinlane cleanly
```

## Updates

Open **Settings (`Ctrl+,`) → About** and click **Check for updates**. Twinlane verifies the GitHub release SHA-256 checksum before launching the silent installer, and never updates during an active stream.

## Architecture

```text
Gaming PC    : DXGI Desktop Duplication → GPU NV12 (ID3D11VideoProcessor)
                 → Direct GPU encoder (1-pass NVENC + Intra-Refresh, or AMF / QSV)
                 → LAN UDP stream (Annex-B video + 5 ms 48 kHz PCM audio)
Streaming PC : Native C++20 OBS plugin (twinlane-obs.dll)
                 → D3D11VA zero-copy decode (gs_texture_open_shared) → OBS Studio
```

## Building and testing

Requirements: Windows 10/11 x64, [.NET 10 SDK](https://dotnet.microsoft.com/), [Zig 0.17+](https://ziglang.org/) (compiles `twinlane-obs.dll`, `twinlane-nvenc.dll`, and `twinlane-cam.dll`), and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
git clone https://github.com/Zeeroz/Twinlane.git
cd Twinlane

# Standalone exe + native DLLs (no installer)
powershell -ExecutionPolicy Bypass -File build.ps1 -NoInstaller

# Full release build (exe + OBS plugin + installer + SHA-256)
powershell -ExecutionPolicy Bypass -File build.ps1 -Version 0.1.0-preview.1
```

Built-in diagnostics:

```powershell
dist\Twinlane.exe --directtest C:\temp\tl-direct   # GPU encoder benchmark (ms & CPU %)
dist\Twinlane.exe --linktest   C:\temp\tl-link     # Bidirectional audio link & OBS exclusion test
```

## License

Twinlane is released under the [MIT License](LICENSE). See [CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md).
