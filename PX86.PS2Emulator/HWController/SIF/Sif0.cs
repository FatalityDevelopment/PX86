using PX86;
using PX86.PS2Emulator.Memory;
using System;

using PX86.PS2Emulator.HWController.X86;
namespace PX86.PS2Emulator.HWController
{
    internal partial class Sif0
    {
        private readonly Sif sif;
        private readonly uint[] fifo = new uint[Sif.FIFO_SIZE];
        private readonly uint[] junk = new uint[4];

        private int fifoHead;
        private int fifoTail;
        private int fifoCount;

        private bool eeBusy;
        private bool eeEnd;
        private int eeCycles;

        private bool iopBusy;
        private bool iopEnd;
        private int iopCycles;
        private uint iopCounter;
        private uint iopWriteJunk;

        // RPC/debug observation of the EE destination packet currently being filled.
        private uint eePacketStart;
        private uint eePacketWords;

        private const int BIAS = 2;
        public Sif0(Sif sif)
        {
            this.sif = sif;
        }

        public void Reset()
        {
            // Retain FIFO storage; discard both halves of an incomplete handshake.
            fifoHead = fifoTail = fifoCount = 0;
            Array.Clear(fifo);
            Array.Clear(junk);
            eeBusy = eeEnd = iopBusy = iopEnd = false;
            eeCycles = iopCycles = 0;
            iopCounter = iopWriteJunk = 0;
            eePacketStart = eePacketWords = 0;
        }

        public void StartEe(uint eeMadr, uint eeQwc, uint chcr)
        {
            RAM.HW_REGS[0xF240 >> 2] |= Sif.F240_SIF0_EE_BUSY;
            eeBusy = true;
            eeEnd = false;
            RunHandshake();
        }

        public void ResumeEe()
        {
            RAM.HW_REGS[0xF240 >> 2] |= Sif.F240_SIF0_EE_BUSY;
            RunHandshake();
        }

        public void StartIop(uint iopMadr, uint bcr, uint chcr)
        {
            RAM.HW_REGS[0xF240 >> 2] |= Sif.F240_SIF0_IOP_BUSY;
            iopBusy = true;
            iopEnd = false;
            RunHandshake();
        }

        public void ResumeIop()
        {
            RAM.HW_REGS[0xF240 >> 2] |= Sif.F240_SIF0_IOP_BUSY;
            RunHandshake();
        }

        private void RunHandshake()
        {
            eeCycles = 0;
            iopCycles = 0;

            int busyCheck;
            do
            {
                busyCheck = 0;

                if (iopCounter == 0 && iopWriteJunk != 0 && FifoFree() >= (int)iopWriteJunk)
                {
                    WriteJunk(iopWriteJunk);
                    iopWriteJunk = 0;
                }

                if (iopBusy)
                {
                    if (FifoFree() > 0 || (iopEnd && iopCounter == 0))
                    {
                        busyCheck++;
                        HandleIopTransfer();
                    }
                }

                if (eeBusy && Dmac.DeviceTransfersEnabled)
                {
                    uint eeQwc = EeQwc();
                    uint eeChcr = RAM.HW_REGS[Sif.SIF0_CHCR >> 2];
                    uint eeMode = (eeChcr >> 2) & 0x3u;
                    bool zeroLengthTerminal = eeQwc == 0 && (eeMode == 0u || eeEnd);

                    if (fifoCount >= 4 || zeroLengthTerminal)
                    {
                        busyCheck++;
                        HandleEeTransfer();
                    }
                }
            }
            while (busyCheck > 0);

            // Sif0End(): clear the transient SBUS busy bits (0x20 IOP, 0x2000 EE).
            RAM.HW_REGS[0xF240 >> 2] &= ~(Sif.F240_SIF0_EE_BUSY | Sif.F240_SIF0_IOP_BUSY);
        }

        private void HandleIopTransfer()
        {
            if (iopCounter == 0)
            {
                if (iopEnd)
                    EndIop();
                else
                    ProcessIopTag();
            }
            else
            {
                if (FifoFree() > 0)
                    WriteIopToFifo();
            }
        }

        private void HandleEeTransfer()
        {
            uint chcr = RAM.HW_REGS[Sif.SIF0_CHCR >> 2];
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
                else if (fifoCount >= 4)
                    ProcessEeTag();
            }

            if (EeQwc() > 0)
            {
                if (fifoCount >= 4)
                    WriteFifoToEe();
            }
        }

        private void EndEe()
        {
            eeEnd = false;
            eeBusy = false;
            if (eeCycles == 0)
                eeCycles = 1;

            Dmac.ScheduleCompleteStatic(5, Dmac.SIF0_COMPLETION_DELAY_TICKS);
        }

