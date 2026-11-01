using PX86;
using PX86.PS2Emulator.Memory;
using System;

using PX86.PS2Emulator.HWController.X86;
namespace PX86.PS2Emulator.HWController
{
    internal partial class Sif1
    {
        private readonly Sif sif;
        private readonly uint[] fifo = new uint[Sif.FIFO_SIZE];

        private int fifoHead;
        private int fifoTail;
        private int fifoCount;

        private bool eeBusy;
        private bool eeEnd;
        private bool eeStalled;
        private int eeCycles;

        private bool iopBusy;
        private bool iopEnd;
        private int iopCycles;
        private uint iopCounter;

        private uint lastIopPacketStart;
        private uint lastIopPacketWords;
        private bool lastIopTagIrq;

        private const int BIAS = 2;
        public Sif1(Sif sif)
        {
            this.sif = sif;
        }

        public void Reset()
        {
            fifoHead = fifoTail = fifoCount = 0;
            Array.Clear(fifo);
            eeBusy = eeEnd = eeStalled = false;
            iopBusy = iopEnd = false;
            eeCycles = iopCycles = 0;
            iopCounter = 0;
            lastIopPacketStart = lastIopPacketWords = 0;
            lastIopTagIrq = false;
        }


        public void StartEe(uint eeMadr, uint eeQwc, uint chcr)
        {
            RAM.HW_REGS[0xF240 >> 2] |= Sif.F240_SIF1_EE_BUSY;
            eeBusy = true;

            eeEnd = false;
            uint mode = (chcr >> 2) & 0x3u;
            if (mode == 1u && eeQwc > 0)
            {
                uint tagId = (chcr >> 28) & 0x7u;
                bool tagIrq = (chcr & 0x80000000u) != 0;
                bool tie = (chcr & (1u << 7)) != 0;

                if (tagId == Sif.TAG_REFE || tagId == Sif.TAG_END || (tagIrq && tie))
                    eeEnd = true;
            }

            RunHandshake();
        }

        public void ResumeEe()
        {
            RAM.HW_REGS[0xF240 >> 2] |= Sif.F240_SIF1_EE_BUSY;
            RunHandshake();
        }

        public void StartIop(uint iopMadr, uint bcr, uint chcr)
        {
            RAM.HW_REGS[0xF240 >> 2] |= Sif.F240_SIF1_IOP_BUSY;
            iopBusy = true;
            iopEnd = false;

            RunHandshake();
        }

        public void ResumeIop()
        {
            RAM.HW_REGS[0xF240 >> 2] |= Sif.F240_SIF1_IOP_BUSY;
            RunHandshake();
        }

        private void RunHandshake()
        {
            if (eeStalled && ShouldStallEeWrite())
                return;

            eeStalled = false;

            // Sif1Init(): cycle accumulators are per-pump.
            eeCycles = 0;
            iopCycles = 0;

            int busyCheck;
            do
            {
                busyCheck = 0;

                if (eeBusy && !eeStalled && Dmac.DeviceTransfersEnabled)
                {
                    if (CanEeProgress())
                    {
                        busyCheck++;
                        HandleEeTransfer();
                    }
                }

                if (iopBusy)
                {
                    if (fifoCount >= 4 || (iopEnd && iopCounter == 0))
                    {
                        busyCheck++;
                        HandleIopTransfer();
                    }
                }
            }
            while (busyCheck > 0);

            // Sif1End(): clear the transient SBUS busy bits (0x40 IOP, 0x4000 EE).
            RAM.HW_REGS[0xF240 >> 2] &= ~(Sif.F240_SIF1_EE_BUSY | Sif.F240_SIF1_IOP_BUSY);
        }

        private void HandleEeTransfer()
        {
            uint chcr = RAM.HW_REGS[Sif.SIF1_CHCR >> 2];
            if ((chcr & Dmac.CHCR_START) == 0)
            {
                eeEnd = false;
                eeBusy = false;
                return;
            }

            if (EeQwc() == 0)
            {
                uint mode = (chcr >> 2) & 0x3u;
                if (mode == 0u /* NORMAL */ || eeEnd)
                    EndEe();
                else
                    ProcessEeTag();
            }
            else
            {
                if (FifoFree() > 0)
                {
                    if (ShouldStallEeWrite())
                    {
                        Dmac.FireStallInterrupt();
                        eeStalled = true;
                        return;
                    }

                    WriteEeToFifo();
                }
            }
        }

