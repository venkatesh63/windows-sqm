# Windows 11 SQM / AQM (FQ-CoDel & CAKE-style)

Standalone Windows 11 `.exe` traffic shaper using the official Microsoft-signed **WinDivert 2.2.2** network filter driver (no VPN required).

## Features
- **No VPN Required**: Intercepts inbound & outbound IPv4/IPv6 packets directly via WinDivert.
- **True FQ-CoDel (DRR + RFC 8289 CoDel)**: Native TCP congestion control + per-flow fair queuing + tight 2-packet burst for A+ Bufferbloat scores.
- **Pre-tuned for 200 Mbps Fiber**: Defaults to `150000` kbps, `0` overhead, `3 ms` target, `50 ms` interval, and auto-saves settings.

## How to Build `WindowsSQM.exe` on GitHub (Free, ~1 Minute)
1. Unzip `WindowsSQM-Project.zip`.
2. Create a new GitHub repository and upload all files (including `.github/workflows/build-windows-exe.yml`).
3. Open the **Actions** tab and wait ~1 minute for **Build Windows 11 SQM EXE** to finish.
4. Download **`WindowsSQM-Win11-x64`** from **Artifacts**.
5. Extract all 3 files (`WindowsSQM.exe`, `WinDivert.dll`, `WinDivert64.sys`) into the same folder and double-click **`WindowsSQM.exe`**.
