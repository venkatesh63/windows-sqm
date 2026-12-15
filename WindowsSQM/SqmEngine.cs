using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace WindowsSQM;

internal sealed record SqmConfig(
    double DownloadMbps,
    double UploadMbps,
    double TargetMs,
    double IntervalMs,
    int OverheadBytes,
    bool EcnEnabled,
    bool BypassLanTraffic);

internal readonly record struct SqmTelemetry(
    bool IsRunning,
    double DownloadMbps,
    double UploadMbps,
    double DownloadSojournMs,
    double UploadSojournMs,
    int DownloadQueueDepth,
    int UploadQueueDepth,
    int ActiveFlows,
    long TotalDropped,
    long TotalEcnMarked,
    long LanBypassedPackets);

internal sealed class SqmEngine : IDisposable
{
    private const int MaxPacketSize = 65536;
    private const string DivertFilter = "!loopback and (ip or ipv6)";

    private readonly object _lifecycleLock = new();
    private IntPtr _handle = WinDivertNative.InvalidHandleValue;
    private CancellationTokenSource? _cts;
    private FqCodelShaper? _ingress;
    private FqCodelShaper? _egress;
    private Thread? _recvThread;
    private Thread? _ingressThread;
    private Thread? _egressThread;

    private bool _bypassLan;
    private bool _timerPeriodSet;
    private long _lanBypassedPackets;

