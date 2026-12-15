# WindowsSQM

Zero-lag **FQ-CoDel (RFC 8290) + Deficit Token Bucket** Smart Queue Management (SQM) for Windows 10/11 (x64) powered by **WinDivert 2.2.2**.

## Key Features
- **Zero-Allocation Packet Path:** Uses `ArrayPool<byte>.Shared` and pooled packet nodes to eliminate .NET garbage-collection pauses under heavy load.
- **True FQ-CoDel Fair Queuing:** 1,024 flow buckets with 5-tuple IPv4/IPv6 hashing, sparse-flow prioritization for gaming/VoIP/DNS, and RFC 3168 ECN marking.
- **Low-Jitter Pacing:** Uses 1 ms multimedia timer resolution (`timeBeginPeriod(1)`) and hybrid `ManualResetEventSlim` + `SpinWait` pacing with near-zero idle CPU usage.
- **Smooth Double-Buffered UI:** Lock-free `Interlocked` telemetry sampled at 250 ms intervals, live throughput graph, live speed updates without restarting the driver, LAN traffic bypass, and system tray support.

## Building via GitHub Actions
1. Push all files from this folder to your GitHub repository (`main` branch).
2. Open the **Actions** tab and run **Build WindowsSQM (.exe)**.
3. Download the **`WindowsSQM-win-x64`** artifact ZIP.
4. Extract `WindowsSQM.exe`, `WinDivert.dll`, and `WinDivert64.sys` into the same folder and run `WindowsSQM.exe` as Administrator.