        private void EndIop()
        {
            iopEnd = false;
            iopBusy = false;
            if (iopCycles == 0)
                iopCycles = 1;

            Dmac_IOP.ScheduleCompleteStatic(9, Dmac_IOP.SIF0_COMPLETION_DELAY_TICKS);
        }

        private void ProcessIopTag()
        {
            uint tadr = RAM.IOP_HW_REGS[Sif.DMA9_TADR >> 2];

            uint data = Sif.ReadFromIOP(tadr + 0);  // sif0data: madr + stop bits
            uint words = Sif.ReadFromIOP(tadr + 4); // sif0words

            Push(Sif.ReadFromIOP(tadr + 8));
            Push(Sif.ReadFromIOP(tadr + 12));
            Push(Sif.ReadFromIOP(tadr + 16));
            Push(Sif.ReadFromIOP(tadr + 20));

            RAM.IOP_HW_REGS[Sif.DMA9_TADR >> 2] = tadr + 16u;
            RAM.IOP_HW_REGS[Sif.DMA9_MADR >> 2] = data & 0x00FFFFFFu;

            iopCounter = words & 0x000FFFFFu;
            iopWriteJunk = (iopCounter & 0x3u) != 0 ? 4u - (iopCounter & 0x3u) : 0u;

            bool irq = (data & 0x40000000u) != 0;
            bool eot = (data & 0x80000000u) != 0;
            if (irq || eot)
                iopEnd = true;

        }

        private void WriteIopToFifo()
        {
            uint madr = RAM.IOP_HW_REGS[Sif.DMA9_MADR >> 2];

            int writeSize = Math.Min((int)iopCounter, FifoFree());
            if (writeSize <= 0)
                return;

            PushWordsFromIop(madr, writeSize);

            RAM.IOP_HW_REGS[Sif.DMA9_MADR >> 2] = madr + (uint)(writeSize * 4);
            iopCycles += writeSize;
            iopCounter -= (uint)writeSize;
        }

        // Content-integrity check: a running checksum of every word as it enters the
        // FIFO from IOP RAM and again as it leaves toward EE RAM. Since the FIFO is
        private void PushWordsFromIop(uint sourceAddress, int wordCount)
        {
            uint sourceByte = sourceAddress & 0x001FFFFFu;
            int remaining = wordCount;

            while (remaining > 0)
            {
                int fifoWords = Math.Min(remaining, Sif.FIFO_SIZE - fifoTail);
                int ramWords = Math.Min(fifoWords, (int)((0x00200000u - sourceByte) >> 2));
                int chunkWords = ramWords > 0 ? ramWords : fifoWords;
                uint bytes = (uint)chunkWords << 2;

                NativeHelpers.CopyUnmanaged(
                    RAM.IOP,
                    sourceByte,
                    fifo,
                    (uint)fifoTail << 2,
                    bytes);

                fifoTail = (fifoTail + chunkWords) & (Sif.FIFO_SIZE - 1);
                fifoCount += chunkWords;
                remaining -= chunkWords;
                sourceByte = (sourceByte + bytes) & 0x001FFFFFu;
            }
        }

        private int PopWordsToEe(uint destinationAddress, int wordCount)
        {
            uint destinationByte = destinationAddress;
            int remaining = wordCount;

            while (remaining > 0)
            {
                int fifoWords = Math.Min(remaining, Sif.FIFO_SIZE - fifoHead);
                if (!Dmac.TryResolveDeviceMemory(5, destinationByte, out uint[]? memory, out uint offset, out uint available))
                {
                    eeBusy = eeEnd = false;
                    break;
                }
                int chunkWords = Math.Min(fifoWords, (int)(available >> 2));
                uint bytes = (uint)chunkWords << 2;

                if (memory != null)
                {
                    if (ReferenceEquals(memory, RAM.EE))
                        NativeHelpers.CopyUnmanagedToEeRam(fifo, (uint)fifoHead << 2, offset, bytes);
                    else
                        NativeHelpers.CopyUnmanaged(fifo, (uint)fifoHead << 2, memory, offset, bytes);
                }

                fifoHead = (fifoHead + chunkWords) & (Sif.FIFO_SIZE - 1);
                fifoCount -= chunkWords;
                remaining -= chunkWords;
                destinationByte += bytes;
            }
            return wordCount - remaining;
        }

