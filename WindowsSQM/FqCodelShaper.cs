using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace WindowsSQM;

internal sealed class QueuedPacket
{
    public byte[] Buffer = Array.Empty<byte>();
    public int Length;
    public WinDivertAddress Address;
    public long EnqueueTicks;
    public QueuedPacket? Next;
}

internal enum FlowListState : byte
{
    Inactive = 0,
    New = 1,
    Old = 2
}

internal sealed class FlowBucket
{
    public QueuedPacket? Head;
    public QueuedPacket? Tail;
    public int PacketCount;
    public int ByteCount;
    public int Deficit;
    public FlowListState State;

    public bool Dropping;
    public uint DropCount;
    public long FirstAboveTimeTicks;
    public long DropNextTicks;

    public void Enqueue(QueuedPacket pkt)
    {
        pkt.Next = null;
        if (Tail is null)
            Head = Tail = pkt;
        else
        {
            Tail.Next = pkt;
            Tail = pkt;
        }
        PacketCount++;
        ByteCount += pkt.Length;
    }

    public QueuedPacket? Dequeue()
    {
        var pkt = Head;
        if (pkt is null) return null;

        Head = pkt.Next;
        if (Head is null) Tail = null;
        pkt.Next = null;

        PacketCount--;
        ByteCount -= pkt.Length;
        return pkt;
    }
}

internal sealed class FqCodelShaper : IDisposable
{
    private const int BucketCount = 1024;
    private const int BucketMask = BucketCount - 1;
    private const int MtuBytes = 1514;
    private const int MaxJumboFrameBytes = 65536;
    private const int ControlPacketMaxBytes = 128; // Pure TCP ACKs, ICMP pings, DNS, small probes
    private const int MaxControlQueuePackets = 512;
    private const int MaxGlobalPackets = 4096;
    private const int MaxGlobalBytes = 4 * 1024 * 1024;
    private const int MaxNodePool = 4096;

    private readonly object _queueLock = new();
    private readonly bool _isIngress;
    private readonly FlowBucket[] _buckets = new FlowBucket[BucketCount];
    private readonly LinkedList<int> _newFlows = new();
    private readonly LinkedList<int> _oldFlows = new();
    private readonly Stack<QueuedPacket> _nodePool = new(1024);
    private readonly ManualResetEventSlim _packetAvailable = new(false);
    private readonly uint _hashSeed = (uint)Random.Shared.Next();

    // Fast-path FIFO for pure TCP ACKs & tiny latency probes (metered by token bucket)
    private QueuedPacket? _ctrlHead;
    private QueuedPacket? _ctrlTail;
    private int _ctrlCount;

    // Live-tunable parameters
    private double _rateBytesPerSec;
    private long _targetTicks;
    private long _intervalTicks;
    private int _overheadBytes;
    private int _quantumBytes;
    private bool _ecnEnabled;

    // Token bucket state (only accessed by dequeue thread)
    private double _tokens;
    private long _lastTokenTicks;

    // Telemetry counters (lock-free reads from UI)
    private int _totalPackets;
    private int _totalBytes;
    private int _activeFlowCount;
    private long _bytesSent;
    private long _packetsSent;
    private long _packetsDropped;
    private long _packetsEcnMarked;
    private long _lastSojournUs;

    public FqCodelShaper(bool isIngress, double mbps, double targetMs, double intervalMs, int overheadBytes, bool ecnEnabled)
    {
        _isIngress = isIngress;
        for (int i = 0; i < BucketCount; i++)
            _buckets[i] = new FlowBucket();

        UpdateParameters(mbps, targetMs, intervalMs, overheadBytes, ecnEnabled);
        _lastTokenTicks = Stopwatch.GetTimestamp();
        _tokens = GetMaxBurstBytes();
    }

    public void UpdateParameters(double mbps, double targetMs, double intervalMs, int overheadBytes, bool ecnEnabled)
    {
        double clampedMbps = Math.Clamp(mbps, 0.25, 10000.0);
        double clampedTarget = Math.Clamp(targetMs, 1.0, 50.0);
        double clampedInterval = Math.Clamp(intervalMs, 20.0, 500.0);
        int clampedOverhead = Math.Clamp(overheadBytes, 0, 128);

        int quantum = clampedMbps >= 100.0 ? 4542 : MtuBytes;

        Volatile.Write(ref _rateBytesPerSec, clampedMbps * 125_000.0);
        Interlocked.Exchange(ref _targetTicks, (long)(clampedTarget * Stopwatch.Frequency / 1000.0));
        Interlocked.Exchange(ref _intervalTicks, (long)(clampedInterval * Stopwatch.Frequency / 1000.0));
        Volatile.Write(ref _overheadBytes, clampedOverhead);
        Volatile.Write(ref _quantumBytes, quantum);
        Volatile.Write(ref _ecnEnabled, ecnEnabled);
    }

