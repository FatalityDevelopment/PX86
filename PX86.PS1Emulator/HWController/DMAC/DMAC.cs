using PX86.PS1Emulator.Memory;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class DMAC
    {
        private readonly Processor cpu;
        private readonly CDROM cdrom;
        private readonly GPU gpu;
        private readonly SPU spu;
        private readonly MDEC mdec;
        private readonly uint[] blockRemaining = new uint[7];
        private uint gpuBlockSize, gpuBlocks, gpuBlockRemaining;
        private bool gpuActive;
        private uint cdChopWords, cdWait;
        private uint gpuPacketWords, gpuPacketNext, gpuPacketAddress;
        private readonly uint[] remaining = new uint[7];
        private readonly uint[] address = new uint[7];
        public string LastError = string.Empty;
        internal readonly ulong[] WordsTransferred = new ulong[7];

        public DMAC(Processor processor, CDROM drive, GPU graphics, SPU sound, MDEC decoder)
        {
            cpu = processor;
            cdrom = drive;
            gpu = graphics;
            spu = sound;
            mdec = decoder;
        }

        public void Reset()
        {
            Array.Clear(remaining);
            Array.Clear(blockRemaining);
            Array.Clear(address);
            gpuActive = false;
            cdChopWords = cdWait = 0;
            gpuPacketWords = gpuPacketNext = gpuPacketAddress = 0;
            gpuBlockSize = gpuBlocks = gpuBlockRemaining = 0;
            RAM.HW_REGS[0xF0 >> 2] = 0x07654321;
            RAM.HW_REGS[0xE8 >> 2] = 2;
            LastError = string.Empty;
        }

        public int Write(uint offset, uint value, uint mask)
        {
            switch (offset)
            {
                case 0x0088:
                case 0x0098:
                case 0x00A8:
                case 0x00B8:
                case 0x00C8:
                case 0x00D8:
                case 0x00E8:
                {
                    int channel = (int)((offset - 0x80) >> 4);
                    ref uint reg = ref RAM.HW_REGS[offset >> 2];
                    uint previous = reg;
                    reg = (reg & ~mask) | (value & mask);
                    reg = channel == 6 ? (reg & 0x51000000u) | 2u : reg & 0x71770703u;
                    if ((reg & 0x01000000) == 0 || ((previous ^ reg) & 0x601u) != 0)
                    {
                        remaining[channel] = 0;
                        blockRemaining[channel] = 0;
                        if (channel == 3) cdChopWords = cdWait = 0;
                        if (channel == 2)
                        {
                            gpuActive = false;
                            gpuPacketWords = gpuPacketNext = gpuPacketAddress = 0;
                        }
                    }
                    // OTC is a forced, non-chopped RAM burst. In this slice-based
                    // model its RAM writes complete before the register write returns.
                    if (channel == 6)
                        DMA6();
                    else if (channel == 2)
                        return GPURequest();
                    // DMA4 is armed here and serviced by Advance().
                    return 0;
                }

                case 0x00F0:
                {
                    ref uint reg = ref RAM.HW_REGS[offset >> 2];
                    uint previous = reg;
                    reg = (reg & ~mask) | (value & mask);
                    DMA6();
                    // Enabling an armed channel is a DMA request boundary too.
                    if ((previous & 0x800u) == 0 && (reg & 0x800u) != 0)
                    {
                        int result = GPURequest();
                        if (result < 0) return result;
                    }
                    return 0;
                }

                case 0x00F4:
                {
                    ref uint reg = ref RAM.HW_REGS[0xF4 >> 2];
                    uint old = reg;
                    uint writable = mask & 0x00FF807F;
                    reg = (reg & ~writable) | (value & writable);
                    reg &= ~(value & mask & 0x7F000000);
                    reg &= 0x7FFFFFFF;
                    if ((reg & 0x8000) != 0 || ((reg & 0x800000) != 0 && (reg & 0x7F000000u) != 0))
                        reg |= 0x80000000;
                    if ((old & 0x80000000) == 0 && (reg & 0x80000000) != 0)
                        RAM.HW_REGS[0x70 >> 2] |= 8;
                    return 0;
                }

                default:
                    return 0;
            }

        }

        private void Interrupt(int channel, bool complete)
        {
            ref uint dicr = ref RAM.HW_REGS[0xF4 >> 2];
            uint before = dicr;
            // Channel completion latches independently of master IRQ enable.
            // Bit 23 gates the master output, not the channel's completion flag.
            if ((complete || (dicr & (1u << channel)) != 0) &&
                (dicr & (1u << (16 + channel))) != 0)
                dicr |= 1u << (24 + channel);
            dicr &= 0x7FFFFFFFu;
            if ((dicr & 0x8000u) != 0 || ((dicr & 0x800000u) != 0 && (dicr & 0x7F000000u) != 0))
                dicr |= 0x80000000u;
            if ((before & 0x80000000u) == 0 && (dicr & 0x80000000u) != 0)
                RAM.HW_REGS[0x70 >> 2] |= 8;
        }

        private void Complete(int channel)
        {
            RAM.HW_REGS[0x22 + channel * 4] &= ~0x11000000u;
            remaining[channel] = blockRemaining[channel] = 0;
            if (channel == 2)
            {
                gpuActive = false;
                gpuBlockSize = gpuBlocks = gpuBlockRemaining = 0;
                gpuPacketWords = gpuPacketNext = gpuPacketAddress = 0;
            }
            Interrupt(channel, true);
        }

        private void DMA6()
        {
            ref uint ch = ref RAM.HW_REGS[0xE8 >> 2];
            if ((RAM.HW_REGS[0xF0 >> 2] & 0x08000000u) == 0 ||
                (ch & 0x11000000u) != 0x11000000u)
                return;

            uint count = RAM.HW_REGS[0xE4 >> 2] & 0xFFFFu;
            if (count == 0) count = 0x10000u;
            uint addr = RAM.HW_REGS[0xE0 >> 2] & 0xFFFFFCu;
            ch &= ~0x10000000u;
            for (; count != 0; count--)
            {
                if (addr >= 0x800000u)
                {
                    RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                    break;
                }
                int word = (int)((addr & 0x1FFFFCu) >> 2);
                uint next = (addr - 4u) & 0xFFFFFFu;
                if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(word) * 4, 4, true, count == 1 ? 0xFFFFFFu : next);
                RAM.MainRAM[word] = count == 1 ? 0xFFFFFFu : next;
                cpu.InvalidateICacheWrite(word);
                WordsTransferred[6]++;
                addr = next;
            }
            // Manual, non-chopped transfers leave MADR and BCR unchanged.
            Complete(6);
        }

        // A CPU register access can admit the first linked-list node. Further
        // nodes are scheduled by the hardware clock, not by a RAM-sized loop.
        internal int GPURequest()
        {
            uint sync = (RAM.HW_REGS[0xA8 >> 2] >> 9) & 3u;
            uint budget = sync == 2 ? 265u : RAM.SIZE_RAM / 4u;
            return GPURequest(ref budget, sync == 2);
        }

        // GPU ready events and DMA.Advance share the same hardware-slice
        // budget. The event must never manufacture an additional RAM-sized burst.
        internal int GPURequest(ref uint budget, bool singlePacket = false)
        {
            uint ch = RAM.HW_REGS[0xA8 >> 2];
            uint sync = (ch >> 9) & 3u;
            uint direction = (gpu.Status >> 29) & 3u;
            bool fromRAM = (ch & 1u) != 0;
            if ((RAM.HW_REGS[0xF0 >> 2] & 0x800u) == 0 || (ch & 0x01000000u) == 0)
                return 0;
            if (sync == 3 || (sync == 2 && !fromRAM))
            {
                LastError = $"DMA2 invalid transfer mode (CHCR={ch:X8}).";
                return Processor.NotImplementedYet;
            }
            if (sync == 0 && !gpuActive && (ch & 0x10000000u) == 0)
                return 0;
            if (sync == 0 && (ch & 0x100u) != 0) return 0;
            if (fromRAM ? (!gpu.DMAWriteReady || (sync != 0 && direction != 1 && direction != 2))
                        : (!gpu.DMAReadAvailable || (sync != 0 && direction != 3)))
                return 0;
            while (budget != 0 && (RAM.HW_REGS[0xA8 >> 2] & 0x01000000u) != 0 &&
                   (fromRAM ? gpu.DMAWriteReady : gpu.DMAReadAvailable))
            {
                uint previous = budget;
                int result = sync == 2 ? DMA2(ref budget) : GPUBlock(ref budget);
                if (result < 0) return result;
                // A latched packet may need more bus clocks than remain in
                // this slice. Leave it armed for the next scheduler interval.
                if (singlePacket || budget == previous) break;
            }
            return 0;
        }

        // DMA2 sync mode 2: MADR points to a guest packet header. Only the
        // current payload address, remaining word count and next tag are latched.
        // A repeated address is legal DMA activity, not a host critical error.
        private int DMA2(ref uint budget)
        {
            ref uint ch = ref RAM.HW_REGS[0xA8 >> 2];
            ref uint madr = ref RAM.HW_REGS[0xA0 >> 2];
            if (gpuPacketWords == 0)
            {
                uint node = madr & 0xFFFFFFu;
                if ((node & 0x800000u) != 0)
                {
                    if (node != 0xFFFFFFu)
                        RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                    Complete(2);
                    return 0;
                }
                // Measured linked-list setup is approximately ten system
                // clocks per node, even when the payload is empty.
                if (budget < 10u) return 0;
                if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)((node & 0x1FFFFCu) >> 2) * 4, 4, false);
                uint tag = RAM.MainRAM[(node & 0x1FFFFCu) >> 2];
                gpuPacketNext = tag & 0xFFFFFFu;
                gpuPacketWords = tag >> 24;
                gpuPacketAddress = ((node & 0xFFFFFCu) + 4u) & 0xFFFFFFu;
                ch &= ~0x10000000u;
                budget -= 10u;
                WordsTransferred[2]++;
            }

            // Preserve the latched header across slices. Admit the payload
            // only when the entire burst fits, rather than spending clocks
            // that the caller has not supplied.
            if (budget < gpuPacketWords) return 0;
            budget -= gpuPacketWords;
            while (gpuPacketWords != 0)
            {
                if (gpuPacketAddress >= 0x800000u)
                {
                    RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                    Complete(2);
                    return 0;
                }
                if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)((gpuPacketAddress & 0x1FFFFCu) >> 2) * 4, 4, false);
                int result = gpu.Write(0x810, RAM.MainRAM[(gpuPacketAddress & 0x1FFFFCu) >> 2]);
                if (result < 0)
                {
                    LastError = gpu.LastError;
                    return result;
                }
                gpuPacketAddress = (gpuPacketAddress + 4u) & 0xFFFFFFu;
                gpuPacketWords--;
                WordsTransferred[2]++;
            }
            if (gpuPacketWords == 0)
            {
                madr = (gpuPacketNext & 0x800000u) != 0 ? gpuPacketNext : gpuPacketNext & 0xFFFFFCu;
                if ((madr & 0x800000u) != 0)
                {
                    if (madr != 0xFFFFFFu)
                        RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                    Complete(2);
                }
                else
                    Interrupt(2, false);
            }
            return 0;
        }

        private int GPUBlock(ref uint budget)
        {
            const int index = 0x28;
            ref uint ch = ref RAM.HW_REGS[index + 2];
            uint sync = (ch >> 9) & 3u;
            if (!gpuActive)
            {
                gpuActive = true;
                address[2] = RAM.HW_REGS[index] & 0xFFFFFCu;
                ch &= ~0x10000000u;
                gpuBlockSize = RAM.HW_REGS[index + 1] & 0xFFFFu;
                if (gpuBlockSize == 0) gpuBlockSize = 0x10000;
                gpuBlocks = sync == 0 ? 1u : RAM.HW_REGS[index + 1] >> 16;
                if (gpuBlocks == 0) gpuBlocks = 0x10000;
                gpuBlockRemaining = gpuBlockSize;
            }
            ref uint addr = ref address[2];
            if (addr >= 0x800000u)
            {
                RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                Complete(2);
                return 0;
            }
            int word = (int)((addr & 0x1FFFFCu) >> 2);
            int result;
            if ((ch & 1u) != 0)
            {
                if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(word) * 4, 4, false);
                result = gpu.Write(0x810, RAM.MainRAM[word]);
            }
            else
            {
                result = gpu.Read(0x810, out uint data);
                if (result == 0)
                {
                    if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(word) * 4, 4, true, data);
                    RAM.MainRAM[word] = data;
                    cpu.InvalidateICacheWrite(word);
                }
            }
            if (result < 0) { LastError = gpu.LastError; return result; }
            addr = (addr + ((ch & 2) == 0 ? 4u : 0xFFFFFCu)) & 0xFFFFFFu;
            budget--;
            WordsTransferred[2]++;
            gpuBlockRemaining--;
            if (sync == 0 && (ch & 0x100u) != 0)
            {
                RAM.HW_REGS[index] = addr;
                RAM.HW_REGS[index + 1] = (RAM.HW_REGS[index + 1] & 0xFFFF0000u) | (gpuBlockRemaining & 0xFFFFu);
            }
            if (gpuBlockRemaining != 0) return 0;
            gpuBlocks--;
            if (sync == 1)
            {
                RAM.HW_REGS[index] = addr;
                RAM.HW_REGS[index + 1] = (RAM.HW_REGS[index + 1] & 0xFFFFu) | ((gpuBlocks & 0xFFFFu) << 16);
            }
            if (gpuBlocks != 0)
            {
                gpuBlockRemaining = gpuBlockSize;
                Interrupt(2, false);
            }
            else Complete(2);
            return 0;
        }

        private void SPUTransfer(ref uint budget)
        {
            const int index = 0x30;
            ref uint ch = ref RAM.HW_REGS[index + 2];
            uint sync = (ch >> 9) & 3u;
            uint size = RAM.HW_REGS[index + 1] & 0xFFFFu;
            if (size == 0) size = 0x10000;
            if (remaining[4] == 0)
            {
                remaining[4] = sync == 0 ? 1u : RAM.HW_REGS[index + 1] >> 16;
                if (remaining[4] == 0) remaining[4] = 0x10000;
                blockRemaining[4] = size;
                address[4] = RAM.HW_REGS[index] & 0xFFFFFCu;
                ch &= ~0x10000000u;
            }
            ref uint addr = ref address[4];
            if (addr >= 0x800000u)
            {
                RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                Complete(4);
                return;
            }
            int word = (int)((addr & 0x1FFFFCu) >> 2);
            if ((ch & 1u) != 0 && PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(word) * 4, 4, false);
            if ((ch & 1u) != 0) spu.WriteDMA(RAM.MainRAM[word]);
            else
            {
                uint data = spu.ReadDMA();
                if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(word) * 4, 4, true, data);
                RAM.MainRAM[word] = data;
                cpu.InvalidateICacheWrite(word);
            }
            addr = (addr + ((ch & 2) != 0 ? 0xFFFFFCu : 4u)) & 0xFFFFFFu;
            WordsTransferred[4]++;
            budget -= Math.Min(4u, budget);
            blockRemaining[4]--;
            if (sync == 0 && (ch & 0x100u) != 0)
            {
                RAM.HW_REGS[index] = addr;
                RAM.HW_REGS[index + 1] = (RAM.HW_REGS[index + 1] & 0xFFFF0000u) | (blockRemaining[4] & 0xFFFFu);
            }
            if (blockRemaining[4] != 0) return;
            remaining[4]--;
            if (sync == 1)
            {
                RAM.HW_REGS[index] = addr;
                RAM.HW_REGS[index + 1] = (RAM.HW_REGS[index + 1] & 0xFFFFu) | ((remaining[4] & 0xFFFFu) << 16);
            }
            if (remaining[4] != 0) blockRemaining[4] = size;
            else Complete(4);
        }

        public int Advance(long cycles, uint budget)
        {
            if (cycles <= 0) return 0;
            DMA6();
            uint control = RAM.HW_REGS[0xF0 >> 2];
            uint cdReadyAt = cdWait;
            cdWait = 0;
            while (budget != 0)
            {
                int selected = -1;
                uint priority = 8;
                for (int channel = 0; channel < 6; channel++)
                {
                    uint config = (control >> (channel * 4)) & 15;
                    uint chcr = RAM.HW_REGS[0x22 + channel * 4];
                    if ((config & 8) == 0 || (chcr & 0x01000000) == 0)
                        continue;
                    if (remaining[channel] == 0 && (channel != 2 || !gpuActive) && (chcr & 0x10000000) == 0 && ((chcr >> 9) & 3) == 0)
                        continue;
                    switch (channel)
                    {
                        case 0 when !mdec.DMAWriteReady:
                        case 1 when !mdec.DMAReadReady:
                        case 3 when (remaining[3] == 0 && (chcr & 0x10000000u) == 0) ||
                                    (chcr & 0x20000000u) != 0 ||
                                    (uint)cycles - budget < cdReadyAt:
                        case 4 when ((chcr >> 9) & 3u) == 0 && remaining[4] == 0 && (chcr & 0x10000000u) == 0:
                        case 4 when (chcr & 1) != 0 && !spu.DMAWriteReady:
                        case 4 when (chcr & 1) == 0 && !spu.DMAReadReady:
                            continue;

                        case 2:
                        {
                            uint sync = (chcr >> 9) & 3;
                            uint direction = (gpu.Status >> 29) & 3;
                            if (sync == 0 && !gpuActive && (chcr & 0x10000000u) == 0) continue;
                            if (sync == 2 && budget < (gpuPacketWords == 0 ? 10u : gpuPacketWords)) continue;

                            switch (chcr & 1)
                            {
                                case 0 when !gpu.DMAReadAvailable:
                                case 0 when sync != 0 && direction != 3:
                                case 1 when !gpu.DMAWriteReady:
                                case 1 when sync != 0 && direction != 1 && direction != 2:
                                    continue;
                            }
                            break;
                        }
                    }

                    if ((config & 7) <= priority)
                    {
                        selected = channel;
                        priority = config & 7;
                    }
                }
                if (selected < 0)
                {
                    uint elapsed = (uint)cycles - budget;
                    if (cdReadyAt > elapsed && cdReadyAt < (uint)cycles)
                    {
                        budget = (uint)cycles - cdReadyAt;
                        continue;
                    }
                    break;
                }

                //------------------------------------------------------------------- Selected DMA channel
                int index = 0x20 + selected * 4;
                ref uint ch = ref RAM.HW_REGS[index + 2];
                switch (selected)
                {
                    case 2:
                    {
                        uint sync = (ch >> 9) & 3;
                        if (sync == 3 || (sync == 2 && (ch & 1) == 0))
                        {
                            LastError = $"DMA2 invalid transfer mode (CHCR={ch:X8}).";
                            return Processor.NotImplementedYet;
                        }

                        //------------------------------------------------------------------- GPU command packet DMA
                        // Advance the hardware packet stream using the current slice.
                        if (sync == 2)
                        {
                            int result = DMA2(ref budget);
                            if (result < 0)
                                return result;
                            continue;
                        }

                        int blockResult = GPUBlock(ref budget);
                        if (blockResult < 0) return blockResult;
                        continue;
                    }

                    case 4:
                        if (((ch >> 9) & 3u) > 1)
                        {
                            LastError = $"DMA4 invalid transfer mode (CHCR={ch:X8}).";
                            return Processor.NotImplementedYet;
                        }
                        SPUTransfer(ref budget);
                        continue;

                    case 0:
                    case 1:
                    {
                        uint sync = (ch >> 9) & 3;
                        bool fromRAM = (ch & 1) != 0;
                        if (sync > 1 || (selected == 0 && !fromRAM) || (selected == 1 && fromRAM))
                        {
                            LastError = $"DMA{selected} invalid transfer mode (CHCR={ch:X8}).";
                            return Processor.NotImplementedYet;
                        }

                        uint size = RAM.HW_REGS[index + 1] & 0xFFFF;
                        if (size == 0)
                            size = 0x10000;

                        if (remaining[selected] == 0)
                        {
                            remaining[selected] = sync == 0 ? 1 : RAM.HW_REGS[index + 1] >> 16;
                            if (remaining[selected] == 0)
                                remaining[selected] = 0x10000;
                            blockRemaining[selected] = size;
                            address[selected] = RAM.HW_REGS[index] & 0xFFFFFC;
                            ch &= ~0x10000000u;
                        }

                        ref uint addr = ref address[selected];
                        int word = (int)((addr & 0x1FFFFC) >> 2);
                        switch (selected)
                        {
                            case 0:
                                if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(word) * 4, 4, false);
                                mdec.Write(RAM.MainRAM[word]);
                                break;
                            case 1:
                                word = (word + mdec.DMAOffset) & 0x7FFFF;
                                uint decoded = mdec.Read();
                                if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(word) * 4, 4, true, decoded);
                                RAM.MainRAM[word] = decoded;
                                cpu.InvalidateICacheWrite(word);
                                break;
                        }

                        addr = (addr + ((ch & 2) != 0 ? 0xFFFFFCu : 4u)) & 0xFFFFFF;
                        RAM.HW_REGS[index] = addr;
                        WordsTransferred[selected]++;
                        budget--;
                        if (--blockRemaining[selected] != 0)
                            continue;

                        remaining[selected]--;
                        if (sync == 1)
                            RAM.HW_REGS[index + 1] = (RAM.HW_REGS[index + 1] & 0xFFFF) | ((remaining[selected] & 0xFFFF) << 16);
                        else
                            RAM.HW_REGS[index + 1] &= 0xFFFF0000;

                        if (remaining[selected] != 0)
                        {
                            blockRemaining[selected] = size;
                            continue;
                        }
                        break;
                    }

                    case 3:
                    {
                        if ((ch & 0x601) != 0)
                        {
                            LastError = $"DMA{selected} transfer mode unavailable (CHCR={ch:X8}).";
                            return Processor.NotImplementedYet;
                        }

                        if ((ch & 0x100u) != 0)
                        {
                            // Manual DMA with chopping. The count is words, not blocks.
                            if (remaining[3] == 0)
                            {
                                remaining[3] = RAM.HW_REGS[index + 1] & 0xFFFFu;
                                if (remaining[3] == 0) remaining[3] = 0x10000;
                                address[3] = RAM.HW_REGS[index] & 0xFFFFFCu;
                                cdChopWords = 1u << (int)((ch >> 16) & 7);
                                ch &= ~0x10000000u;
                            }

                            ref uint choppedAddress = ref address[3];
                            if (choppedAddress >= 0x800000u)
                            {
                                RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                                remaining[3] = cdChopWords = 0;
                                break;
                            }

                            int choppedWord = (int)((choppedAddress & 0x1FFFFCu) >> 2);
                            uint choppedData = cdrom.ReadDMA();
                            if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(choppedWord) * 4, 4, true, choppedData);
                            RAM.MainRAM[choppedWord] = choppedData;
                            cpu.InvalidateICacheWrite(choppedWord);
                            WordsTransferred[3]++;
                            choppedAddress = (choppedAddress + ((ch & 2) != 0 ? 0xFFFFFCu : 4u)) & 0xFFFFFFu;
                            RAM.HW_REGS[index] = choppedAddress;
                            remaining[3]--;
                            RAM.HW_REGS[index + 1] = (RAM.HW_REGS[index + 1] & 0xFFFF0000u) | (remaining[3] & 0xFFFFu);

                            // CD bus baseline: 24 CPU clocks per word. The CPU window
                            // is programmed independently of the DMA word window.
                            cdReadyAt = (uint)cycles - budget + 24u;
                            budget--;
                            if (--cdChopWords == 0 && remaining[3] != 0)
                            {
                                cdReadyAt += 1u << (int)((ch >> 20) & 7);
                                cdChopWords = 1u << (int)((ch >> 16) & 7);
                            }
                            if (remaining[3] != 0) continue;
                            cdChopWords = 0;
                            break;
                        }

                        // Forced manual DMA does not wait for a CD-ROM DREQ. The entire
                        // programmed block is transferred; reads beyond the payload
                        // return the controller's documented padding byte.
                        uint words = RAM.HW_REGS[index + 1] & 0xFFFFu;
                        if (words == 0)
                            words = 0x10000;

                        uint addr = RAM.HW_REGS[index] & 0xFFFFFCu;
                        ch &= ~0x10000000u;

                        for (uint i = 0; i < words; i++)
                        {
                            if (addr >= 0x800000u)
                            {
                                RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                                break;
                            }

                            int word = (int)((addr & 0x1FFFFCu) >> 2);
                            uint data = cdrom.ReadDMA();
                            if (PX86.PS1Emulator.Debugger.MemoryWatches.Active) PX86.PS1Emulator.Debugger.MemoryWatches.DeviceAccess((uint)(word) * 4, 4, true, data);
                            RAM.MainRAM[word] = data;
                            cpu.InvalidateICacheWrite(word);
                            addr = (addr + ((ch & 2) != 0 ? 0xFFFFFCu : 4u)) & 0xFFFFFFu;
                            WordsTransferred[3]++;
                        }
                        budget = words >= budget ? 0 : budget - words;
                        break;
                    }

                    default:
                        LastError = $"DMA{selected} device unavailable (CHCR={ch:X8}).";
                        return Processor.NotImplementedYet;
                }
                Complete(selected);
            }
            cdWait = cdReadyAt > (uint)cycles ? cdReadyAt - (uint)cycles : 0;
            return 0;
        }
    }
}
