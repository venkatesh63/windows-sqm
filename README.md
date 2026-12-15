# WindowsSQM

Zero-lag **FQ-CoDel (RFC 8290) + Deficit Token Bucket** Smart Queue Management (SQM) for Windows 10/11 (x64) powered by **WinDivert 2.2.2**.

## Recommended Tuning
1. Run a speed test with SQM **Stopped** to measure your true unshaped Download and Upload speeds.
2. Set **Download Limit** and **Upload Limit** to **90–95%** of those measured speeds.
3. Choose **18 B — Fiber / Ethernet** (or **26 B — PPPoE / VDSL** for PPPoE ISPs) and **CoDel Target: 3–5 ms**.
4. Click **Start SQM** (or **Apply Live** while running).
