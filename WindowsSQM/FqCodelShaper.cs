using System.Diagnostics;

namespace WindowsSQM;

public enum ShaperMode
{
    FqCodel,
    CakeStyle
}

public sealed class SqmConfig
{
    public int DownloadKbps { get; set; } = 185000;
    public int UploadKbps { get; set; } = 185000;
    public int OverheadBytes { get; set; } = 0;
    public int TargetMs { get; set; } = 5;
    public int IntervalMs { get; set; } = 100;
    public ShaperMode Mode { get; set; } = ShaperMode.FqCodel;
}

public readonly record struct ShaperStats(
    int ActiveFlows,
    long PacketsForwarded,
    long CodelDrops,
    long TailDrops,
    double AvgSojournMs,
    long CurrentKbps);

internal sealed class QueuedPacket
{
    public required byte[] Data { get; init; }
    public required int Length { get; init; }
    public required WinDivertAddress Addr { get; init; }
    public required long EnqueueTimestamp { get; init; }
}

/// <summary>
/// High-throughput Windows FQ-CoDel / CAKE-style scheduler:
/// - 5-tuple flow isolation (IPv4 & IPv6) with DRR and sparse-flow priority
/// - RFC 8289 CoDel AQM drops on TCP and UDP
/// - Bandwidth-scaled token-bucket burst (64 KB min for Windows LSO jumbo packets)
/// </summary>
internal sealed class FqCodelShaper
{
    private readonly object _lock = new();
    private readonly double _ticksPerNs = Stopwatch.Frequency / 1_000_000_000.0;
    private readonly double _nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;

    private readonly long _targetTicks;
    private readonly long _intervalTicks;
    private readonly int _overheadBytes;
    private readonly int _quantum = 3028;
    private readonly int _maxTotalPackets = 2048;

    private readonly double _bytesPerTick;
    private readonly double _maxBurstBytes;
    private double _tokensBytes;
    private long _lastRefillTick;

    private sealed class FlowQueue
    {
        public int FlowHash;
        public readonly Queue<QueuedPacket> Packets = new();
        public int Deficit;
        public bool IsNew = true;
        public bool Active;

        // CoDel state (RFC 8289)
        public long FirstAboveTick;
        public long DropNextTick;
        public int Count;
        public bool Dropping;
    }

    private readonly Dictionary<int, FlowQueue> _flows = new();
    private readonly LinkedList<FlowQueue> _newFlows = new();
    private readonly LinkedList<FlowQueue> _oldFlows = new();

    private int _totalQueuedPackets;
    private long _packetsForwarded;
    private long _codelDrops;
    private long _tailDrops;
    private long _sojournSumTicks;
    private long _sojournSamples;
    private long _bytesWindow;
    private long _windowStartTick;
    private long _lastMeasuredKbps;

    public FqCodelShaper(int bandwidthKbps, int overheadBytes, int targetMs, int intervalMs)
    {
        _overheadBytes = Math.Max(0, overheadBytes);
        _targetTicks = (long)(Math.Max(1, targetMs) * 1_000_000.0 * _ticksPerNs);
        _intervalTicks = (long)(Math.Max(10, intervalMs) * 1_000_000.0 * _ticksPerNs);

        double bytesPerSec = Math.Max(64, bandwidthKbps) * 1000.0 / 8.0;
        _bytesPerTick = bytesPerSec / Stopwatch.Frequency;

        // Scale burst to 4 ms of line rate (min 64 KB) so 1 ms Windows sleeps and LSO packets never choke throughput
        _maxBurstBytes = Math.Max(65536.0, bytesPerSec * 0.004);
        _tokensBytes = _maxBurstBytes;

        long now = Stopwatch.GetTimestamp();
        _lastRefillTick = now;
        _windowStartTick = now;
    }

    public void Enqueue(int flowHash, QueuedPacket pkt)
    {
        lock (_lock)
        {
            if (_totalQueuedPackets >= _maxTotalPackets)
            {
                FlowQueue? fattest = null;
                foreach (var q in _flows.Values)
                {
                    if (fattest == null || q.Packets.Count > fattest.Packets.Count)
                        fattest = q;
                }
                if (fattest != null && fattest.Packets.Count > 0)
                {
                    fattest.Packets.Dequeue();
                    _totalQueuedPackets--;
                    _tailDrops++;
                }
                else
                {
                    _tailDrops++;
                    return;
                }
            }

            if (!_flows.TryGetValue(flowHash, out var fq))
            {
                fq = new FlowQueue { FlowHash = flowHash };
                _flows[flowHash] = fq;
            }

            fq.Packets.Enqueue(pkt);
            _totalQueuedPackets++;

            if (!fq.Active)
            {
                fq.Active = true;
                fq.IsNew = true;
                fq.Deficit = _quantum;
                _newFlows.AddLast(fq);
            }
        }
    }