        private void WriteJunk(uint words)
        {
            if (words == 0)
                return;

            int transferredWords = 4 - (int)words;
            int prevQwPos = (fifoTail - (4 + transferredWords)) & (Sif.FIFO_SIZE - 1);

            for (int i = 0; i < 4; i++)
                junk[i] = fifo[(prevQwPos + i) & (Sif.FIFO_SIZE - 1)];

            int firstWords = Math.Min(Sif.FIFO_SIZE - fifoTail, (int)words);
            int secondWords = (int)words - firstWords;

            for (int i = 0; i < firstWords; i++)
                Push(junk[4 - firstWords + i]);

            for (int i = 0; i < secondWords; i++)
                Push(junk[firstWords + i]);
        }

        private void ProcessEeTag()
        {
            uint tag0 = Pop();
            uint tag1 = Pop();
            _ = Pop();
            _ = Pop();

            uint qwc = tag0 & 0xFFFFu;
            uint id = (tag0 >> 28) & 0x7u;
            bool irq = (tag0 & 0x80000000u) != 0;

            uint chcr = RAM.HW_REGS[Sif.SIF0_CHCR >> 2];
            bool tie = (chcr & (1u << 7)) != 0;

            uint madr = tag1;

            // Latch the consumed tag's upper half into CHCR.TAG, keep low control bits.
            RAM.HW_REGS[Sif.SIF0_CHCR >> 2] = (chcr & 0x0000FFFFu) | (tag0 & 0xFFFF0000u);
            RAM.HW_REGS[Sif.SIF0_MADR >> 2] = madr;
            RAM.HW_REGS[Sif.SIF0_QWC >> 2] = qwc;

            eePacketStart = madr;
            eePacketWords = qwc * 4u;

            if (tie && irq)
                eeEnd = true;
            switch (id)
            {
                case Sif.TAG_CNTS:
                    if (((RAM.HW_REGS[0xE000 >> 2] >> 4) & 0x3u) == 1u)
                    {
                        RAM.HW_REGS[0xE060 >> 2] = madr;
                        Dmac.NotifyStallSourceProgress();
                    }
                    break;

                case Sif.TAG_END:
                    eeEnd = true;
                    break;
            }
        }

        private void WriteFifoToEe()
        {
            uint madr = RAM.HW_REGS[Sif.SIF0_MADR >> 2];
            uint qwc = RAM.HW_REGS[Sif.SIF0_QWC >> 2];

            int readQwc = Math.Min((int)qwc, fifoCount >> 2);
            if (readQwc <= 0)
                return;

            int readWords = readQwc << 2;
            readQwc = PopWordsToEe(madr, readWords) >> 2;

            RAM.HW_REGS[Sif.SIF0_MADR >> 2] = madr + (uint)(readQwc << 4);
            RAM.HW_REGS[Sif.SIF0_QWC >> 2] = qwc - (uint)readQwc;
            eeCycles += readQwc;

            if ((RAM.HW_REGS[Sif.SIF0_CHCR >> 2] & Dmac.CHCR_START) == 0)
                return;

            if (RAM.HW_REGS[Sif.SIF0_QWC >> 2] == 0)
            {
                uint dCtrl = RAM.HW_REGS[0xE000 >> 2];
                uint sts = (dCtrl >> 4) & 0x3u;
                uint chcr = RAM.HW_REGS[Sif.SIF0_CHCR >> 2];
                uint mode = (chcr >> 2) & 0x3u;
                uint tagId = (chcr >> 28) & 0x7u;

                if (sts == 1u && (mode == 0u || tagId == Sif.TAG_CNTS))
                {
                    RAM.HW_REGS[0xE060 >> 2] = RAM.HW_REGS[Sif.SIF0_MADR >> 2];
                    Dmac.NotifyStallSourceProgress();
                }
            }

            // Once the whole EE destination packet has landed, tee it to the RPC logger.
            if (RAM.HW_REGS[Sif.SIF0_QWC >> 2] == 0 && eePacketWords != 0 &&
                (eePacketStart & 0x80000000u) == 0 &&
                (ulong)(eePacketStart & 0x1FFFFFFFu) + eePacketWords * 4ul <= 0x02000000u)
            {
                uint packetBytes = eePacketWords * 4u;

                uint cmd = RAM.EE[((eePacketStart + 0x08u) & 0x01FFFFFFu) >> 2];

                if (IsSifCommandPacket(cmd))
                    sif.Rpc.QueueIopToEePacket(eePacketStart, packetBytes);
                else
                    sif.Rpc.QueueIopToEeData(eePacketStart, packetBytes);

                eePacketStart = 0;
                eePacketWords = 0;
            }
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

        private uint EeQwc() => RAM.HW_REGS[Sif.SIF0_QWC >> 2];

    }
}
