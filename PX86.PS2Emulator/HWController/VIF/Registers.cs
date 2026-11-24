using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Runtime.CompilerServices;


namespace PX86.PS2Emulator.HWController
{
    internal sealed partial class Vif
    {
        // STAT and the RAM.HW_REGS mirror of both units, brought up to date for a reader
        // of the mirror itself (a quadword load, the direct-storage load forms, a savestate).
        internal static void FlushMirror()
        {
            Vif v = instance;
            if (v == null)
                return;
            v.vif0.FlushCommit();
            v.vif1.FlushCommit();
        }

        // The same for an EE hardware-window offset, when it falls in VIF0/VIF1's registers.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void FlushMirrorAt(uint hwOffset)
        {
            if ((hwOffset & 0xFFFFu) - 0x3800u < 0x600u)
                FlushMirror();
        }

        public static uint Read32(uint offset)
        {
            return instance?.ReadRegister(offset) ?? 0u;
        }

        public static void Read128(uint offset, out ulong lo, out ulong hi)
        {
            if (instance == null)
            {
                lo = 0;
                hi = 0;
                return;
            }

            instance.ReadRegister128(offset, out lo, out hi);
        }

        public static void Write8(uint offset, byte value)
        {
            instance?.WriteRegister8(offset, value);
        }

        public static void Write16(uint offset, ushort value)
        {
            instance?.WriteRegister16(offset, value);
        }

        public static void Write32(uint offset, uint value)
        {
            instance?.WriteRegister(offset, value);
        }

        public static void Write64(uint offset, ulong value)
        {
            instance?.WriteRegister64(offset, value);
        }

        public static void Write128(uint offset, ulong lo, ulong hi)
        {
            instance?.WriteRegister128(offset, lo, hi);
        }

        public uint ReadRegister(uint offset)
        {
            offset &= 0xFFFFu;



            if (IsVif0Reg(offset))
            {
                return vif0.Read32(offset - VIF0_BASE);
            }
            if (IsVif1Reg(offset))
            {
                return vif1.Read32(offset - VIF1_BASE);
            }

            uint value = RAM.HW_REGS[offset >> 2];
            return value;
        }

        public void ReadRegister128(uint offset, out ulong lo, out ulong hi)
        {
            offset &= 0xFFFFu;

            lo = 0;
            hi = 0;

            if (offset >= VIF1_FIFO && offset < VIF1_FIFO + 0x10)
                vif1.ReadFifo128(out lo, out hi);
        }

        public void WriteRegister8(uint offset, byte value)
        {
            offset &= 0xFFFFu;

            if (IsFifo(offset))
                return;

            uint aligned = offset & ~3u;
            int shift = (int)((offset & 3u) * 8u);
            uint old = ReadRegister(aligned);
            uint next = (old & ~(0xFFu << shift)) | ((uint)value << shift);
            WriteRegister(aligned, next);
        }

        public void WriteRegister16(uint offset, ushort value)
        {
            offset &= 0xFFFFu;

            if (IsFifo(offset))
                return;

            uint aligned = offset & ~3u;
            int shift = (int)((offset & 2u) * 8u);
            uint old = ReadRegister(aligned);
            uint next = (old & ~(0xFFFFu << shift)) | ((uint)value << shift);
            WriteRegister(aligned, next);
        }

        public void WriteRegister(uint offset, uint value)
        {
            offset &= 0xFFFFu;

            if (IsVif0Reg(offset)) { vif0.Write32(offset - VIF0_BASE, value); return; }
            if (IsVif1Reg(offset)) { vif1.Write32(offset - VIF1_BASE, value); return; }

            // FIFO should usually be written 128-bit, but accept 32-bit as one word of a qword stream.
            if (offset >= VIF0_FIFO && offset < VIF0_FIFO + 0x10) { vif0.WriteFifoWord(value); return; }
            if (offset >= VIF1_FIFO && offset < VIF1_FIFO + 0x10) { vif1.WriteFifoWord(value); return; }

            RAM.HW_REGS[offset >> 2] = value;
        }

        public void WriteRegister64(uint offset, ulong value)
        {
            offset &= 0xFFFFu;

            uint lo = (uint)value;
            uint hi = (uint)(value >> 32);

            if (offset >= VIF0_FIFO && offset < VIF0_FIFO + 0x10)
            {
                vif0.WriteFifoWords(lo, hi);
                return;
            }

            if (offset >= VIF1_FIFO && offset < VIF1_FIFO + 0x10)
            {
                vif1.WriteFifoWords(lo, hi);
                return;
            }

            WriteRegister(offset + 0, lo);
            WriteRegister(offset + 4, hi);
        }

        public void WriteRegister128(uint offset, ulong lo, ulong hi)
        {
            offset &= 0xFFFFu;

            uint w0 = (uint)lo;
            uint w1 = (uint)(lo >> 32);
            uint w2 = (uint)hi;
            uint w3 = (uint)(hi >> 32);

            if (offset >= VIF0_FIFO && offset < VIF0_FIFO + 0x10)
            {
                vif0.WriteFifo128(w0, w1, w2, w3);
                return;
            }

            if (offset >= VIF1_FIFO && offset < VIF1_FIFO + 0x10)
            {
                vif1.WriteFifo128(w0, w1, w2, w3);
                return;
            }

            WriteRegister(offset + 0x00, w0);
            WriteRegister(offset + 0x04, w1);
            WriteRegister(offset + 0x08, w2);
            WriteRegister(offset + 0x0C, w3);
        }

        private static bool IsVif0Reg(uint offset) => offset >= VIF0_BASE && offset < VIF0_BASE + 0x180;
        private static bool IsVif1Reg(uint offset) => offset >= VIF1_BASE && offset < VIF1_BASE + 0x180;
        private static bool IsFifo(uint offset) =>
            (offset >= VIF0_FIFO && offset < VIF0_FIFO + 0x10) ||
            (offset >= VIF1_FIFO && offset < VIF1_FIFO + 0x10);
    }
}
