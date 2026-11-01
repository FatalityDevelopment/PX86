using PX86;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    internal static class SifStateIo
    {
        public static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        public static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        public static void WriteInt32(byte[] data, ref int offset, int value)
        {
            WriteUInt32(data, ref offset, unchecked((uint)value));
        }

        public static int ReadInt32(byte[] data, ref int offset)
        {
            return unchecked((int)ReadUInt32(data, ref offset));
        }
    }

    internal partial class Sif
    {
        // SIF owns the EE-visible 0x1000F200-0x1000F26F register window and the
        // IOP-side 0x1D000000-0x1D00006F SBUS window. Save the complete slices,
        // including unnamed/default offsets, rather than relying on another module
        // to preserve SIF-owned words from the shared backing arrays.
        private const int StateEeSbusFirst = 0xF200 >> 2;
        private const int StateEeSbusWords = 0x70 >> 2;
        private const int StateIopSbusFirst = 0x0000 >> 2;
        private const int StateIopSbusWords = 0x70 >> 2;

        public byte[] DumpState()
        {
            byte[] s0 = Sif0.DumpState();
            byte[] s1 = Sif1.DumpState();
            byte[] s2 = Sif2.DumpState();

            byte[] data = new byte[
                (sregs.Length * 4)
                + (StateEeSbusWords * 4)
                + (StateIopSbusWords * 4)
                + 4 + s0.Length
                + 4 + s1.Length
                + 4 + s2.Length];

            int offset = 0;

            for (int i = 0; i < sregs.Length; i++)
                SifStateIo.WriteUInt32(data, ref offset, sregs[i]);

            for (int i = 0; i < StateEeSbusWords; i++)
                SifStateIo.WriteUInt32(data, ref offset, RAM.HW_REGS[StateEeSbusFirst + i]);

            for (int i = 0; i < StateIopSbusWords; i++)
                SifStateIo.WriteUInt32(data, ref offset, RAM.IOP_HW_REGS[StateIopSbusFirst + i]);

            SifStateIo.WriteInt32(data, ref offset, s0.Length);
            for (int i = 0; i < s0.Length; i++)
                data[offset++] = s0[i];

            SifStateIo.WriteInt32(data, ref offset, s1.Length);
            for (int i = 0; i < s1.Length; i++)
                data[offset++] = s1[i];

            SifStateIo.WriteInt32(data, ref offset, s2.Length);
            for (int i = 0; i < s2.Length; i++)
                data[offset++] = s2[i];

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            // Restore only SIF-owned state. In particular, do not call SetSReg(),
            // channel Start/Resume methods, DMAC completion paths, or interrupt code:
            // those would mutate state owned by EE/IOP/DMAC/INTC rather than restoring
            // this module's snapshot.
            for (int i = 0; i < sregs.Length; i++)
                sregs[i] = SifStateIo.ReadUInt32(stateData, ref offset);

            for (int i = 0; i < StateEeSbusWords; i++)
                RAM.HW_REGS[StateEeSbusFirst + i] = SifStateIo.ReadUInt32(stateData, ref offset);

            for (int i = 0; i < StateIopSbusWords; i++)
                RAM.IOP_HW_REGS[StateIopSbusFirst + i] = SifStateIo.ReadUInt32(stateData, ref offset);

            int s0Len = SifStateIo.ReadInt32(stateData, ref offset);
            byte[] s0 = new byte[s0Len];
            for (int i = 0; i < s0Len; i++)
                s0[i] = stateData[offset++];
            Sif0.LoadState(s0);

            int s1Len = SifStateIo.ReadInt32(stateData, ref offset);
            byte[] s1 = new byte[s1Len];
            for (int i = 0; i < s1Len; i++)
                s1[i] = stateData[offset++];
            Sif1.LoadState(s1);

            int s2Len = SifStateIo.ReadInt32(stateData, ref offset);
            byte[] s2 = new byte[s2Len];
            for (int i = 0; i < s2Len; i++)
                s2[i] = stateData[offset++];
            Sif2.LoadState(s2);
        }
    }

    internal partial class Sif0
    {
        public byte[] DumpState()
        {
            byte[] data = new byte[40 + (fifo.Length * 4) + (junk.Length * 4)];
            int offset = 0;

            for (int i = 0; i < fifo.Length; i++)
                SifStateIo.WriteUInt32(data, ref offset, fifo[i]);

            for (int i = 0; i < junk.Length; i++)
                SifStateIo.WriteUInt32(data, ref offset, junk[i]);

            SifStateIo.WriteInt32(data, ref offset, fifoHead);
            SifStateIo.WriteInt32(data, ref offset, fifoTail);
            SifStateIo.WriteInt32(data, ref offset, fifoCount);

            data[offset++] = (byte)(eeBusy ? 1 : 0);
            data[offset++] = (byte)(eeEnd ? 1 : 0);
            SifStateIo.WriteInt32(data, ref offset, eeCycles);

            data[offset++] = (byte)(iopBusy ? 1 : 0);
            data[offset++] = (byte)(iopEnd ? 1 : 0);
            SifStateIo.WriteInt32(data, ref offset, iopCycles);

            SifStateIo.WriteUInt32(data, ref offset, iopCounter);
            SifStateIo.WriteUInt32(data, ref offset, iopWriteJunk);

            // RPC-observer packet bookkeeping is SIF0-local and was already part of
            // the state format. Preserve it so an observer packet in progress remains
            // coherent after load; it does not touch or reconstruct SifRpc itself.
            SifStateIo.WriteUInt32(data, ref offset, eePacketStart);
            SifStateIo.WriteUInt32(data, ref offset, eePacketWords);

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            for (int i = 0; i < fifo.Length; i++)
                fifo[i] = SifStateIo.ReadUInt32(stateData, ref offset);

            for (int i = 0; i < junk.Length; i++)
                junk[i] = SifStateIo.ReadUInt32(stateData, ref offset);

            fifoHead = SifStateIo.ReadInt32(stateData, ref offset);
            fifoTail = SifStateIo.ReadInt32(stateData, ref offset);
            fifoCount = SifStateIo.ReadInt32(stateData, ref offset);

            eeBusy = stateData[offset++] != 0;
            eeEnd = stateData[offset++] != 0;
            eeCycles = SifStateIo.ReadInt32(stateData, ref offset);

            iopBusy = stateData[offset++] != 0;
            iopEnd = stateData[offset++] != 0;
            iopCycles = SifStateIo.ReadInt32(stateData, ref offset);

            iopCounter = SifStateIo.ReadUInt32(stateData, ref offset);
            iopWriteJunk = SifStateIo.ReadUInt32(stateData, ref offset);
            eePacketStart = SifStateIo.ReadUInt32(stateData, ref offset);
            eePacketWords = SifStateIo.ReadUInt32(stateData, ref offset);
        }
    }

    internal partial class Sif1
    {
        public byte[] DumpState()
        {
            byte[] data = new byte[38 + (fifo.Length * 4)];
            int offset = 0;

            for (int i = 0; i < fifo.Length; i++)
                SifStateIo.WriteUInt32(data, ref offset, fifo[i]);

            SifStateIo.WriteInt32(data, ref offset, fifoHead);
            SifStateIo.WriteInt32(data, ref offset, fifoTail);
            SifStateIo.WriteInt32(data, ref offset, fifoCount);

            data[offset++] = (byte)(eeBusy ? 1 : 0);
            data[offset++] = (byte)(eeEnd ? 1 : 0);
            data[offset++] = (byte)(eeStalled ? 1 : 0);
            SifStateIo.WriteInt32(data, ref offset, eeCycles);

            data[offset++] = (byte)(iopBusy ? 1 : 0);
            data[offset++] = (byte)(iopEnd ? 1 : 0);
            SifStateIo.WriteInt32(data, ref offset, iopCycles);
            SifStateIo.WriteUInt32(data, ref offset, iopCounter);

            // These three fields feed only the RPC observer after the current IOP-side
            // packet lands. They are still SIF1-local mutable state, so preserve them
            // without serializing SifRpc's diagnostic dictionaries/queues themselves.
            SifStateIo.WriteUInt32(data, ref offset, lastIopPacketStart);
            SifStateIo.WriteUInt32(data, ref offset, lastIopPacketWords);
            data[offset++] = (byte)(lastIopTagIrq ? 1 : 0);

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            for (int i = 0; i < fifo.Length; i++)
                fifo[i] = SifStateIo.ReadUInt32(stateData, ref offset);

            fifoHead = SifStateIo.ReadInt32(stateData, ref offset);
            fifoTail = SifStateIo.ReadInt32(stateData, ref offset);
            fifoCount = SifStateIo.ReadInt32(stateData, ref offset);

            eeBusy = stateData[offset++] != 0;
            eeEnd = stateData[offset++] != 0;
            eeStalled = stateData[offset++] != 0;
            eeCycles = SifStateIo.ReadInt32(stateData, ref offset);

            iopBusy = stateData[offset++] != 0;
            iopEnd = stateData[offset++] != 0;
            iopCycles = SifStateIo.ReadInt32(stateData, ref offset);
            iopCounter = SifStateIo.ReadUInt32(stateData, ref offset);

            lastIopPacketStart = SifStateIo.ReadUInt32(stateData, ref offset);
            lastIopPacketWords = SifStateIo.ReadUInt32(stateData, ref offset);
            lastIopTagIrq = stateData[offset++] != 0;
        }
    }

    internal sealed partial class Sif2
    {
        public byte[] DumpState()
        {
            byte[] data = new byte[5];
            int offset = 0;
            data[offset++] = (byte)(eeBusy ? 1 : 0);
            SifStateIo.WriteUInt32(data, ref offset, pendingQwc);
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;
            eeBusy = stateData[offset++] != 0;
            pendingQwc = SifStateIo.ReadUInt32(stateData, ref offset);
        }
    }
}