    private double GetMaxBurstBytes()
    {
        double rate = Volatile.Read(ref _rateBytesPerSec);
        // Tight 1ms (~6 KB) burst cap on ingress prevents bursts from overflowing ISP downstream buffers;
        // Egress keeps 64 KB burst credit for Windows LSO frames.
        return _isIngress
            ? Math.Max(MtuBytes * 4.0, rate * 0.001)
            : Math.Max(MaxJumboFrameBytes, rate * 0.004);
    }

    public void Enqueue(byte[] sourceBuffer, int length, ref WinDivertAddress addr)
    {
        if (length <= 0) return;

        bool isControl = length <= ControlPacketMaxBytes && IsControlOrAckPacket(sourceBuffer, length, addr.IPv6);
        int bucketIdx = isControl ? 0 : ComputeFlowHash(sourceBuffer, length, addr.IPv6);

        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        Buffer.BlockCopy(sourceBuffer, 0, rented, 0, length);

        long now = Stopwatch.GetTimestamp();
        int quantum = Volatile.Read(ref _quantumBytes);
        bool signal = false;

        lock (_queueLock)
        {
            QueuedPacket node = _nodePool.Count > 0 ? _nodePool.Pop() : new QueuedPacket();
            node.Buffer = rented;
            node.Length = length;
            node.Address = addr;
            node.EnqueueTicks = now;
            node.Next = null;

            if (isControl && _ctrlCount < MaxControlQueuePackets)
            {
                if (_ctrlTail is null)
                    _ctrlHead = _ctrlTail = node;
                else
                {
                    _ctrlTail.Next = node;
                    _ctrlTail = node;
                }
                _ctrlCount++;
                _totalPackets++;
                _totalBytes += length;
            }
            else
            {
                FlowBucket bucket = _buckets[bucketIdx];
                bucket.Enqueue(node);
                _totalPackets++;
                _totalBytes += length;

                if (bucket.State == FlowListState.Inactive)
                {
                    bucket.State = FlowListState.New;
                    bucket.Deficit = quantum;
                    _newFlows.AddLast(bucketIdx);
                    _activeFlowCount++;
                }

                while (_totalPackets > MaxGlobalPackets || _totalBytes > MaxGlobalBytes)
                {
                    if (!DropFromFattestFlowLocked())
                        break;
                }
            }

            if (_totalPackets == 1)
                signal = true;
        }

        if (signal)
            _packetAvailable.Set();
    }

    public void RunDequeueLoop(IntPtr divertHandle, CancellationToken ct)
    {
        _lastTokenTicks = Stopwatch.GetTimestamp();
        _tokens = GetMaxBurstBytes();

        while (!ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref _totalPackets) == 0)
            {
                _packetAvailable.Reset();
                if (Volatile.Read(ref _totalPackets) == 0)
                {
                    try
                    {
                        _packetAvailable.Wait(50, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }
            }

            long now = Stopwatch.GetTimestamp();
            double rate = Volatile.Read(ref _rateBytesPerSec);
            double elapsedSec = (now - _lastTokenTicks) / (double)Stopwatch.Frequency;
            _lastTokenTicks = now;

            if (elapsedSec > 0)
            {
                double maxBurst = _isIngress
                    ? Math.Max(MtuBytes * 4.0, rate * 0.001)
                    : Math.Max(MaxJumboFrameBytes, rate * 0.004);
                _tokens = Math.Min(maxBurst, _tokens + elapsedSec * rate);
            }

            if (_tokens < 0)
            {
                double waitMs = (-_tokens / rate) * 1000.0;
                if (waitMs > 3.5)
                {
                    Thread.Sleep((int)Math.Min(waitMs - 1.5, 15.0));
                }
                else if (waitMs > 0.05)
                {
                    Thread.SpinWait(64);
                }
                else
                {
                    Thread.Yield();
                }
                continue;
            }

            QueuedPacket? pkt = DequeueNextPacket(now);
            if (pkt is null)
                continue;

            int segmentCount = Math.Max(1, (pkt.Length + 1459) / 1460);
            int wireBytes = pkt.Length + (segmentCount * Volatile.Read(ref _overheadBytes));
            _tokens -= wireBytes;

            if (!ct.IsCancellationRequested)
            {
                WinDivertNative.WinDivertSend(divertHandle, pkt.Buffer, (uint)pkt.Length, out _, ref pkt.Address);
                Interlocked.Add(ref _bytesSent, wireBytes);
                Interlocked.Increment(ref _packetsSent);
            }

            ReturnPacket(pkt);
        }

        ClearAll();
    }

