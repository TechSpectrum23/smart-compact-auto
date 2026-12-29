# Third-Party Notices

**Smart Compact Auto** itself is licensed under the **MIT License** (see [`LICENSE`](LICENSE)).

No third-party source code, NuGet packages, DLLs, icons, fonts, or database files are vendored or redistributed inside this repository.

---

## Build & Runtime Frameworks (Not Bundled)

| Component | Author | License | Usage |
| :--- | :--- | :--- | :--- |
| `.NET 10` (`Microsoft.NETCore.App`) | Microsoft Corporation | MIT | Target runtime framework |
| `WPF` (`Microsoft.WindowsDesktop.App.WPF`) | Microsoft Corporation | MIT | Windows desktop UI framework |
| Windows `compact.exe` & Win32 `kernel32.dll` | Microsoft Corporation | Proprietary (Windows OS component) | Invoked directly from the user's Windows installation for NTFS WOF compression, `GetCompressedFileSizeW`, and `GetSystemTimes` |

---

## External Runtime Data Sources (Fetched Live by User — Not Redistributed)

> **Important License Note:** The services below are **not** bundled in this repository or its release archives. The application queries them over HTTPS at runtime directly on the user's PC and caches responses locally in `%LOCALAPPDATA%\SmartCompact\cache\`.

| Source | Endpoint | Upstream License / Terms | Flag / Notes |
| :--- | :--- | :--- | :--- |
| **CompactGUI Community Database** | `https://raw.githubusercontent.com/IridiumIO/CompactGUI/database/database.json` | **GPL-3.0** (`IridiumIO/CompactGUI` repository) | **FLAGGED:** Upstream repository is GPL-3.0. Do **not** commit or bundle `database.json` into this MIT repository or release zips. Queried at runtime only for community compression ratios and `PoorlyCompressedExtensions`. |
| **Wikipedia REST API** | `https://en.wikipedia.org/api/rest_v1/page/summary/` | CC BY-SA 4.0 (content) / Wikimedia Terms of Use | Optional live web lookup fallback to identify unknown folders (`Live Web Lookup` toggle). |
| **DuckDuckGo Instant Answer API** | `https://api.duckduckgo.com/` | DuckDuckGo Terms of Service | Optional live web lookup to classify unknown folders (`Live Web Lookup` toggle). |

Smart Compact Auto is an independent project and is not affiliated with or endorsed by IridiumIO/CompactGUI. The upstream CompactGUI database is GPL-3.0, fetched at runtime only, and separate from this MIT-licensed app.
