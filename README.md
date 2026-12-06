# FenixLink

**English** · [Français](README.fr.md)

FenixLink sends a gaming PC's screen and audio to a streaming PC over the local network, as an NDI source. The streaming PC picks the source up in OBS and handles encoding and broadcasting. No capture card needed.

Free, no account. Interface in English and French.

## Installation

Download `FenixLink-Setup.exe` from the [latest release](https://github.com/Zeeroz/FenixLink/releases/latest) and run it. It installs for the current user, without administrator rights (`%LocalAppData%\Programs\FenixLink`), with a Start menu shortcut. Uninstall from Settings > Apps; settings stay in `%AppData%\FenixLink`.

Gaming PC:

1. Install the NDI 6 Runtime: https://ndi.video/tools/
2. Install and open FenixLink, pick the display, click "Go live".
3. Allow FenixLink through Windows Firewall (private networks) if Windows asks.

Streaming PC:

1. Install OBS, the NDI 6 Runtime and the DistroAV plugin: https://github.com/DistroAV/DistroAV/releases
2. In OBS, add an NDI source and pick `PC-NAME (FenixLink)`.

Both PCs must be on the same network. Gigabit Ethernet is recommended.

## Language

FenixLink uses the language picked in the installer, otherwise Windows' language (French if Windows is in French, English otherwise). To change it: "More settings" > "Language". FenixLink restarts right away (or at next launch if it is live). Logs stay in French.

## Streaming PC audio in the headset

To hear Discord, Spotify, etc. running on the streaming PC:

1. Install FenixLink on the streaming PC too, and in "More settings" pick "Streaming PC".
2. On the gaming PC, leave the "Stream PC" row turned on.

The two PCs find each other on the network (UDP ports 47810 to 47812; allow FenixLink through the firewall on private networks). OBS audio is excluded on the streaming PC, and FenixLink is never recaptured on the gaming PC: no echo, and the returned audio never ends up in the stream. Requires Windows 10 version 2004 or later.

By default the mic goes out on a separate NDI source, `PC-NAME (FenixLink Micro)`, so it can be adjusted on its own in OBS.

## Gaming PC mic in Discord (streaming PC)

The mic stays plugged into the gaming PC while Discord runs on the streaming PC:

1. On the streaming PC, in FenixLink (as "Streaming PC"), click "Install VB-CABLE". FenixLink downloads the official package from vb-audio.com, checks that it is signed by VB-Audio, then installs it (Windows asks for permission). Restart if Discord does not see the cable.
2. FenixLink then plays the player's mic into "CABLE Input".
3. In Discord: Settings > Voice & Video > Input Device: "CABLE Output".

VB-CABLE is donationware by VB-Audio (www.vb-cable.com): free for personal use, a license is required for professional use.

The receive buffer is adaptive: it starts at 10 ms, grows by 5 ms on each dropout and shrinks back after 20 s without dropouts. The delay added by reception is shown in FenixLink (20 ms on a steady wired network).

Other options for even better results:

- An audio interface with two USB ports (RØDECaster Pro II, RØDE Streamer X…) connects the mic to both PCs with no software and no added latency.
- Running Discord on the gaming PC removes all voice latency, at the cost of a little CPU and GPU (turn off Discord's overlay).

The mic is only opened on the gaming PC when a streaming PC asks for it. FenixLink excludes its own playback from the streaming PC's capture: the player does not hear themselves in their headset. If OBS is running as well, FenixLink captures each application separately (Discord, Spotify, browser…), leaving OBS and itself out.

## Impact on the gaming PC

- Picture: capture, scaling and conversion run on the GPU, about 0.2% CPU. When the screen does not change, the last frame is resent with no GPU work at all.
- NDI encoding (SpeedHQ, done on the CPU by the NDI runtime) is the main cost: it scales with pixels per second, so 1080p60 costs about half as much as 1440p60. When the screen is still, identical frames are no longer re-encoded (one every 250 ms keeps the source alive).
- Measured with NDI 6.4 and one connected receiver (16-thread CPU, RTX 2070 SUPER, game running): at 1080p60, all of FenixLink (capture, conversion, NDI encoding, audio) uses 10 to 25% of one core, i.e. 1 to 1.5% of the CPU, and 2% of the GPU. Encoding on the GPU (NVENC) would only save about 1% CPU.
- "Game priority" (on by default, in "More settings"): capture drops to the lowest GPU priority (-7) and all of FenixLink, NDI encoding included, runs below normal programs. If the PC is maxed out, the picture sent to OBS stutters, never the game. Audio keeps its Windows multimedia boost so it does not crackle.
- Measure on your own machine: `FenixLink.exe --ndiperf C:\output\folder`
- FenixLink already follows NDI's recommendations: color conversion on the GPU, UYVY output (NDI's native format) and asynchronous sending.
- Audio: one wake-up every 10 ms, without changing Windows' timer resolution. The mic for Discord is sent straight from the capture callback, with no extra thread.
- Streaming PC audio is received without memory allocations, with an adaptive buffer from 10 ms and a 10 ms audio output.
- The interface stops updating while the window is minimized or hidden in the notification area.
- Game audio is never delayed: FenixLink captures it without sitting between the game and the headset.

Audio link diagnostics (plays a very quiet beep):

```powershell
FenixLink.exe --linktest C:\output\folder
```

## Settings

| Setting | Values |
|---|---|
| Output resolution | Native, 2160p, 1440p, 1080p, 900p, 720p |
| Frame rate | 30, 50, 60, 120, 144 fps |
| Audio | PC audio and mic, separate volume |
| Options | Start with Windows, go live on launch, notification area, language |

Settings are saved in `%AppData%\FenixLink\settings.json`.

## Logs

FenixLink writes a log in `%AppData%\FenixLink\logs` (one file per day, kept 7 days, 10 MB max per day): startup, settings, stream state, a summary every minute (frames, delays, receivers), PC discovery, audio, errors. "Open logs" button in "More settings". Writing happens on a separate low-priority thread, never from capture or audio.

## Updates

FenixLink checks the latest GitHub release at launch and then every 6 hours (can be turned off). If a newer version exists, a banner offers to install it: nothing happens without a click, nor while live. The downloaded installer is checked against its SHA-256 checksum, then run silently: it waits for FenixLink to close, replaces the exe and restarts FenixLink.

The repository is set in `src/FenixLink/Core/Updater.cs` (`DefaultRepository`).

Publishing a version:

```powershell
git tag v1.2.0
git push origin v1.2.0
```

The `.github/workflows/release.yml` workflow builds FenixLink and the installer, then creates the release with `FenixLink-Setup.exe` and `FenixLink-Setup.exe.sha256`. Without GitHub Actions, `build.ps1 -Version 1.2.0` produces both files to attach to the release by hand.

## Building

Requirement: Inno Setup 6 for the installer (`winget install JRSoftware.InnoSetup`). The script installs the .NET 10 SDK locally if it is missing.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Produces `dist\FenixLink.exe` (self-contained, .NET included), `dist\FenixLink-Setup.exe` and its checksum. `-NoInstaller` builds the exe only. The installer script is `installer\FenixLink.iss`.

Diagnostics without NDI (capture, conversion, audio):

```powershell
dist\FenixLink.exe --selftest C:\output\folder
```

## How it works

- Capture: DXGI Desktop Duplication.
- A pixel shader scales the picture, draws the cursor and converts to UYVY (BT.709), NDI's native format.
- Three staging textures in a ring: the CPU reads the previous frame while the GPU prepares the next one.
- Audio: WASAPI (loopback output and mic), converted to 48 kHz stereo and sent in 10 ms blocks.
- The NDI runtime is loaded dynamically. No NDI DLL is redistributed.
- Interface text: written as French/English pairs where it is used (`T("…", "…")` in code, `{l:Tr '…', '…'}` in XAML, see `Util/Loc.cs`).

| Folder | Contents |
|---|---|
| `Capture/` | Display enumeration, capture, shaders |
| `Audio/` | WASAPI capture, resampling, mixing, VB-CABLE |
| `Link/` | PC discovery, audio link between the two PCs |
| `Ndi/` | Runtime loading, sending |
| `Core/` | Engine, settings, updates, diagnostics |
| `Util/` | Logs, language, timers |
| `installer/` | Inno Setup script |

## Limitations

- Portrait displays are not rotated.
- HDR displays are sent as SDR.
- On the streaming PC, an application that starts playing audio may be picked up one to two seconds late when OBS and the VB-CABLE mic are active at the same time.
- The installer and the exe are not code-signed: Windows SmartScreen may show "Windows protected your PC" on first launch ("More info" > "Run anyway").

NDI® is a registered trademark of Vizrt NDI AB. FenixLink is not affiliated with Vizrt.