    public void WakeUp() => _packetAvailable.Set();

    private QueuedPacket? DequeueNextPacket(long now)
    {
        long targetTicks = Interlocked.Read(ref _targetTicks);
        long intervalTicks = Interlocked.Read(ref _intervalTicks);
        bool ecnEnabled = Volatile.Read(ref _ecnEnabled);
        int quantum = Volatile.Read(ref _quantumBytes);

        lock (_queueLock)
        {
            // 1. Always drain pure TCP ACKs / ICMP / DNS latency probes first (still token-bucket metered)
            if (_ctrlHead is not null)
            {
                QueuedPacket ctrl = _ctrlHead;
                _ctrlHead = ctrl.Next;
                if (_ctrlHead is null) _ctrlTail = null;
                ctrl.Next = null;
                _ctrlCount--;
                _totalPackets--;
                _totalBytes -= ctrl.Length;

                long sojournUs = (Math.Max(0, now - ctrl.EnqueueTicks) * 1_000_000L) / Stopwatch.Frequency;
                Interlocked.Exchange(ref _lastSojournUs, sojournUs);
                return ctrl;
            }

            // 2. Standard RFC 8290 DRR + CoDel across 1,024 flows
            while (_newFlows.Count > 0 || _oldFlows.Count > 0)
            {
                bool isNewList = _newFlows.Count > 0;
                LinkedList<int> activeList = isNewList ? _newFlows : _oldFlows;
                LinkedListNode<int>? firstNode = activeList.First;
                if (firstNode is null) break;

                int idx = firstNode.Value;
                FlowBucket flow = _buckets[idx];

                if (flow.Deficit <= 0)
                {
                    flow.Deficit += quantum;
                    activeList.RemoveFirst();
                    activeList.AddLast(firstNode);
                    continue;
                }

                QueuedPacket? pkt = CoDelDequeueLocked(flow, now, targetTicks, intervalTicks, ecnEnabled);

                if (pkt is null)
                {
                    activeList.RemoveFirst();
                    if (isNewList)
                    {
                        flow.State = FlowListState.Old;
                        _oldFlows.AddLast(firstNode);
                    }
                    else
                    {
                        flow.State = FlowListState.Inactive;
                        flow.Dropping = false;
                        flow.FirstAboveTimeTicks = 0;
                        _activeFlowCount--;
                    }
                    continue;
                }

                flow.Deficit -= pkt.Length;
                return pkt;
            }
        }

        return null;
    }

    private QueuedPacket? CoDelDequeueLocked(
        FlowBucket flow,
        long now,
        long targetTicks,
        long intervalTicks,
        bool ecnEnabled)
    {
        QueuedPacket? pkt = PopFromFlowLocked(flow);
        if (pkt is null)
        {
            flow.FirstAboveTimeTicks = 0;
            return null;
        }

        bool okToDrop = EvaluateSojourn(flow, pkt, now, targetTicks, intervalTicks);

        if (flow.Dropping)
        {
            if (!okToDrop)
            {
                flow.Dropping = false;
            }
            else
            {
                while (now >= flow.DropNextTicks && flow.Dropping)
                {
                    if (ecnEnabled && TryMarkEcn(pkt))
                    {
                        Interlocked.Increment(ref _packetsEcnMarked);
                        flow.DropCount++;
                        flow.DropNextTicks = ControlLaw(flow.DropNextTicks, flow.DropCount, intervalTicks);
                        return pkt;
                    }

                    DropPacketLocked(pkt);
                    pkt = PopFromFlowLocked(flow);
                    if (pkt is null)
                    {
                        flow.Dropping = false;
                        return null;
                    }

                    okToDrop = EvaluateSojourn(flow, pkt, now, targetTicks, intervalTicks);
                    if (!okToDrop)
                    {
                        flow.Dropping = false;
                    }
                    else
                    {
                        flow.DropCount++;
                        flow.DropNextTicks = ControlLaw(flow.DropNextTicks, flow.DropCount, intervalTicks);
                    }
                }
            }
        }
        else if (okToDrop)
        {
            if (ecnEnabled && TryMarkEcn(pkt))
            {
                Interlocked.Increment(ref _packetsEcnMarked);
                EnterDroppingState(flow, now, intervalTicks);
                return pkt;
            }

            DropPacketLocked(pkt);
            pkt = PopFromFlowLocked(flow);
            EnterDroppingState(flow, now, intervalTicks);
        }

        return pkt;
    }

