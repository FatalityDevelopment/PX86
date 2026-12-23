using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Sif
    {
        public readonly HWController hw;

        public static Sif instance;



        internal readonly Sif0 Sif0;
        internal readonly Sif1 Sif1;
        internal readonly Sif2 Sif2;
        internal readonly SifRpc Rpc;
        private readonly uint[] sregs = new uint[32];

        internal const uint DMAC_STAT = 0xE010;
        internal const uint DMA_STR = 0x01000000;

        internal const uint SIF0_CHCR = 0xC000;
        internal const uint SIF0_MADR = 0xC010;
        internal const uint SIF0_QWC = 0xC020;
        internal const uint SIF0_TADR = 0xC030;
        internal const uint SIF1_CHCR = 0xC400;
        internal const uint SIF1_MADR = 0xC410;
        internal const uint SIF1_QWC = 0xC420;
        internal const uint SIF1_TADR = 0xC430;
        internal const uint SIF2_CHCR = 0xC800;
        internal const uint SIF2_MADR = 0xC810;
        internal const uint SIF2_QWC = 0xC820;
        internal const uint SIF2_TADR = 0xC830;

        internal const uint DMA9_MADR = 0x520;
        internal const uint DMA9_TADR = 0x52C;
        internal const uint DMA10_MADR = 0x530;

        internal const uint F240_SIF0_EE_BUSY = 0x2000;
        internal const uint F240_SIF0_IOP_BUSY = 0x0020;
        internal const uint F240_SIF1_EE_BUSY = 0x4000;
        internal const uint F240_SIF1_IOP_BUSY = 0x0040;

        internal const uint TAG_CNTS = 0;
        internal const uint TAG_REFE = 0;
        internal const uint TAG_CNT = 1;
        internal const uint TAG_NEXT = 2;
        internal const uint TAG_REF = 3;
        internal const uint TAG_REFS = 4;
        internal const uint TAG_CALL = 5;
        internal const uint TAG_RET = 6;
        internal const uint TAG_END = 7;

        internal const int FIFO_SIZE = 128;

        public Sif(HWController HW)
        {
            hw = HW;
            instance = this;
            Rpc = new SifRpc(this);
            Sif0 = new Sif0(this);
            Sif1 = new Sif1(this);
            Sif2 = new Sif2(this);
        }

        public void Reset()
        {
            Array.Clear(sregs);
            Sif0.Reset();
            Sif1.Reset();
            Sif2.Reset();
            Rpc.Reset();
        }

        internal static uint ReadFromEE(uint addr)
        {
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.EE + (addr & 0x01FFFFFC), 4, false);
            return RAM.EE[(addr & 0x01FFFFFF) >> 2];
        }
        internal static void WriteToEE(uint addr, uint value, [System.Runtime.CompilerServices.CallerFilePath] string file = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.EE + (addr & 0x01FFFFFC), 4, true);
            RAM.EE[(addr & 0x01FFFFFF) >> 2] = value;
            InvalidateEeRange(addr, 4);
            DmaTrace.Record(addr, 4, value, DmaTrace.SrcWord, file, line);
            DmaTrace.NoteWord(RAM.EE, addr & 0x01FFFFFF, 4, value, file, line);
        }
        internal static void InvalidateEeRange(uint addr, uint byteCount)
        {
            if (byteCount == 0)
                return;

            const uint ramBytes = 0x02000000u;
            uint startByte = addr & (ramBytes - 1u);
            uint firstBytes = Math.Min(byteCount, ramBytes - startByte);
            uint startWord = (startByte >> 2);
            uint lastWord = (startByte + firstBytes - 1u) >> 2;
            PX86.PS2Emulator.HWController.X86.NativeHelpers.InvalidateEeRam(startWord, lastWord - startWord + 1u);

            uint remaining = byteCount - firstBytes;
            if (remaining != 0)
                PX86.PS2Emulator.HWController.X86.NativeHelpers.InvalidateEeRam(0u, (remaining + 3u) >> 2);
        }

        internal static uint ReadFromIOP(uint addr)
        {
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + (addr & 0x001FFFFC), 4, false);
            return RAM.IOP[(addr & 0x001FFFFF) >> 2];
        }
        internal static void WriteToIOP(uint addr, uint value, [System.Runtime.CompilerServices.CallerFilePath] string file = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            uint masked = addr & 0x001FFFFF;
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + (masked & ~3u), 4, true);
            RAM.IOP[masked >> 2] = value;
            InvalidateIopRange(masked, 4);
            DmaTrace.NoteWord(RAM.IOP, masked, 4, value, file, line);
        }
        internal static unsafe void InvalidateIopRange(uint addr, uint byteCount)
        {
            if (byteCount == 0)
                return;
            IopInvalidateNative.Build(instance.hw.iop);
            IopInvalidateNative.Invalidate(addr, byteCount);
        }

        internal void SetSReg(uint index, uint value)
        {
            index &= 31u;
            sregs[index] = value;

            uint cmdData = RAM.HW_REGS[0xF200 >> 2] & 0x01FFFFFFu;
            if (cmdData == 0 || cmdData > 0x01FFFFE0u)
                return;

            global::PX86.PS2Emulator.GS.PS2Vulkan.FinishDownloads();
            uint sregsPtr = RAM.EE[((cmdData + 0x1Cu) & 0x01FFFFFFu) >> 2] & 0x01FFFFFFu;
            if (sregsPtr == 0 || sregsPtr > 0x01FFFF80u)
                return;

            int pAddrIndex = (int)(((sregsPtr + index * 4u) & 0x01FFFFFFu) >> 2);
            RAM.EE[pAddrIndex] = value;
            PX86.PS2Emulator.HWController.X86.NativeHelpers.InvalidateEeRam((uint)pAddrIndex, 1u);
        }

        internal uint GetSReg(uint index)
        {
            return sregs[index & 31u];
        }

        internal static uint DecodeIopBcrWords(uint bcr)
        {
            uint blockSize = bcr & 0xFFFF;
            uint blockCount = (bcr >> 16) & 0xFFFF;
            if (blockSize == 0) return 0;
            if (blockCount == 0) return blockSize;
            return blockSize * blockCount;
        }

        public static uint ReadEeRegister32(uint pAddr)
        {
            switch (pAddr & 0xFFFFu)
            {
                case 0xF200: // SIF_MSCOM
                case 0xF210: // SIF_SMCOM
                case 0xF220: // SIF_MSFLG
                case 0xF230: // SIF_SMFLG
                case 0xF260:
                    return RAM.HW_REGS[(pAddr & 0xFFFFu) >> 2];

                case 0xF240: // SIF_CTRL / SBUS_F240
                    return RAM.HW_REGS[0xF240 >> 2] | 0xF0000102u;

                default:
                    return RAM.HW_REGS[(pAddr & 0xFFFFu) >> 2];
            }
        }

        public static void WriteEeRegister32(uint pAddr, uint value)
        {
            uint off = pAddr & 0xFFFFu;
            uint index = off >> 2;

            switch (off)
            {
                case 0xF200: // SIF_MSCOM
                case 0xF260:
                    RAM.HW_REGS[index] = value;
                    return;

                case 0xF220: // SIF_MSFLG: EE sets bits visible to IOP
                    RAM.HW_REGS[index] |= value;
                    return;

                case 0xF230: // SIF_SMFLG: EE clears IOP->EE bits
                    RAM.HW_REGS[index] &= ~value;
                    return;

                case 0xF240: // SIF_CTRL / SBUS_F240
                    if ((value & (1u << 18)) != 0)
                        IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.GPU);

                    if ((value & (1u << 19)) != 0)
                        ConsoleOutput.PrintLine(ConsoleColor.White, "Attempting to enter ps1 mode?");

                    if ((value & 0x100u) == 0)
                        RAM.HW_REGS[index] &= ~0x100u;
                    else
                        RAM.HW_REGS[index] |= 0x100u;
                    return;

                default:
                    RAM.HW_REGS[index] = value;
                    return;
            }
        }

        public static uint ReadIopSbus32(uint pAddr)
        {
            switch (pAddr & 0xFFFFu)
            {
                case 0x0000: return RAM.HW_REGS[0xF200 >> 2];
                case 0x0010: return RAM.HW_REGS[0xF210 >> 2];
                case 0x0020: return RAM.HW_REGS[0xF220 >> 2];
                case 0x0030: return RAM.HW_REGS[0xF230 >> 2];
                case 0x0040: return RAM.HW_REGS[0xF240 >> 2] | 0xF0000002u;
                case 0x0060: return RAM.HW_REGS[0xF260 >> 2];
                default: return RAM.IOP_HW_REGS[(pAddr & 0xFFFFu) >> 2];
            }
        }

        public static ushort ReadIopSbus16(uint pAddr)
        {
            uint v = ReadIopSbus32(pAddr & ~3u);
            int shift = (int)((pAddr & 2u) * 8u);
            return (ushort)(v >> shift);
        }

        public static void WriteIopSbus32(uint pAddr, uint value)
        {
            switch (pAddr & 0xFFFFu)
            {
                case 0x0000: // SIF_MSCOM
                    RAM.HW_REGS[0xF200 >> 2] = value;
                    RAM.IOP_HW_REGS[0x0000 >> 2] = value;
                    return;

                case 0x0010: // SIF_SMCOM
                    RAM.HW_REGS[0xF210 >> 2] = value;
                    RAM.IOP_HW_REGS[0x0010 >> 2] = value;
                    return;

                case 0x0020: // SIF_MSFLG: IOP clears EE->IOP bits
                    RAM.HW_REGS[0xF220 >> 2] &= ~value;
                    RAM.IOP_HW_REGS[0x0020 >> 2] = RAM.HW_REGS[0xF220 >> 2];
                    return;

                case 0x0030: // SIF_SMFLG: IOP sets IOP->EE bits
                    RAM.HW_REGS[0xF230 >> 2] |= value;
                    RAM.IOP_HW_REGS[0x0030 >> 2] = RAM.HW_REGS[0xF230 >> 2];
                    return;

                case 0x0040: // SIF_CTRL / SBUS_F240
                    {
                        uint temp = value & 0xF0u;

                        if (((value & 0x20u) != 0) || ((value & 0x80u) != 0))
                        {
                            RAM.HW_REGS[0xF240 >> 2] &= ~0xF000u;
                            RAM.HW_REGS[0xF240 >> 2] |= 0x2000u;
                        }

                        if ((RAM.HW_REGS[0xF240 >> 2] & temp) != 0)
                            RAM.HW_REGS[0xF240 >> 2] &= ~temp;
                        else
                            RAM.HW_REGS[0xF240 >> 2] |= temp;

                        RAM.IOP_HW_REGS[0x0040 >> 2] = RAM.HW_REGS[0xF240 >> 2];
                        return;
                    }

                case 0x0060:
                    RAM.HW_REGS[0xF260 >> 2] = value;
                    RAM.IOP_HW_REGS[0x0060 >> 2] = value;
                    return;

                default:
                    RAM.IOP_HW_REGS[(pAddr & 0xFFFFu) >> 2] = value;
                    return;
            }
        }

        public static void WriteIopSbus16(uint pAddr, ushort value)
        {
            uint aligned = pAddr & ~3u;
            uint current = ReadIopSbus32(aligned);
            int shift = (int)((pAddr & 2u) * 8u);
            uint mask = 0xFFFFu << shift;
            uint next = (current & ~mask) | ((uint)value << shift);
            WriteIopSbus32(aligned, next);
        }

    }
}