    public QueuedPacket? DequeueIfReady(out double waitMs)
    {
        lock (_lock)
        {
            if (_totalQueuedPackets == 0)
            {
                waitMs = 0.5;
                return null;
            }

            long now = Stopwatch.GetTimestamp();
            RefillTokens(now);

            if (_tokensBytes < 0.0)
            {
                double neededTicks = (-_tokensBytes) / _bytesPerTick;
                waitMs = (neededTicks * _nsPerTick) / 1_000_000.0;
                return null;
            }

            var fq = PickNextFlow();
            if (fq == null)
            {
                waitMs = 0.5;
                return null;
            }

            var pkt = CodelDequeue(fq, now);

            if (fq.Packets.Count == 0)
            {
                if (fq.IsNew)
                {
                    fq.IsNew = false;
                    fq.Deficit = _quantum;
                    _oldFlows.AddLast(fq);
                }
                else
                {
                    fq.Active = false;
                    _flows.Remove(fq.FlowHash);
                }
            }
            else
            {
                int wireSize = (pkt?.Length ?? 0) + _overheadBytes;
                fq.Deficit -= wireSize;
                if (fq.Deficit <= 0)
                {
                    fq.Deficit += _quantum;
                    fq.IsNew = false;
                    _oldFlows.AddLast(fq);
                }
                else
                {
                    if (fq.IsNew) _newFlows.AddFirst(fq);
                    else _oldFlows.AddFirst(fq);
                }
            }

            waitMs = 0.0;
            if (pkt != null)
            {
                int wireBytes = pkt.Length + _overheadBytes;
                _tokensBytes -= wireBytes;
                _packetsForwarded++;
                _bytesWindow += wireBytes;
                _sojournSumTicks += Math.Max(0L, now - pkt.EnqueueTimestamp);
                _sojournSamples++;
                UpdateThroughput(now);
                return pkt;
            }

            return null;
        }
    }

    private void RefillTokens(long now)
    {
        long elapsed = Math.Max(0L, now - _lastRefillTick);
        _tokensBytes = Math.Min(_maxBurstBytes, _tokensBytes + elapsed * _bytesPerTick);
        _lastRefillTick = now;
    }

    private FlowQueue? PickNextFlow()
    {
        while (_newFlows.Count > 0)
        {
            var f = _newFlows.First!.Value;
            _newFlows.RemoveFirst();
            if (f.Packets.Count > 0) return f;
            f.IsNew = false;
            _oldFlows.AddLast(f);
        }
        while (_oldFlows.Count > 0)
        {
            var f = _oldFlows.First!.Value;
            _oldFlows.RemoveFirst();
            if (f.Packets.Count > 0) return f;
            f.Active = false;
            _flows.Remove(f.FlowHash);
        }
        return null;
    }

    private QueuedPacket? CodelDequeue(FlowQueue fq, long now)
    {
        if (fq.Packets.Count == 0) return null;
        var pkt = fq.Packets.Dequeue();
        _totalQueuedPackets--;

        bool okToDrop = CheckSojourn(fq, pkt, now);
        if (fq.Dropping)
        {
            if (!okToDrop)
            {
                fq.Dropping = false;
            }
            else
            {
                while (now >= fq.DropNextTick && fq.Dropping)
                {
                    _codelDrops++;
                    if (fq.Packets.Count == 0)
                    {
                        fq.Dropping = false;
                        return null;
                    }
                    pkt = fq.Packets.Dequeue();
                    _totalQueuedPackets--;
                    okToDrop = CheckSojourn(fq, pkt, now);
                    if (!okToDrop)
                    {
                        fq.Dropping = false;
                    }
                    else
                    {
                        fq.Count++;
                        fq.DropNextTick = ControlLaw(fq.DropNextTick, fq.Count);
                    }
                }
            }
        }
        else if (okToDrop)
        {
            _codelDrops++;
            if (fq.Packets.Count == 0) return null;
            pkt = fq.Packets.Dequeue();
            _totalQueuedPackets--;
            fq.Dropping = true;
            fq.Count = (fq.Count > 2 && now - fq.DropNextTick < 16 * _intervalTicks) ? fq.Count - 2 : 1;
            fq.DropNextTick = ControlLaw(now, fq.Count);
        }

        return pkt;
    }

    private bool CheckSojourn(FlowQueue fq, QueuedPacket pkt, long now)
    {
        long sojourn = now - pkt.EnqueueTimestamp;
        if (sojourn < _targetTicks || fq.Packets.Count == 0)
        {
            fq.FirstAboveTick = 0;
            return false;
        }
        if (fq.FirstAboveTick == 0)
        {
            fq.FirstAboveTick = now + _intervalTicks;
            return false;
        }
        return now >= fq.FirstAboveTick;
    }

    private long ControlLaw(long t, int count)
    {
        return t + (long)(_intervalTicks / Math.Sqrt(Math.Max(1, count)));
    }

    private void UpdateThroughput(long now)
    {
        long elapsed = now - _windowStartTick;
        if (elapsed >= Stopwatch.Frequency)
        {
            double seconds = (double)elapsed / Stopwatch.Frequency;
            _lastMeasuredKbps = (long)((_bytesWindow * 8.0 / seconds) / 1000.0);
            _bytesWindow = 0;
            _windowStartTick = now;
        }
    }

    public ShaperStats SnapshotStats()
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _windowStartTick >= (long)(Stopwatch.Frequency * 1.5))
            {
                _lastMeasuredKbps = 0;
                _bytesWindow = 0;
                _windowStartTick = now;
            }
            double avgMs = _sojournSamples > 0
                ? ((double)_sojournSumTicks / _sojournSamples) * _nsPerTick / 1_000_000.0
                : 0.0;
            return new ShaperStats(
                _flows.Count,
                _packetsForwarded,
                _codelDrops,
                _tailDrops,
                avgMs,
                _lastMeasuredKbps);
        }
    }
}