    private static void EnterDroppingState(FlowBucket flow, long now, long intervalTicks)
    {
        flow.Dropping = true;
        if (flow.DropCount > 2 && (now - flow.DropNextTicks) < (intervalTicks * 16))
            flow.DropCount -= 2;
        else
            flow.DropCount = 1;

        flow.DropNextTicks = ControlLaw(now, flow.DropCount, intervalTicks);
    }

    private bool EvaluateSojourn(FlowBucket flow, QueuedPacket pkt, long now, long targetTicks, long intervalTicks)
    {
        long sojournTicks = Math.Max(0, now - pkt.EnqueueTicks);
        long sojournUs = (sojournTicks * 1_000_000L) / Stopwatch.Frequency;
        Interlocked.Exchange(ref _lastSojournUs, sojournUs);

        if (sojournTicks < targetTicks || flow.ByteCount <= MtuBytes)
        {
            flow.FirstAboveTimeTicks = 0;
            return false;
        }

        if (flow.FirstAboveTimeTicks == 0)
        {
            flow.FirstAboveTimeTicks = now + intervalTicks;
            return false;
        }

        return now >= flow.FirstAboveTimeTicks;
    }

    private static long ControlLaw(long baseTicks, uint count, long intervalTicks)
    {
        double divisor = Math.Sqrt(Math.Max(1u, count));
        return baseTicks + (long)(intervalTicks / divisor);
    }

    private static bool TryMarkEcn(QueuedPacket pkt)
    {
        byte[] buf = pkt.Buffer;
        int len = pkt.Length;

        if (!pkt.Address.IPv6)
        {
            if (len < 20 || (buf[0] >> 4) != 4) return false;
            int ecn = buf[1] & 0x03;
            if (ecn is 1 or 2)
            {
                buf[1] = (byte)(buf[1] | 0x03);
                WinDivertNative.WinDivertHelperCalcChecksums(buf, (uint)len, ref pkt.Address, WinDivertNative.HelperNoPayloadChecksums);
                return true;
            }
            return false;
        }
        else
        {
            if (len < 40 || (buf[0] >> 4) != 6) return false;
            int ecn = (buf[1] >> 4) & 0x03;
            if (ecn is 1 or 2)
            {
                buf[1] = (byte)(buf[1] | 0x30);
                return true;
            }
            return false;
        }
    }

    private static bool IsControlOrAckPacket(byte[] buf, int len, bool isIpv6)
    {
        if (!isIpv6 && len >= 20 && (buf[0] >> 4) == 4)
        {
            byte proto = buf[9];
            if (proto == 1) return true; // ICMP ping
            int ihl = (buf[0] & 0x0F) * 4;
            if (proto == 6 && len >= ihl + 14)
            {
                int tcpHdrLen = ((buf[ihl + 12] >> 4) & 0x0F) * 4;
                int payloadLen = len - ihl - tcpHdrLen;
                byte flags = buf[ihl + 13];
                // Pure TCP ACK (ACK flag set, no SYN/FIN/RST, 0 payload bytes)
                return payloadLen <= 0 && (flags & 0x17) == 0x10;
            }
            return proto == 17 && len <= 100; // Small DNS / game / probe UDP
        }
        if (isIpv6 && len >= 40 && (buf[0] >> 4) == 6)
        {
            byte proto = buf[6];
            if (proto == 58) return true; // ICMPv6
            if (proto == 6 && len >= 54)
            {
                int tcpHdrLen = ((buf[52] >> 4) & 0x0F) * 4;
                int payloadLen = len - 40 - tcpHdrLen;
                byte flags = buf[53];
                return payloadLen <= 0 && (flags & 0x17) == 0x10;
            }
            return proto == 17 && len <= 120;
        }
        return false;
    }

    private QueuedPacket? PopFromFlowLocked(FlowBucket flow)
    {
        QueuedPacket? pkt = flow.Dequeue();
        if (pkt is not null)
        {
            _totalPackets--;
            _totalBytes -= pkt.Length;
        }
        return pkt;
    }

