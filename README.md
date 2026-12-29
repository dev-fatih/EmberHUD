# EmberHUD

[![Release](https://img.shields.io/github/v/release/dev-fatih/EmberHUD?style=flat-square&color=FF6B1A)](https://github.com/dev-fatih/EmberHUD/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue?style=flat-square)](LICENSE)

Lightweight Windows performance overlay written in C# (.NET 10) using Win32 `UpdateLayeredWindow` and Windows ETW. Shows FPS, 1% low, frame time, GPU/CPU/RAM usage, temperatures, CPU package power, and a live frame-time graph without injecting DLLs into games.

![EmberHUD Modes](docs/hud-modes.png)

## Why

Most gaming overlays either inject into the graphics pipeline (which can clash with anti-cheats or frame generation) or run heavy Electron/CEF background processes. On Optimus laptops, continuous NVML polling also keeps the discrete GPU awake on the desktop.

EmberHUD uses kernel-filtered ETW (`DXGI` event 42 and `DxgKrnl` event 184) to measure frame times externally, renders with GDI+ directly to a layered Win32 window, and pauses NVML queries when an Optimus dGPU is idle so it can drop back to D3.

## Controls

- `Alt + R`: Cycle modes (`Compact`, `Standard`, `Detailed`, `Hidden`)
- `Alt + Shift + R`: Open settings (`Esc` to hide)
- System tray icon: Switch modes, open settings, or quit

![Settings](docs/settings.png)

Settings are stored in `%AppData%\EmberHUD\settings.json`.

## Telemetry Sources

| Metric | Implementation | Notes |
|---|---|---|
| FPS, 1% Low, Frame Time | Windows ETW (`DXGI` / `DxgKrnl`) | Works on DX9-12, Vulkan, OpenGL, and UWP games in borderless/windowed mode |
| GPU (usage, temp, power, clock, VRAM) | `nvml.dll` | NVIDIA GPUs; shows `N/A` on non-NVIDIA systems |
| CPU usage & effective clock | PDH (`PdhAddEnglishCounterW`) | Locale-independent across Windows languages |
| CPU package power (W) | Windows EMI (`GUID_DEVICE_ENERGY_METER`) | Native Intel RAPL reading, no extra driver needed |
| CPU temperature | [PawnIO](https://pawnio.eu/) Intel P-core MSR (`0x19C`) or ACPI fallback | Install PawnIO for accurate Intel per-core readings; falls back to ACPI otherwise |
| RAM usage | `GlobalMemoryStatusEx` | Used / total physical memory |

### Intel CPU Temperature (Optional)

Windows does not expose per-core CPU temperatures to user-mode processes without a kernel driver. If you install the signed [PawnIO](https://pawnio.eu/) driver, EmberHUD automatically loads `C:\Program Files\PawnIO\PawnIOLib.dll` and averages Performance Core temperatures at 1 Hz on a lowest-priority thread. On AMD systems or without PawnIO, it falls back to the Windows ACPI thermal zone.

## Download

Prebuilt binaries are available on the [Releases](https://github.com/dev-fatih/EmberHUD/releases/latest) page:

- **`EmberHUD-win-x64-standalone.zip`** (~44 MB): Self-contained single executable, no .NET runtime required.
- **`EmberHUD-win-x64.zip`** (~611 KB): Framework-dependent build, requires [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0).

*(Since the binaries are unsigned, Windows SmartScreen may prompt on first launch. You can verify the SHA256 hashes on the release page or build from source.)*

## Auto-Start Without UAC (Optional)

ETW frame tracing requires Administrator privileges. If you want EmberHUD to start at Windows login without a UAC prompt, register a Scheduled Task with the helper script:

```powershell
.\scripts\Install-AutoStart.ps1 -ExePath "C:\Path\To\EmberHUD.exe"
```

To remove it:

```powershell
.\scripts\Uninstall-AutoStart.ps1
```

## Build from Source

Requires Windows 10/11 (x64) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/dev-fatih/EmberHUD.git
cd EmberHUD
dotnet build -c Release
```

Output: `bin\Release\net10.0-windows\EmberHUD.exe`

## License

EmberHUD is licensed under the [MIT License](LICENSE).

`Assets/IntelMSR.bin` is a precompiled module from [namazso/PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) licensed under `LGPL-2.1-or-later`. You can override it by placing your own `IntelMSR.bin` next to `EmberHUD.exe`. See [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md) for details.