        private bool ShouldStallEeWrite()
        {
            return Dmac.ShouldStallSif1(
                RAM.HW_REGS[Sif.SIF1_MADR >> 2],
                RAM.HW_REGS[Sif.SIF1_QWC >> 2],
                RAM.HW_REGS[Sif.SIF1_CHCR >> 2],
                FifoFree() >> 2);
        }

        private bool CanEeProgress()
        {
            uint qwc = EeQwc();
            if (qwc != 0)
                return FifoFree() > 0;

            uint chcr = RAM.HW_REGS[Sif.SIF1_CHCR >> 2];
            uint mode = (chcr >> 2) & 0x3u;
            if (mode == 0u || eeEnd)
                return true;

            bool tte = (chcr & (1u << 6)) != 0;
            return !tte || FifoFree() >= 2;
        }

        private void HandleIopTransfer()
        {
            if (iopCounter > 0)
            {
                if (fifoCount > 0)
                    WriteFifoToIop();
            }

            if (iopCounter == 0)
            {
                if (iopEnd)
                    EndIop();
                else if (fifoCount >= 4)
                    SifIopReadTag();
            }
        }

        private void EndEe()
        {
            eeEnd = false;
            eeBusy = false;
            if (eeCycles == 0)
                eeCycles = 1;

            Dmac.ScheduleCompleteStatic(6, Dmac.SIF1_COMPLETION_DELAY_TICKS);
        }

        private void EndIop()
        {
            iopEnd = false;
            iopBusy = false;
            if (iopCycles == 0)
                iopCycles = 1;

            Dmac_IOP.ScheduleCompleteStatic(10, Dmac_IOP.SIF1_COMPLETION_DELAY_TICKS);
        }

        private void ProcessEeTag()
        {
            uint tadr = RAM.HW_REGS[Sif.SIF1_TADR >> 2];

            if (!Dmac.TryResolveDeviceMemory(6, tadr & ~0xFu, out uint[]? memory, out uint offset, out _))
            {
                eeBusy = eeEnd = false;
                return;
            }
            uint tag0 = memory == null ? 0 : memory[offset >> 2];
            uint tag1 = memory == null ? 0 : memory[(offset + 4u) >> 2];

            uint id = (tag0 >> 28) & 0x7u;
            uint qwc = tag0 & 0xFFFFu;
            uint addr = tag1;

            uint chcr = RAM.HW_REGS[Sif.SIF1_CHCR >> 2];
            bool irq = (tag0 & 0x80000000u) != 0;
            bool tie = (chcr & (1u << 7)) != 0;
            bool tte = (chcr & (1u << 6)) != 0;

            RAM.HW_REGS[Sif.SIF1_CHCR >> 2] = (chcr & 0x0000FFFFu) | (tag0 & 0xFFFF0000u);

            uint nextTag = tadr + 16u;
            uint nextAfterPayload = nextTag + qwc * 16u;

            switch (id)
            {
                case Sif.TAG_REFE:
                    RAM.HW_REGS[Sif.SIF1_MADR >> 2] = addr;
                    RAM.HW_REGS[Sif.SIF1_TADR >> 2] = nextTag;
                    eeEnd = true;
                    break;

                case Sif.TAG_CNT:
                    // CNT payload is inline after the tag. Hardware exposes TADR as
                    // the current inline payload position while the transfer progresses;
                    // do not publish the end-of-payload address before those qwords move.
                    RAM.HW_REGS[Sif.SIF1_MADR >> 2] = nextTag;
                    RAM.HW_REGS[Sif.SIF1_TADR >> 2] = nextTag;
                    break;

                case Sif.TAG_NEXT:
                    RAM.HW_REGS[Sif.SIF1_MADR >> 2] = nextTag;
                    RAM.HW_REGS[Sif.SIF1_TADR >> 2] = addr;
                    break;

                case Sif.TAG_REF:
                case Sif.TAG_REFS:
                    RAM.HW_REGS[Sif.SIF1_MADR >> 2] = addr;
                    RAM.HW_REGS[Sif.SIF1_TADR >> 2] = nextTag;
                    break;

                case Sif.TAG_CALL:
                    PushAsr(nextAfterPayload);
                    RAM.HW_REGS[Sif.SIF1_MADR >> 2] = nextTag;
                    RAM.HW_REGS[Sif.SIF1_TADR >> 2] = addr;
                    break;

                case Sif.TAG_RET:
                    RAM.HW_REGS[Sif.SIF1_MADR >> 2] = nextTag;
                    RAM.HW_REGS[Sif.SIF1_TADR >> 2] = PopAsr(nextAfterPayload);
                    break;

                case Sif.TAG_END:
                    RAM.HW_REGS[Sif.SIF1_MADR >> 2] = nextTag;
                    eeEnd = true;
                    break;

                default:
                    RAM.HW_REGS[Sif.SIF1_MADR >> 2] = nextTag;
                    RAM.HW_REGS[Sif.SIF1_TADR >> 2] = nextTag;
                    break;
            }

            RAM.HW_REGS[Sif.SIF1_QWC >> 2] = qwc;

            if (tie && irq)
                eeEnd = true;

            if (tte)
            {
                Push(memory == null ? 0 : memory[(offset + 8u) >> 2]);
                Push(memory == null ? 0 : memory[(offset + 12u) >> 2]);
            }
        }

