# WindowsSQM v2.2

Zero-lag **FQ-CoDel (RFC 8290) + ACK/Control Priority + Deficit Token Bucket** Smart Queue Management (SQM) for Windows 10/11 (x64) powered by **WinDivert 2.2.2**.

## How to Achieve an A+ Bufferbloat Grade (+0 ms to +3 ms)
1. Run a speed test with SQM **Stopped** to find your true unshaped Download and Upload speeds.
2. Set **Download Limit** to **85–90%** of your measured download speed (ingress shaping requires slightly more headroom so packets slow down before filling your ISP's downstream queue).
3. Set **Upload Limit** to **90–95%** of your measured upload speed.
4. Set **CoDel Target** to **3.0 ms** and **Link Overhead** to **18 B — Fiber / Ethernet** (or **26 B** for PPPoE/VDSL).
5. Click **Start SQM** (or **Apply Live**).
