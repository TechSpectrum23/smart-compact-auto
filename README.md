# Smart Compact Auto

[![Latest Release](https://img.shields.io/github/v/release/TechSpectrum23/smart-compact-auto?include_prereleases)](https://github.com/TechSpectrum23/smart-compact-auto/releases)
[![Total Downloads](https://img.shields.io/github/downloads/TechSpectrum23/smart-compact-auto/total)](https://github.com/TechSpectrum23/smart-compact-auto/releases)
[![MIT License](https://img.shields.io/github/license/TechSpectrum23/smart-compact-auto?v=2)](LICENSE)
[![Beta Release Build](https://img.shields.io/github/actions/workflow/status/TechSpectrum23/smart-compact-auto/release.yml?label=Beta%20Release%20Build)](https://github.com/TechSpectrum23/smart-compact-auto/actions/workflows/release.yml)

Native Windows NTFS WOF compression utility that scans your drives, skips protected and incompressible files, and shrinks safe folders using `compact.exe` (`XPRESS4K`, `XPRESS8K`, `XPRESS16K`, `LZX`).

![Smart Compact Auto demo](docs/demo.gif)

## How to Download & Test

**Requirement:** [.NET 10.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (Windows) — or install via `winget install -e --id Microsoft.DotNet.DesktopRuntime.10`.

1. Open the **Releases** page and download either:
   - `SmartCompactAuto-v0.1.0-beta-win-x64-installer.exe` *(recommended — installs per-user with Start Menu/Desktop shortcuts and uninstall entry)*
   - `SmartCompactAuto-v0.1.0-beta-win-x64.zip` *(portable — extract anywhere and run `SmartCompactAuto.exe`)*
2. Click **Run as Admin** inside the app if you want to compress folders inside `C:\Program Files`.

### SmartScreen Warning

Beta builds are unsigned, so Windows Defender SmartScreen may display **"Windows protected your PC"** the first time you run it. Click **More info → Run anyway** after confirming you downloaded the zip from this repo's Releases page.

## Modes

Smart Compact Auto uses Windows Overlay Filter (`/EXE:...`) compression. Files keep their normal names and paths while Windows decompresses small blocks in RAM on read.

| Method | Block Size | Typical Savings | CPU Load | Best For |
| :--- | :--- | :--- | :--- | :--- |
| `XPRESS4K` | 4 KB | ~15–25% | Lowest | Streaming-heavy / multiplayer games |
| `XPRESS8K` | 8 KB | ~25–40% | Very low | Most games, apps, everyday folders |
| `XPRESS16K` | 16 KB | ~30–50% | Low–moderate | Engines/SDKs (Unreal, Unity), Documents |
| `LZX` | 32 KB | ~40–60% | Highest | Old installers, backups, rarely opened files |

## Safety Rules

The app never blindly compresses `C:\`. It skips:
- Critical Windows paths (`Windows`, `System32\drivers`, `WinSxS`, `Installer`, `Recovery`, `pagefile.sys`, `hiberfil.sys`, `swapfile.sys`, `$Recycle.Bin`).
- Anti-cheat and security software folders (`Riot Vanguard`, `EasyAntiCheat`, `BattlEye`, `Faceit`, etc.).
- VM disks, active databases, and lock files (`.vhdx`, `.vmdk`, `.iso`, `.db`, `.sqlite`, `.ldb`, `.lock`, `.tmp`, `.sys`, `.drv`, `.efi`).
- Already-compressed media and archives (`.zip`, `.7z`, `.mp4`, `.mkv`, `.mp3`, `.jpg`, `.png`, `.pdf`, `.bik`, etc.) plus per-app poorly compressed extensions.
- High-entropy encrypted/packed files (`>= 7.62 bits/byte`).

Everything compressed can be restored with **Decompress** (`compact.exe /U`).

## Credits

Compression benchmarks and extension rules are sourced at runtime from the [IridiumIO/CompactGUI](https://github.com/IridiumIO/CompactGUI) community database (not bundled in this repository). If you're offline or the endpoint changes, the app falls back to local entropy heuristics.

Smart Compact Auto is an independent project and is not affiliated with or endorsed by IridiumIO/CompactGUI. The upstream CompactGUI database is GPL-3.0, fetched at runtime only, and separate from this MIT-licensed app.

## Build From Source

Requires the **.NET 10 SDK** on Windows:

```powershell
dotnet run --project SmartCompactAuto.Tests\SmartCompactAuto.Tests.csproj -c Release
dotnet publish SmartCompactAuto\SmartCompactAuto.csproj -c Release -o dist
```

## Links

- YouTube: [@TechSpectrum23](https://www.youtube.com/@TechSpectrum23)
- Instagram: [@techspectrum23_yt](https://www.instagram.com/techspectrum23_yt)
- License: [MIT](LICENSE) — Copyright (c) 2026 TechSpectrum23
- Third-party notices: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
