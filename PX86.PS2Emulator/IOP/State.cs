using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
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

        public byte[] DumpState()
        {
            byte[] hostFiles = DumpIomanFiles();
            byte[] data = new byte[
                (RAM.CPU_REGISTERS_IOP.Length * 4)
                + 4
                + ((int)RAM.SIZE_IOP)
                + ((int)RAM.SIZE_IOP_SCRATCHPAD)
                + ((int)RAM.SIZE_IOP_KSEG3)
                + ((int)RAM.SIZE_IOP_ISC)
                + sizeof(RuntimeState) + hostFiles.Length];

            int offset = 0;

            for (int i = 0; i < RAM.CPU_REGISTERS_IOP.Length; i++)
                WriteUInt32(data, ref offset, RAM.CPU_REGISTERS_IOP[i]);

            WriteUInt32(data, ref offset, unchecked((uint)Position));

            for (int i = 0; i < (int)(RAM.SIZE_IOP / 4); i++)
                WriteUInt32(data, ref offset, RAM.IOP[i]);

            for (int i = 0; i < (int)(RAM.SIZE_IOP_SCRATCHPAD / 4); i++)
                WriteUInt32(data, ref offset, RAM.IOP_SCRATCHPAD[i]);

            for (int i = 0; i < (int)(RAM.SIZE_IOP_KSEG3 / 4); i++)
                WriteUInt32(data, ref offset, RAM.IOP_KSEG3[i]);

            for (int i = 0; i < (int)(RAM.SIZE_IOP_ISC / 4); i++)
                WriteUInt32(data, ref offset, RAM.IOP_ISC[i]);

            byte* state = (byte*)runState;

            // The statistics (cacheCounter, recacheCounter) are not machine state: zeros here,
            // and a load leaves the live counters as they are.
            for (int i = 0; i < sizeof(RuntimeState); i++)
                data[offset++] = i >= StatsOffset && i < StatsEnd ? (byte)0 : state[i];

            hostFiles.AsSpan().CopyTo(data.AsSpan(offset));

            return data;
        }

        private static readonly int StatsOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.cacheCounter));
        private static readonly int StatsEnd = (int)System.Runtime.InteropServices.Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.recacheCounter)) + sizeof(int);

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            for (int i = 0; i < RAM.CPU_REGISTERS_IOP.Length; i++)
                RAM.CPU_REGISTERS_IOP[i] = ReadUInt32(stateData, ref offset);

            Position = unchecked((int)ReadUInt32(stateData, ref offset));

            for (int i = 0; i < (int)(RAM.SIZE_IOP / 4); i++)
                RAM.IOP[i] = ReadUInt32(stateData, ref offset);

            for (int i = 0; i < (int)(RAM.SIZE_IOP_SCRATCHPAD / 4); i++)
                RAM.IOP_SCRATCHPAD[i] = ReadUInt32(stateData, ref offset);

            for (int i = 0; i < (int)(RAM.SIZE_IOP_KSEG3 / 4); i++)
                RAM.IOP_KSEG3[i] = ReadUInt32(stateData, ref offset);

            for (int i = 0; i < (int)(RAM.SIZE_IOP_ISC / 4); i++)
                RAM.IOP_ISC[i] = ReadUInt32(stateData, ref offset);

            byte* state = (byte*)runState;

            for (int i = 0; i < sizeof(RuntimeState); i++, offset++)
                if (i < StatsOffset || i >= StatsEnd)
                    state[i] = stateData[offset];

            LoadIomanFiles(stateData, offset);

            newRAM = runState->NewRam == 1
                ? RAM.IOP
                : RAM.ROM0;

            tlb.IsolatedCacheMode = (CPr[12] & (1u << 16)) != 0;

            ResetCache(IOP_RAM_JitCache);
            ResetCache(IOP_RAM_Cache, IOP_RAM_XCache);
        }
    }
}