        private static uint GetAsp()
        {
            return (RAM.HW_REGS[Sif.SIF1_CHCR >> 2] >> 4) & 0x3u;
        }

        private static void SetAsp(uint asp)
        {
            uint chcr = RAM.HW_REGS[Sif.SIF1_CHCR >> 2];
            chcr = (chcr & ~(0x3u << 4)) | ((asp & 0x3u) << 4);
            RAM.HW_REGS[Sif.SIF1_CHCR >> 2] = chcr;
        }

        private static void PushAsr(uint value)
        {
            uint asp = GetAsp();

            if (asp == 0)
            {
                RAM.HW_REGS[(Sif.SIF1_CHCR + 0x40) >> 2] = value; // ASR0
                SetAsp(1);
                return;
            }

            RAM.HW_REGS[(Sif.SIF1_CHCR + 0x50) >> 2] = value; // ASR1
            SetAsp(2);
        }

        private static uint PopAsr(uint fallback)
        {
            uint asp = GetAsp();

            if (asp == 0)
                return fallback;

            if (asp == 1)
            {
                SetAsp(0);
                return RAM.HW_REGS[(Sif.SIF1_CHCR + 0x40) >> 2]; // ASR0
            }

            SetAsp(1);
            return RAM.HW_REGS[(Sif.SIF1_CHCR + 0x50) >> 2]; // ASR1
        }

        private void WriteEeToFifo()
        {
            uint qwc = RAM.HW_REGS[Sif.SIF1_QWC >> 2];

            int writeQwc = Math.Min((int)qwc, FifoFree() >> 2);
            if (writeQwc <= 0)
                return;

            uint madr = RAM.HW_REGS[Sif.SIF1_MADR >> 2];
            int writeWords = writeQwc << 2;

            writeQwc = PushWordsFromEe(madr, writeWords) >> 2;

            uint newMadr = madr + (uint)(writeQwc << 4);
            RAM.HW_REGS[Sif.SIF1_MADR >> 2] = newMadr;
            RAM.HW_REGS[Sif.SIF1_QWC >> 2] = qwc - (uint)writeQwc;

            // For CNT source-chain tags TADR tracks the inline payload as it is
            // actually accepted. Other tag types retain their tag-selected TADR.
            uint activeTagId = (RAM.HW_REGS[Sif.SIF1_CHCR >> 2] >> 28) & 0x7u;
            if (activeTagId == Sif.TAG_CNT)
                RAM.HW_REGS[Sif.SIF1_TADR >> 2] = newMadr;

            eeCycles += writeQwc; // diagnostic/accounting only; completion remains next-tick
        }

        private int PushWordsFromEe(uint sourceAddress, int wordCount)
        {
            uint sourceByte = sourceAddress;
            int remaining = wordCount;

            while (remaining > 0)
            {
                int fifoWords = Math.Min(remaining, Sif.FIFO_SIZE - fifoTail);
                if (!Dmac.TryResolveDeviceMemory(6, sourceByte, out uint[]? memory, out uint offset, out uint available))
                {
                    eeBusy = eeEnd = false;
                    break;
                }
                int chunkWords = Math.Min(fifoWords, (int)(available >> 2));
                uint bytes = (uint)chunkWords << 2;

                if (memory == null)
                    Array.Clear(fifo, fifoTail, chunkWords);
                else
                    NativeHelpers.CopyUnmanaged(memory, offset, fifo, (uint)fifoTail << 2, bytes);

                fifoTail = (fifoTail + chunkWords) & (Sif.FIFO_SIZE - 1);
                fifoCount += chunkWords;
                remaining -= chunkWords;
                sourceByte += bytes;
            }
            return wordCount - remaining;
        }

