using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WindowsSQM;

internal sealed class SqmEngine : IDisposable
{
    private IntPtr _handle = WinDivertNative.InvalidHandle;
    private volatile bool _running;

    private FqCodelShaper? _downloadShaper;
    private FqCodelShaper? _uploadShaper;

    private Thread? _captureThread;
    private Thread? _downloadThread;
    private Thread? _uploadThread;

    public bool IsRunning => _running;

    public string Start(SqmConfig cfg)
    {
        Stop();

        string filter = "(ip or ipv6) and !loopback";
        IntPtr h = WinDivertNative.WinDivertOpen(filter, WinDivertNative.LayerNetwork, 0, 0);
        if (h == WinDivertNative.InvalidHandle)
        {
            int err = Marshal.GetLastWin32Error();
            return err switch
            {
                5 => "Access denied (Error 5). Run WindowsSQM.exe as Administrator.",
                2 => "WinDivert64.sys not found. Keep WinDivert.dll and WinDivert64.sys in the same folder as WindowsSQM.exe.",
                577 => "Driver signature blocked (Error 577). Check Secure Boot / Windows Defender exclusions.",
                _ => $"WinDivertOpen failed with Win32 Error {err}."
            };
        }

        _handle = h;
        _downloadShaper = new FqCodelShaper(cfg.DownloadKbps, cfg.OverheadBytes, cfg.TargetMs, cfg.IntervalMs);
        _uploadShaper = new FqCodelShaper(cfg.UploadKbps, cfg.OverheadBytes, cfg.TargetMs, cfg.IntervalMs);

        WinDivertNative.timeBeginPeriod(1);
        _running = true;

        _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "SQM-Capture", Priority = ThreadPriority.AboveNormal };
        _downloadThread = new Thread(() => PacerLoop(_downloadShaper)) { IsBackground = true, Name = "SQM-DownloadPacer", Priority = ThreadPriority.AboveNormal };
        _uploadThread = new Thread(() => PacerLoop(_uploadShaper)) { IsBackground = true, Name = "SQM-UploadPacer", Priority = ThreadPriority.AboveNormal };

        _captureThread.Start();
        _downloadThread.Start();
        _uploadThread.Start();

        return "OK";
    }

    public void Stop()
    {
        if (!_running && _handle == WinDivertNative.InvalidHandle)
            return;

        _running = false;

        if (_handle != WinDivertNative.InvalidHandle)
        {
            WinDivertNative.WinDivertShutdown(_handle, WinDivertNative.ShutdownBoth);
            WinDivertNative.WinDivertClose(_handle);
            _handle = WinDivertNative.InvalidHandle;
        }

        _captureThread?.Join(500);
        _downloadThread?.Join(500);
        _uploadThread?.Join(500);

        WinDivertNative.timeEndPeriod(1);
    }

    public (ShaperStats Download, ShaperStats Upload) GetStats()
    {
        var d = _downloadShaper?.SnapshotStats() ?? default;
        var u = _uploadShaper?.SnapshotStats() ?? default;
        return (d, u);
    }

    private void CaptureLoop()
    {
        byte[] recvBuf = new byte[65535];
        while (_running)
        {
            var addr = new WinDivertAddress();
            if (!WinDivertNative.WinDivertRecv(_handle, recvBuf, (uint)recvBuf.Length, out uint recvLen, ref addr))
            {
                if (!_running) break;
                continue;
            }

            if (recvLen == 0) continue;

            byte[] copy = new byte[recvLen];
            Buffer.BlockCopy(recvBuf, 0, copy, 0, (int)recvLen);

            int flowHash = ComputeFlowHash(copy, (int)recvLen);
            var qp = new QueuedPacket
            {
                Data = copy,
                Length = (int)recvLen,
                Addr = addr,
                EnqueueTimestamp = Stopwatch.GetTimestamp()
            };

            if (addr.Outbound)
                _uploadShaper?.Enqueue(flowHash, qp);
            else
                _downloadShaper?.Enqueue(flowHash, qp);
        }
    }

    private void PacerLoop(FqCodelShaper shaper)
    {
        var spin = new SpinWait();
        while (_running)
        {
            var pkt = shaper.DequeueIfReady(out double waitMs);
            if (pkt != null)
            {
                spin.Reset();
                var addr = pkt.Addr;
                WinDivertNative.WinDivertSend(_handle, pkt.Data, (uint)pkt.Length, out _, ref addr);
            }
            else if (waitMs >= 1.2)
            {
                Thread.Sleep(1);
            }
            else
            {
                spin.SpinOnce();
            }
        }
    }

    private static int ComputeFlowHash(byte[] pkt, int len)
    {
        if (len < 20) return 0;
        int version = (pkt[0] >> 4) & 0x0F;
        unchecked
        {
            int h = 17;
            if (version == 4)
            {
                int ihl = (pkt[0] & 0x0F) * 4;
                int proto = pkt[9];
                h = h * 31 + proto;
                // Src IP + Dst IP (8 bytes at offset 12)
                for (int i = 12; i < 20; i++) h = h * 31 + pkt[i];
                if ((proto == 6 || proto == 17) && len >= ihl + 4)
                {
                    for (int i = ihl; i < ihl + 4; i++) h = h * 31 + pkt[i];
                }
            }
            else if (version == 6 && len >= 40)
            {
                int proto = pkt[6];
                h = h * 31 + proto;
                for (int i = 8; i < 40; i++) h = h * 31 + pkt[i];
                if ((proto == 6 || proto == 17) && len >= 44)
                {
                    for (int i = 40; i < 44; i++) h = h * 31 + pkt[i];
                }
            }
            return h;
        }
    }

    public void Dispose() => Stop();
}
