# FenixLink

**English** · [Français](README.fr.md)

FenixLink streams your gaming PC's screen and audio to OBS Studio on your streaming PC over your local network with **~3 ms latency**, **near-zero CPU usage (< 0.2%)**, and **no capture card**.

No Sunshine, no NDI Runtime, no DistroAV, no account — free and open-source.

## How it works

- **Gaming PC (`FenixLink.exe`)**: DXGI Desktop Duplication → GPU NV12 conversion → direct hardware encoding (**NVENC Direct** on NVIDIA with 1-pass ultra-low-latency & Intra-Refresh, or Media Foundation hardware MFT on AMD/Intel) → LAN UDP stream (video + 5 ms PCM audio). Sleeps at 0% GPU/CPU when OBS is not connected.
- **Streaming PC (`fenixlink-obs.dll` native OBS plugin)**: auto-discovers your gaming PC on the LAN, decodes on GPU via **D3D11VA Zero-Copy** (`gs_texture_open_shared`), and outputs video & audio directly inside OBS Studio 30–33+.
- **Bidirectional LAN audio**: hear Discord/Spotify from your streaming PC in your gaming headset (with automatic OBS exclusion, zero echo) and route your gaming mic into Discord via 1-click VB-CABLE setup.

## Installation

Download `FenixLink-Setup.exe` from the [latest release](https://github.com/Zeeroz/FenixLink/releases/latest) and run it on both PCs (installs in `%LocalAppData%\Programs\FenixLink`, no administrator rights required).

**Streaming PC:**
1. Open FenixLink and select **Streaming PC** at the top.
2. Click **Install** next to **FenixLink Direct Plugin** (installs `fenixlink-obs.dll` into OBS Studio in 1 click).
3. Restart OBS Studio, add a **FenixLink (Direct GPU)** source (`Sources → + → FenixLink (Direct GPU)`), and leave it on **Automatic**.

**Gaming PC:**
1. Open FenixLink (**Gaming PC**), pick your display, resolution, and frame rate.
2. Click **Go live**. Allow FenixLink through Windows Firewall (private networks) if prompted.

Both PCs should be on the same local network (Gigabit Ethernet recommended; UDP ports `47810–47812` and `47816`).

## Audio routing (optional)

- **Streaming PC audio in gaming headset**: keep **Share audio** on in the Streaming PC tab and **Stream PC return** on in the Gaming PC tab. OBS audio is automatically excluded so game sound never echoes back.
- **Gaming PC mic in Discord on the streaming PC**: click **Install** on the **VB-CABLE** card in FenixLink (Streaming PC), then choose **CABLE Output** as your microphone in Discord.

## Building from source

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/), [Zig 0.17+](https://ziglang.org/) (compiles `fenixlink-obs.dll` and `fenixlink-nvenc.dll`), and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) for the installer.

```powershell
# Standalone exe + OBS plugin
powershell -ExecutionPolicy Bypass -File build.ps1 -NoInstaller

# Full release build (exe + installer + SHA-256)
powershell -ExecutionPolicy Bypass -File build.ps1 -Version 2.0.0
```

## Diagnostics

```powershell
FenixLink.exe --directtest C:\temp\fl-direct   # GPU encoder benchmark (ms & CPU %)
FenixLink.exe --linktest   C:\temp\fl-link     # Bidirectional audio link test
```