        private void PopWordsToIop(uint destinationAddress, int wordCount)
        {
            uint destinationByte = destinationAddress & 0x001FFFFFu;
            int remaining = wordCount;

            while (remaining > 0)
            {
                int fifoWords = Math.Min(remaining, Sif.FIFO_SIZE - fifoHead);
                int ramWords = Math.Min(fifoWords, (int)((0x00200000u - destinationByte) >> 2));
                int chunkWords = ramWords > 0 ? ramWords : fifoWords;
                uint bytes = (uint)chunkWords << 2;

                NativeHelpers.CopyUnmanaged(
                    fifo,
                    (uint)fifoHead << 2,
                    RAM.IOP,
                    destinationByte,
                    bytes);

                fifoHead = (fifoHead + chunkWords) & (Sif.FIFO_SIZE - 1);
                fifoCount -= chunkWords;
                remaining -= chunkWords;
                destinationByte = (destinationByte + bytes) & 0x001FFFFFu;
            }

            Sif.InvalidateIopRange(destinationAddress, (uint)wordCount << 2);
        }

        private void SifIopReadTag()
        {
            uint tag0 = Pop();
            uint tag1 = Pop();
            _ = Pop();
            _ = Pop();

            uint newMadr = tag0 & 0x00FFFFFFu;
            uint wordCount = tag1 & 0x000FFFFCu;
            bool irq = (tag0 & 0x80000000u) != 0;
            bool tagEnd = (tag0 & 0x40000000u) != 0;
            bool end = irq || tagEnd; 


            lastIopPacketStart = newMadr;
            lastIopPacketWords = wordCount;
            lastIopTagIrq = irq;

            RAM.IOP_HW_REGS[Sif.DMA10_MADR >> 2] = newMadr;
            iopCounter = wordCount;

            if (end)
                iopEnd = true;
        }

        private void WriteFifoToIop()
        {
            uint madr = RAM.IOP_HW_REGS[Sif.DMA10_MADR >> 2];

            int readSize = Math.Min((int)iopCounter, fifoCount);
            if (readSize <= 0)
                return;

            PopWordsToIop(madr, readSize);
            madr += (uint)readSize << 2;

            RAM.IOP_HW_REGS[Sif.DMA10_MADR >> 2] = madr & 0x001FFFFFu;
            iopCycles += readSize >> 2; 
            iopCounter -= (uint)readSize;


            if (iopCounter != 0)
                return;

            // Debug observation only (RPC tee): the IOP-side command/data packet has
            // fully landed. This does not affect emulation state.
            uint cmd = RAM.IOP[((lastIopPacketStart + 0x08u) & 0x001FFFFFu) >> 2];


            if (IsSifCommandPacket(cmd))
                sif.Rpc.QueueEeToIopPacket(lastIopPacketStart, lastIopPacketWords * 4u);
            else
                sif.Rpc.QueueEeToIopData(lastIopPacketStart, lastIopPacketWords * 4u);

            lastIopTagIrq = false;
        }

        private static bool IsSifCommandPacket(uint cmd)
        {
            return cmd is 0x80000000u
                or 0x80000001u
                or 0x80000002u
                or 0x80000003u
                or 0x80000008u
                or 0x80000009u
                or 0x8000000Au
                or 0x8000000Cu;
        }

        private void Push(uint value)
        {
            fifo[fifoTail] = value;
            fifoTail = (fifoTail + 1) % Sif.FIFO_SIZE;
            fifoCount++;
        }

        private uint Pop()
        {
            uint value = fifo[fifoHead];
            fifoHead = (fifoHead + 1) % Sif.FIFO_SIZE;
            fifoCount--;
            return value;
        }

        private int FifoFree() => Sif.FIFO_SIZE - fifoCount;

        internal bool EeEndpointBusy => eeBusy;
        internal bool IopEndpointBusy => iopBusy;
        internal int BufferedWords => fifoCount;

        private uint EeQwc() => RAM.HW_REGS[Sif.SIF1_QWC >> 2];

    }
}
