# Security Policy

## Supported Versions

Smart Compact Auto is currently in public beta. Security and data-safety fixes are provided for the latest beta release only.

| Version | Supported |
| ------- | --------- |
| 0.1.x-beta (latest) | :white_check_mark: |
| < 0.1.0 | :x: |

## Reporting a Vulnerability

Because Smart Compact Auto operates on local files and optionally runs with Administrator privileges, please **do not** open a public GitHub Issue for security or data-safety vulnerabilities.

Instead, report them privately using **GitHub Private Vulnerability Reporting**:
1. Go to the **Security** tab of this repository.
2. Click **Advisories** → **Report a vulnerability**.

### What to Include
- Smart Compact Auto version (e.g., `v0.1.0-beta`) and Windows version
- Affected component (e.g., safety exclusion rules, `compact.exe` invocation, elevation handling, or online DB lookup)
- Clear steps to reproduce (or a minimal proof of concept)

### What to Expect
- **Initial response:** Within 3–5 days
- **Triage & fix:** Confirmed issues affecting file safety, privilege escalation, or remote data parsing will be prioritized for the next patch release and credited in the release notes (unless you prefer to stay anonymous).
- **Out of scope:** Windows SmartScreen warnings on unsigned beta binaries (expected during beta) and compression ratio estimates differing from actual NTFS savings.
