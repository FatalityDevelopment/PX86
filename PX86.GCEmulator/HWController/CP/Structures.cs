using System.Runtime.InteropServices;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        public enum Command : uint
        {
            Opcode, CPAddress, CPValue, XFHeader, XFData, IndexedXF, BPValue, ListAddress, ListSize, VertexCount, VertexData
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PacketState
        {
            public Command Command;
            public uint Value;
            public uint Bytes;
            public uint Address;
            public uint Words;
            public uint Array;
        }

        public static PacketState Packet;    }
}