    private bool DropFromFattestFlowLocked()
    {
        int fattestIdx = -1;
        int maxBytes = -1;

        for (int i = 0; i < BucketCount; i++)
        {
            int b = _buckets[i].ByteCount;
            if (b > maxBytes)
            {
                maxBytes = b;
                fattestIdx = i;
            }
        }

        if (fattestIdx >= 0)
        {
            QueuedPacket? victim = PopFromFlowLocked(_buckets[fattestIdx]);
            if (victim is not null)
            {
                DropPacketLocked(victim);
                return true;
            }
        }
        return false;
    }

    private void DropPacketLocked(QueuedPacket pkt)
    {
        Interlocked.Increment(ref _packetsDropped);
        ReturnPacketBufferOnly(pkt);
        if (_nodePool.Count < MaxNodePool)
            _nodePool.Push(pkt);
    }

    private void ReturnPacket(QueuedPacket pkt)
    {
        ReturnPacketBufferOnly(pkt);
        lock (_queueLock)
        {
            if (_nodePool.Count < MaxNodePool)
                _nodePool.Push(pkt);
        }
    }

    private static void ReturnPacketBufferOnly(QueuedPacket pkt)
    {
        if (pkt.Buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(pkt.Buffer);
            pkt.Buffer = Array.Empty<byte>();
        }
        pkt.Length = 0;
        pkt.Next = null;
    }

    public void ClearAll()
    {
        lock (_queueLock)
        {
            while (_ctrlHead is not null)
            {
                QueuedPacket pkt = _ctrlHead;
                _ctrlHead = pkt.Next;
                ReturnPacketBufferOnly(pkt);
                if (_nodePool.Count < MaxNodePool)
                    _nodePool.Push(pkt);
            }
            _ctrlTail = null;
            _ctrlCount = 0;

            for (int i = 0; i < BucketCount; i++)
            {
                FlowBucket bucket = _buckets[i];
                while (bucket.Dequeue() is { } pkt)
                {
                    ReturnPacketBufferOnly(pkt);
                    if (_nodePool.Count < MaxNodePool)
                        _nodePool.Push(pkt);
                }
                bucket.State = FlowListState.Inactive;
                bucket.Dropping = false;
                bucket.FirstAboveTimeTicks = 0;
            }
            _newFlows.Clear();
            _oldFlows.Clear();
            _totalPackets = 0;
            _totalBytes = 0;
            _activeFlowCount = 0;
        }
    }

    private int ComputeFlowHash(byte[] buf, int len, bool isIpv6)
    {
        uint h = 2166136261u ^ _hashSeed;

        if (!isIpv6 && len >= 20 && (buf[0] >> 4) == 4)
        {
            int ihl = (buf[0] & 0x0F) * 4;
            byte proto = buf[9];
            h = Mix(h, proto);
            h = Mix4(h, buf, 12);
            h = Mix4(h, buf, 16);
            if ((proto == 6 || proto == 17) && ihl >= 20 && len >= ihl + 4)
                h = Mix4(h, buf, ihl);
        }
        else if (isIpv6 && len >= 40 && (buf[0] >> 4) == 6)
        {
            byte proto = buf[6];
            h = Mix(h, proto);
            for (int off = 8; off < 40; off += 4)
                h = Mix4(h, buf, off);
            if ((proto == 6 || proto == 17) && len >= 44)
                h = Mix4(h, buf, 40);
        }

        h ^= h >> 16;
        return (int)(h & BucketMask);
    }

    private static uint Mix(uint h, uint v) => (h ^ v) * 16777619u;

    private static uint Mix4(uint h, byte[] b, int o)
    {
        uint v = (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        return (h ^ v) * 16777619u;
    }

    public long TotalBytesSent => Interlocked.Read(ref _bytesSent);
    public long TotalPacketsSent => Interlocked.Read(ref _packetsSent);
    public long TotalDropped => Interlocked.Read(ref _packetsDropped);
    public long TotalEcnMarked => Interlocked.Read(ref _packetsEcnMarked);
    public int QueueDepth => Volatile.Read(ref _totalPackets);
    public int ActiveFlows => Volatile.Read(ref _activeFlowCount);
    public double LastSojournMs => Interlocked.Read(ref _lastSojournUs) / 1000.0;

    public void Dispose()
    {
        ClearAll();
        _packetAvailable.Dispose();
    }
}
