# Smart Compact Auto

A fast, native Windows WPF app that scans your NTFS drives, checks online safety and compression benchmarks, and transparently shrinks safe folders using built-in Windows `compact.exe` WOF compression (`XPRESS4K`, `XPRESS8K`, `XPRESS16K`, `LZX`).

---

## Demo

![Smart Compact Auto Demo](docs/demo.gif)

> **To add your demo recording:** drop a GIF named `demo.gif` into [`docs/`](docs/README.md) (`docs/demo.gif`) and commit it—the preview above will render automatically.

---

## Features

- **Native .NET 10 WPF App**: Zero Python runtime, zero console popups, virtualized `DataGrid` with instant in-place estimate updates.
- **Responsive Under Heavy Load**: Background parallel scanning and `compact.exe` worker batches with throttled UI updates, **Pause / Resume**, and **Stop**.
- **Live Telemetry**: Real-time **CPU load (%)** via Win32 `GetSystemTimes`, **MB/s & files/s** throughput, elapsed time, and overall **ETA**.
- **Online Safety & Benchmark Intelligence**:
  - Syncs community compression ratios and `PoorlyCompressedExtensions` at runtime from `IridiumIO/CompactGUI`'s database (not bundled in this repo—see [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)).
  - Optional **Live Web Lookup** (DuckDuckGo Instant Answer / Wikipedia REST API) to classify unfamiliar folders.
- **1-Click Undo / Decompress**: Restore any compressed folder back to standard uncompressed NTFS via `compact.exe /U`.

---

## Compaction Modes & Profiles

All modes use native Windows **WOF (Windows Overlay Filter)** transparent compression—files keep their original names, paths, and shortcuts while Windows decompresses chunks on-the-fly in RAM.

| Mode | Block Size | Typical Savings | CPU Overhead | Best For |
| :--- | :--- | :--- | :--- | :--- |
| **`XPRESS4K`** | 4 KB | ~15–25% | Lowest | Fast-streaming/multiplayer games, frequently launched apps |
| **`XPRESS8K`** | 8 KB | ~25–40% | Very low | Most PC games, Steam/Epic libraries, everyday apps |
| **`XPRESS16K`** | 16 KB | ~30–50% | Low–moderate | Dev SDKs (Unreal, Unity), Documents, lighter games |
| **`LZX`** | 32 KB | ~40–60% | Highest | Cold archives, installers, backups (avoid on heavy streaming games) |

**Auto-Selection Profiles:**
- **Gaming / Fast (`XPRESS4K-8K`)**: Picks `XPRESS4K` unless online benchmarks show `XPRESS8K` saves ≥4% more.
- **Balanced Auto (`XPRESS8K-16K`)**: Defaults to `XPRESS8K`, upgrades to `XPRESS16K` when benchmarks show ≥6% extra savings or for cold folders (>90 days old).
- **Max Space (`XPRESS16K-LZX`)**: Uses `XPRESS16K` for active apps/games (or `LZX` when ≥7% better) and `LZX` for cold data/documents.

---

## 3-Layer Safety-Skip Rules

Smart Compact Auto **never** blindly compresses `C:\`.

1. **Hard Protected Paths & Extensions (Always Skipped)**
   - OS / Boot / Kernel: `Windows`, `System32\drivers`, `System32\config`, `WinSxS`, `Installer`, `SoftwareDistribution`, `Recovery`, `$Recycle.Bin`, `System Volume Information`, `pagefile.sys`, `hiberfil.sys`, `swapfile.sys`, `bootmgr`.
   - Anti-Cheat / Security: `Riot Vanguard`, `EasyAntiCheat`, `BattlEye`, `Faceit`, `GameGuard`, `nProtect`, antivirus directories.
   - VM Images & Active Databases: `.vhdx`, `.vhd`, `.vmdk`, `.vdi`, `.iso`, `.db`, `.sqlite`, `.sqlite-wal`, `.ldb`, `.mdb`, `.lock`, `.tmp`, `.sys`, `.drv`, `.efi`, `.dmp`.
2. **Already-Compressed Formats (Zero-Gain Skip)**
   - Automatically skips archives, media, and compressed assets (`.zip`, `.7z`, `.rar`, `.mp4`, `.mkv`, `.mp3`, `.flac`, `.jpg`, `.png`, `.webp`, `.pdf`, `.woff2`, `.bik`, etc.) plus per-app `PoorlyCompressedExtensions` from the online database.
3. **Shannon Entropy Sampling**
   - Samples up to 25 large unknown files per folder and skips encrypted/packed data (`entropy >= 7.62 bits/byte`).

---

## Download & Install (Releases)

> **Status:** Private Beta (`v0.1.0-beta`).

1. Install the **.NET 10.0 Desktop Runtime (x64)** if you don't already have it.
2. Go to the **Releases** page and download `SmartCompactAuto-v0.1.0-beta-win-x64.zip`.
3. Extract the zip to a folder of your choice.
4. Run **`SmartCompactAuto.exe`**.
5. *(Optional)* Click **Elevate (Admin)** inside the app if you want to compress folders inside `C:\Program Files`.

### Unsigned Binary / Windows SmartScreen Warning

Beta builds are **not yet code-signed** with a commercial certificate. Windows Defender SmartScreen may show **"Windows protected your PC"** on first launch:
- Click **More info** → **Run anyway** (only after verifying you downloaded the file from this official repository's Releases page and checked its SHA-256 hash).

---

## Build From Source

Requires **.NET 10 SDK** on Windows:

```powershell
# Run unit tests
dotnet run --project SmartCompactAuto.Tests\SmartCompactAuto.Tests.csproj -c Release

# Publish release build
dotnet publish SmartCompactAuto\SmartCompactAuto.csproj -c Release -o dist
```

---

## Links & Credits

- **Maintainer / Brand**: **[@TechSpectrum23](https://www.youtube.com/@TechSpectrum23)**
- **License**: [MIT](LICENSE) — Copyright (c) 2026 TechSpectrum23
- **Third-Party Notices**: See [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md) (including runtime data source notes for CompactGUI, Wikipedia, and DuckDuckGo).
