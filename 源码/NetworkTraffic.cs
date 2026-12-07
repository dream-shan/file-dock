using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace FileDockDemo;

// The Windows interface table distinguishes physical adapters from packet
// filters and virtual adapters, so the same traffic is never summed twice.
internal static class NetworkTraffic
{
    private static readonly int RowSize = Marshal.SizeOf<InterfaceRow>();
    private static readonly int TypeOffset = Marshal.OffsetOf<InterfaceRow>(nameof(InterfaceRow.Type)).ToInt32();
    private static readonly int FlagsOffset = Marshal.OffsetOf<InterfaceRow>(nameof(InterfaceRow.Flags)).ToInt32();
    private static readonly int OperStatusOffset = Marshal.OffsetOf<InterfaceRow>(nameof(InterfaceRow.OperStatus)).ToInt32();

    internal readonly record struct Counter(string Id, string Name, long Received, long Sent);
    internal static List<Counter> Read()
    {
        var counters = new List<Counter>();
        if (GetIfTable2(out var table) != 0) return counters;
        // 先收集到托管列表再释放：迭代器里的 yield 会让 FreeMibTable 一直推迟到调用方
        // 结束枚举（提前 break 时甚至要等 GC），原生表会长期驻留。
        try
        {
            int count = Marshal.ReadInt32(table);
            for (int i = 0; i < count; i++)
            {
                // MIB_IF_TABLE2.Table is aligned on an eight-byte boundary.
                IntPtr rowPtr = IntPtr.Add(table, 8 + i * RowSize);
                // Pre-filter virtual/inactive interfaces via raw offsets before marshalling
                // the 1.3 KB row (two 257-char Unicode strings and two 32-byte arrays).
                byte flags = Marshal.ReadByte(rowPtr, FlagsOffset);
                uint type = unchecked((uint)Marshal.ReadInt32(rowPtr, TypeOffset));
                uint operStatus = unchecked((uint)Marshal.ReadInt32(rowPtr, OperStatusOffset));
                if (!IsPhysicalTrafficInterface(flags, type, operStatus)) continue;
                var row = Marshal.PtrToStructure<InterfaceRow>(rowPtr);
                if (row.InOctets > long.MaxValue || row.OutOctets > long.MaxValue) continue;
                counters.Add(new Counter(row.Guid.ToString(), row.Alias, (long)row.InOctets, (long)row.OutOctets));
            }
        }
        finally { FreeMibTable(table); }
        return counters;
    }
    internal static bool IsPhysicalTrafficInterface(byte flags, uint type, uint status) =>
        (flags & 1) != 0 && (flags & 2) == 0 && type is 6 or 71 && status == 1;

    [DllImport("iphlpapi.dll")] private static extern uint GetIfTable2(out IntPtr table);
    [DllImport("iphlpapi.dll")] private static extern void FreeMibTable(IntPtr table);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct InterfaceRow
    {
        public ulong Luid;
        public uint Index;
        public Guid Guid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string Alias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string Description;
        public uint PhysicalAddressLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PhysicalAddress;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PermanentPhysicalAddress;
        public uint Mtu, Type, TunnelType, MediaType, PhysicalMediumType, AccessType, DirectionType;
        public byte Flags;
        public uint OperStatus, AdminStatus, MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitLinkSpeed, ReceiveLinkSpeed;
        public ulong InOctets, InUcastPkts, InNUcastPkts, InDiscards, InErrors, InUnknownProtos;
        public ulong InUcastOctets, InMulticastOctets, InBroadcastOctets;
        public ulong OutOctets, OutUcastPkts, OutNUcastPkts, OutDiscards, OutErrors;
        public ulong OutUcastOctets, OutMulticastOctets, OutBroadcastOctets, OutQLen;
    }
}
