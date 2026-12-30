# Contributing to Smart Compact Auto

Thanks for taking a look at **Smart Compact Auto**. Bug reports, feature ideas, docs fixes, and pull requests are all welcome.

## Reporting Bugs & Suggesting Features

- **Bugs**: Open an issue using the [Bug Report template](.github/ISSUE_TEMPLATE/bug_report.md) and include relevant lines from the in-app Activity Log, your Windows version, and whether you ran as Administrator.
- **Ideas & questions**: Start a thread in [GitHub Discussions](https://github.com/TechSpectrum23/smart-compact-auto/discussions), or open an issue if you already have a concrete change in mind.

## Local Development Setup

### Prerequisites
- Windows (10 or 11) with an NTFS drive
- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (targets `net10.0-windows` WPF)

### Clone, Build & Test

There is no `.sln` file or external NuGet packages—build and run projects directly:

```powershell
git clone https://github.com/TechSpectrum23/smart-compact-auto.git
cd smart-compact-auto

# Build the desktop app (Release)
dotnet build SmartCompactAuto\SmartCompactAuto.csproj -c Release

# Run the console test suite (includes offline fallback checks)
dotnet run --project SmartCompactAuto.Tests\SmartCompactAuto.Tests.csproj -c Release

# Publish portable build to dist\
dotnet publish SmartCompactAuto\SmartCompactAuto.csproj -c Release -o dist
```

*(Note: `SmartCompactAuto.Tests` is a standalone console runner rather than an xUnit/MSTest project, so run it with `dotnet run` instead of `dotnet test`.)*

## Submitting a Pull Request

1. **Open an issue first** before starting big refactors, UI redesigns, or major features so we can align on the approach.
2. Create a branch from `main` and keep each PR focused on one change.
3. Match the existing C# / WPF style and conventions:
   - Keep heavy I/O and `compact.exe` calls off the UI thread.
   - Do **not** commit or bundle `database.json` or any `IridiumIO/CompactGUI` files (it's GPL-3.0 upstream and fetched at runtime only—see [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)).
   - Don't commit build outputs (`bin/`, `obj/`, `dist/`, `installer_out/`, `*.zip`, `*.exe`).
4. Verify before opening the PR:
   - `dotnet build SmartCompactAuto\SmartCompactAuto.csproj -c Release` succeeds with **0 warnings and 0 errors**.
   - `dotnet run --project SmartCompactAuto.Tests\SmartCompactAuto.Tests.csproj -c Release` passes all test suites.
5. Briefly describe what changed and how you tested it.

## Licensing

By contributing to Smart Compact Auto, you agree that your contributions will be licensed under the [MIT License](LICENSE).
