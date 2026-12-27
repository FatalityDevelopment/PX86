using PX86;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        // 0x3C -> 0x43 is ICachePtr and must NOT be serialized.
        private const int RuntimeStatePointerOffset = 0x3C;
        private const int RuntimeStatePointerEnd = 0x44;
        private static int SavedRuntimeStateSize => sizeof(RuntimeState) - sizeof(System.IntPtr);
        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(
                data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));

            offset += 4;
            return value;
        }

        // The run state's statistics (cacheCounter, recacheCounter: the recompile count the
        // metrics show) are not machine state: a save writes zeros in their slots (the layout
        // is unchanged, older files still load) and a load leaves the live counters as they are.
        private static readonly int StatsOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.cacheCounter));
        private static readonly int StatsEnd = (int)System.Runtime.InteropServices.Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.recacheCounter)) + sizeof(int);

        private void WriteRuntimeState(byte[] data, ref int offset)
        {
            byte* state = (byte*)runState;

            // Everything before ICachePtr, the statistics as zeros.
            for (int i = 0; i < RuntimeStatePointerOffset; i++)
                data[offset++] = i >= StatsOffset && i < StatsEnd ? (byte)0 : state[i];

            // Everything after ICachePtr.
            for (int i = RuntimeStatePointerEnd; i < sizeof(RuntimeState); i++)
                data[offset++] = state[i];
        }

        private void ReadRuntimeState(byte[] data, ref int offset)
        {
            byte* state = (byte*)runState;

            // Everything before ICachePtr, except the statistics (left as they are).
            for (int i = 0; i < RuntimeStatePointerOffset; i++, offset++)
                if (i < StatsOffset || i >= StatsEnd)
                    state[i] = data[offset];

            // Skip ICachePtr. Position already rebuilt the correct host pointer.

            // Everything after ICachePtr.
            for (int i = RuntimeStatePointerEnd; i < sizeof(RuntimeState); i++)
                state[i] = data[offset++];

            // Restore the managed pending-RAM backing from RuntimeState.NewRam.
            if (runState->NewRam == 1)
                newRAM = RAM.EE;
            else if (runState->NewRam == 0)
                newRAM = RAM.ROM0;
            else if (runState->NewRam == 2)
                newRAM = RAM.EE_EXPANSION_RAM;
        }

        public byte[] DumpState()
        {
            byte[] data = new byte[
                (RAM.CPU_REGISTERS_EE.Length * 4)
                + 4
                + ((int)RAM.SIZE_EE)
                + ((int)RAM.SIZE_EE_SCRATCHPAD)
                + ((int)RAM.SIZE_EE_EXPANSION_RAM)
                + (RAM.HLE_RAM.Length * 4)
                + SavedRuntimeStateSize
                + (TLB.Length * 16)];

            int offset = 0;

            // EE register backing.
            for (int i = 0; i < RAM.CPU_REGISTERS_EE.Length; i++)
                WriteUInt32(data, ref offset, RAM.CPU_REGISTERS_EE[i]);

            // Current EE position.
            WriteUInt32(data, ref offset, unchecked((uint)Position));

            // EE main RAM.
            for (int i = 0; i < (int)(RAM.SIZE_EE / 4); i++)
                WriteUInt32(data, ref offset, RAM.EE[i]);

            // EE scratchpad.
            for (int i = 0; i < (int)(RAM.SIZE_EE_SCRATCHPAD / 4); i++)
                WriteUInt32(data, ref offset, RAM.EE_SCRATCHPAD[i]);

            // Expansion and HLE RAM.
            foreach (uint value in new ReadOnlySpan<uint>(RAM.EE_EXPANSION_RAM, (int)(RAM.SIZE_EE_EXPANSION_RAM / 4)))
                WriteUInt32(data, ref offset, value);
            foreach (uint value in RAM.HLE_RAM)
                WriteUInt32(data, ref offset, value);

            // Complete RuntimeState except the host ICachePtr.
            WriteRuntimeState(data, ref offset);

            // Architectural EE TLB.
            for (int i = 0; i < TLB.Length; i++)
            {
                WriteUInt32(data, ref offset, TLB[i].PageMask);
                WriteUInt32(data, ref offset, TLB[i].EntryHi);
                WriteUInt32(data, ref offset, TLB[i].EntryLo0);
                WriteUInt32(data, ref offset, TLB[i].EntryLo1);
            }

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            // EE register backing.
            for (int i = 0; i < RAM.CPU_REGISTERS_EE.Length; i++)
                RAM.CPU_REGISTERS_EE[i] = ReadUInt32(stateData, ref offset);

            int savedPosition = unchecked((int)ReadUInt32(stateData, ref offset));

            // EE main RAM.
            for (int i = 0; i < (int)(RAM.SIZE_EE / 4); i++)
                RAM.EE[i] = ReadUInt32(stateData, ref offset);

            // EE scratchpad.
            for (int i = 0; i < (int)(RAM.SIZE_EE_SCRATCHPAD / 4); i++)
                RAM.EE_SCRATCHPAD[i] = ReadUInt32(stateData, ref offset);

            // Expansion and HLE RAM.
            for (int i = 0; i < (int)(RAM.SIZE_EE_EXPANSION_RAM / 4); i++)
                RAM.EE_EXPANSION_RAM[i] = ReadUInt32(stateData, ref offset);
            for (int i = 0; i < RAM.HLE_RAM.Length; i++)
                RAM.HLE_RAM[i] = ReadUInt32(stateData, ref offset);

            // Rebuild execRAM / ICache / ICachePtr from the restored PC.
            Position = savedPosition;

            // RAM was replaced directly, so discard its old decoded/JIT cache.
            ResetCache(EE_RAM_JitCache);
            ResetCache(EE_EXPANSION_JitCache);
            ResetCache(EE_RAM_Cache, EE_RAM_XCache);
            ResetCache(EE_EXPANSION_Cache, EE_EXPANSION_XCache);

            // Restore every logical RuntimeState field.
            // ICachePtr remains the live pointer created by Position above.
            ReadRuntimeState(stateData, ref offset);
            // The region is the restored PC's.
            SelectCaches(execRAM);

            // Restore architectural EE TLB.
            for (int i = 0; i < TLB.Length; i++)
            {
                TLB[i].PageMask = ReadUInt32(stateData, ref offset);
                TLB[i].EntryHi = ReadUInt32(stateData, ref offset);
                TLB[i].EntryLo0 = ReadUInt32(stateData, ref offset);
                TLB[i].EntryLo1 = ReadUInt32(stateData, ref offset);
            }
        }
    }
}
