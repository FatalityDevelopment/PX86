using System.Runtime.InteropServices;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        // One parallel instruction can write at most four register words. These
        // results remain local to RunX until the primary operation has consumed
        // the original registers. Each word holds register << 16 | value.
        public struct ExtensionResult
        {
            public fixed uint Writes[4];
            public int Count;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            // Index is a 16-bit word offset into the selected instruction backing.
            // Guest PC = BaseAddress + GlobalIndex; it is never stored separately.
            public ushort GlobalIndex;
            public ushort BaseAddress;
            public int BackingIndex;
            public uint PendingExceptions;
            public ulong Cycles;
            public ulong DecodeMisses;
        }
    }
}