    // Throughput delta tracking
    private long _prevDlBytes;
    private long _prevUlBytes;
    private long _prevSampleTicks;

    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }

    public static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool HasWinDivertFiles(out string missingMessage)
    {
        string baseDir = AppContext.BaseDirectory;
        bool hasDll = File.Exists(Path.Combine(baseDir, "WinDivert.dll"));
        bool hasSys = File.Exists(Path.Combine(baseDir, "WinDivert64.sys"));

        if (!hasDll || !hasSys)
        {
            missingMessage = $"Missing required driver files in {baseDir} (WinDivert.dll: {(hasDll ? "OK" : "MISSING")}, WinDivert64.sys: {(hasSys ? "OK" : "MISSING")}).";
            return false;
        }

        missingMessage = string.Empty;
        return true;
    }

    public bool Start(SqmConfig config, out string error)
    {
        lock (_lifecycleLock)
        {
            if (IsRunning)
            {
                error = string.Empty;
                return true;
            }

            if (!IsAdministrator())
            {
                error = "Administrator privileges are required to load the WinDivert packet driver.";
                LastError = error;
                return false;
            }

            if (!HasWinDivertFiles(out string missing))
            {
                error = missing;
                LastError = error;
                return false;
            }

            IntPtr handle;
            try
            {
                handle = WinDivertNative.WinDivertOpen(DivertFilter, WinDivertLayer.Network, 0, 0);
            }
            catch (DllNotFoundException)
            {
                error = "Failed to load WinDivert.dll. Ensure WinDivert 2.2.2 (x64) is placed beside WindowsSQM.exe.";
                LastError = error;
                return false;
            }
            catch (BadImageFormatException)
            {
                error = "Architecture mismatch: use the 64-bit (x64) WinDivert.dll and WinDivert64.sys.";
                LastError = error;
                return false;
            }

            if (handle == WinDivertNative.InvalidHandleValue || handle == IntPtr.Zero)
            {
                int code = Marshal.GetLastWin32Error();
                error = WinDivertNative.DescribeWin32Error(code);
                LastError = error;
                return false;
            }

            // Generous kernel buffer so FQ-CoDel makes the drop decisions instead of kernel tail-drop
            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueLength, 8192);
            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueTime, 2000);
            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueSize, 16_777_216);

            _handle = handle;
            _bypassLan = config.BypassLanTraffic;
            _cts = new CancellationTokenSource();
            _ingress = new FqCodelShaper(config.DownloadMbps, config.TargetMs, config.IntervalMs, config.OverheadBytes, config.EcnEnabled);
            _egress = new FqCodelShaper(config.UploadMbps, config.TargetMs, config.IntervalMs, config.OverheadBytes, config.EcnEnabled);

            Interlocked.Exchange(ref _lanBypassedPackets, 0);
            _prevDlBytes = 0;
            _prevUlBytes = 0;
            _prevSampleTicks = Stopwatch.GetTimestamp();

            WinDivertNative.TimeBeginPeriod(1);
            _timerPeriodSet = true;

            CancellationToken token = _cts.Token;

            _ingressThread = new Thread(() => _ingress.RunDequeueLoop(_handle, token))
            {
                Name = "SQM-Ingress",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };

            _egressThread = new Thread(() => _egress.RunDequeueLoop(_handle, token))
            {
                Name = "SQM-Egress",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };

            _recvThread = new Thread(() => ReceiveLoop(token))
            {
                Name = "SQM-Recv",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };

            _ingressThread.Start();
            _egressThread.Start();
            _recvThread.Start();

            IsRunning = true;
            LastError = null;
            error = string.Empty;
            return true;
        }
    }

    public void UpdateLiveConfig(SqmConfig config)
    {
        Volatile.Write(ref _bypassLan, config.BypassLanTraffic);
        _ingress?.UpdateParameters(config.DownloadMbps, config.TargetMs, config.IntervalMs, config.OverheadBytes, config.EcnEnabled);
        _egress?.UpdateParameters(config.UploadMbps, config.TargetMs, config.IntervalMs, config.OverheadBytes, config.EcnEnabled);
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (!IsRunning && _handle == WinDivertNative.InvalidHandleValue)
                return;

            IsRunning = false;

            try { _cts?.Cancel(); } catch { /* ignore */ }

            if (_handle != WinDivertNative.InvalidHandleValue && _handle != IntPtr.Zero)
            {
                // Unblock WinDivertRecv cleanly before closing
                WinDivertNative.WinDivertShutdown(_handle, WinDivertShutdownMode.Both);
            }

            _ingress?.WakeUp();
            _egress?.WakeUp();

            _recvThread?.Join(1200);
            _ingressThread?.Join(1200);
            _egressThread?.Join(1200);

            if (_handle != WinDivertNative.InvalidHandleValue && _handle != IntPtr.Zero)
            {
                WinDivertNative.WinDivertClose(_handle);
                _handle = WinDivertNative.InvalidHandleValue;
            }

            _ingress?.Dispose();
            _egress?.Dispose();
            _ingress = null;
            _egress = null;

            _cts?.Dispose();
            _cts = null;

            if (_timerPeriodSet)
            {
                WinDivertNative.TimeEndPeriod(1);
                _timerPeriodSet = false;
            }
        }
    }

    private void ReceiveLoop(CancellationToken ct)
    {
        byte[] rxBuf = new byte[MaxPacketSize];
        WinDivertAddress addr = default;

        while (!ct.IsCancellationRequested)
        {
            bool ok = WinDivertNative.WinDivertRecv(_handle, rxBuf, (uint)rxBuf.Length, out uint recvLen, ref addr);
            if (!ok)
            {
                if (ct.IsCancellationRequested) break;
                int err = Marshal.GetLastWin32Error();
                if (err == 995 || err == 6 || err == 232) // Aborted / Closed / Shutdown
                    break;
                continue;
            }

            int len = (int)recvLen;
            if (len <= 0) continue;

            if (Volatile.Read(ref _bypassLan) && IsLocalLanTraffic(rxBuf, len, addr.IPv6))
            {
                WinDivertNative.WinDivertSend(_handle, rxBuf, recvLen, out _, ref addr);
                Interlocked.Increment(ref _lanBypassedPackets);
                continue;
            }

            if (addr.Outbound)
                _egress?.Enqueue(rxBuf, len, ref addr);
            else
                _ingress?.Enqueue(rxBuf, len, ref addr);
        }
    }

    private static bool IsLocalLanTraffic(byte[] buf, int len, bool isIpv6)
    {
        if (!isIpv6)
        {
            if (len < 20 || (buf[0] >> 4) != 4) return false;
            return IsPrivateOrLocalIpv4(buf, 12) && IsPrivateOrLocalIpv4(buf, 16);
        }
        else
        {
            if (len < 40 || (buf[0] >> 4) != 6) return false;
            return IsLocalIpv6(buf, 8) && IsLocalIpv6(buf, 24);
        }
    }

    private static bool IsPrivateOrLocalIpv4(byte[] b, int o)
    {
        byte a = b[o];
        byte c = b[o + 1];
        return a == 10
            || (a == 172 && c >= 16 && c <= 31)
            || (a == 192 && c == 168)
            || (a == 169 && c == 254)
            || a >= 224; // Multicast & Broadcast
    }

    private static bool IsLocalIpv6(byte[] b, int o)
    {
        byte b0 = b[o];
        byte b1 = b[o + 1];
        return (b0 == 0xFE && (b1 & 0xC0) == 0x80) // fe80::/10 link-local
            || (b0 & 0xFE) == 0xFC                 // fc00::/7 ULA
            || b0 == 0xFF;                         // ff00::/8 multicast
    }

    public SqmTelemetry SampleTelemetry()
    {
        if (!IsRunning || _ingress is null || _egress is null)
        {
            return new SqmTelemetry(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Max(0.05, (now - _prevSampleTicks) / (double)Stopwatch.Frequency);
        _prevSampleTicks = now;

        long curDl = _ingress.TotalBytesSent;
        long curUl = _egress.TotalBytesSent;

        double dlMbps = ((curDl - _prevDlBytes) * 8.0) / (dt * 1_000_000.0);
        double ulMbps = ((curUl - _prevUlBytes) * 8.0) / (dt * 1_000_000.0);

        _prevDlBytes = curDl;
        _prevUlBytes = curUl;

        return new SqmTelemetry(
            IsRunning: true,
            DownloadMbps: Math.Max(0, dlMbps),
            UploadMbps: Math.Max(0, ulMbps),
            DownloadSojournMs: _ingress.LastSojournMs,
            UploadSojournMs: _egress.LastSojournMs,
            DownloadQueueDepth: _ingress.QueueDepth,
            UploadQueueDepth: _egress.QueueDepth,
            ActiveFlows: _ingress.ActiveFlows + _egress.ActiveFlows,
            TotalDropped: _ingress.TotalDropped + _egress.TotalDropped,
            TotalEcnMarked: _ingress.TotalEcnMarked + _egress.TotalEcnMarked,
            LanBypassedPackets: Interlocked.Read(ref _lanBypassedPackets));
    }

    public void Dispose() => Stop();
}
