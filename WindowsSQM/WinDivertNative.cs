using System;
using System.Runtime.InteropServices;

namespace WindowsSQM;

internal enum WinDivertLayer : uint
{
    Network = 0,
    NetworkForward = 1
}

internal enum WinDivertShutdownMode : uint
{
    Recv = 0x1,
    Send = 0x2,
    Both = 0x3
}

internal enum WinDivertParam : uint
{
    QueueLength = 0,
    QueueTime = 1,
    QueueSize = 2
}

/// <summary>
/// Exact 80-byte ABI-compatible WinDivert 2.2 WINDIVERT_ADDRESS layout.
/// All 80 bytes are explicitly mapped so struct copies preserve all union bytes safely.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 80)]
internal struct WinDivertAddress
{
    [FieldOffset(0)]  public long Timestamp;
    [FieldOffset(8)]  public uint Flags;
    [FieldOffset(12)] public uint Reserved2;
    [FieldOffset(16)] public uint IfIdx;
    [FieldOffset(20)] public uint SubIfIdx;
    [FieldOffset(24)] private ulong _data1;
    [FieldOffset(32)] private ulong _data2;
    [FieldOffset(40)] private ulong _data3;
    [FieldOffset(48)] private ulong _data4;
    [FieldOffset(56)] private ulong _data5;
    [FieldOffset(64)] private ulong _data6;
    [FieldOffset(72)] private ulong _data7;

    public readonly bool Sniffed  => (Flags & (1u << 16)) != 0;
    public readonly bool Outbound => (Flags & (1u << 17)) != 0;
    public readonly bool Loopback => (Flags & (1u << 18)) != 0;
    public readonly bool Impostor => (Flags & (1u << 19)) != 0;
    public readonly bool IPv6     => (Flags & (1u << 20)) != 0;
}

internal static class WinDivertNative
{
    public static readonly IntPtr InvalidHandleValue = new(-1);

    // Recalculate IPv4 header checksum only (skip ICMP/ICMPv6/TCP/UDP payload checksums)
    public const ulong HelperNoPayloadChecksums = 2UL | 4UL | 8UL | 16UL;

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true, CharSet = CharSet.Ansi)]
    public static extern IntPtr WinDivertOpen(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        WinDivertLayer layer,
        short priority,
        ulong flags);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertRecv(
        IntPtr handle,
        byte[] pPacket,
        uint packetLen,
        out uint pRecvLen,
        ref WinDivertAddress pAddr);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertSend(
        IntPtr handle,
        byte[] pPacket,
        uint packetLen,
        out uint pSendLen,
        ref WinDivertAddress pAddr);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertShutdown(IntPtr handle, WinDivertShutdownMode how);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertClose(IntPtr handle);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertSetParam(IntPtr handle, WinDivertParam param, ulong value);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern uint WinDivertHelperCalcChecksums(
        byte[] pPacket,
        uint packetLen,
        ref WinDivertAddress pAddr,
        ulong flags);

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    public static extern uint TimeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    public static extern uint TimeEndPeriod(uint uPeriod);

    public static string DescribeWin32Error(int code) => code switch
    {
        2    => "WinDivert64.sys not found next to WindowsSQM.exe (Error 2).",
        5    => "Access denied — run WindowsSQM as Administrator (Error 5).",
        87   => "Invalid WinDivert filter or parameter (Error 87).",
        577  => "Driver signature check failed — ensure signed WinDivert 2.2.2 x64 files are used (Error 577).",
        1275 => "Driver blocked by Windows security or antivirus (Error 1275).",
        _    => $"WinDivert failed with Win32 error code {code}."
    };
}
