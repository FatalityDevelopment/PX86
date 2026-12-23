using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCU
    {
        private struct DMAChannel
        {
            public uint ReadAddress, WriteAddress, Count, Addition, Enable, Mode;
            public uint Source, Destination, Remaining, Descriptor;
            public bool Active, Loaded, LastDescriptor, Indirect, Pending, Started;
        }

        private readonly DMAChannel[] dma = new DMAChannel[3];
        private int activeDMA = -1;
        public string DMAError { get; private set; } = string.Empty;
        internal const int CPUBusRequest = 2;

        private static bool IsWorkRAM(uint address) =>
            (address >= 0x00200000u && address < 0x00400000u) ||
            (address >= 0x06000000u && address < 0x08000000u);

        internal bool CPUBusDMAActive
        {
            get
            {
                if (activeDMA < 0) return false;
                ref DMAChannel channel = ref dma[activeDMA];
                return !channel.Loaded || IsWorkRAM(channel.Source) || IsWorkRAM(channel.Destination);
            }
        }

        private void ResetDMA()
        {
            Array.Clear(dma);
            for (int i = 0; i < dma.Length; i++)
            {
                dma[i].Addition = 0x101;
                dma[i].Mode = 7;
            }
            activeDMA = -1;
            DMAError = string.Empty;
        }

        private int ReadDMA(uint offset, out uint value)
        {
            value = 0;
            if (offset == 0x7C)
            {
                for (int i = 0; i < dma.Length; i++)
                {
                    if (!dma[i].Active) continue;
                    // The selected level is busy immediately on activation, not
                    // only after AdvanceDMA has been called by the scheduler.
                    if (i == activeDMA)
                        value |= 1u << (4 + i * 4);
                    else if (dma[i].Started && i < 2)
                        value |= 1u << (16 + i);
                    else
                        value |= 1u << (5 + i * 4);
                }
                return 0;
            }
            if (offset >= 0x60) return -2;
            ref DMAChannel channel = ref dma[offset >> 5];
            switch (offset & 0x1F)
            {
                case 0x00: value = channel.ReadAddress; return 0;
                case 0x04: value = channel.WriteAddress; return 0;
                case 0x08: value = channel.Count; return 0;
                default: return -2;
            }
        }

        private int WriteDMA(uint offset, uint value, uint mask)
        {
            if (offset == 0x60)
            {
                if ((value & 1) != 0)
                {
                    for (int i = 0; i < dma.Length; i++)
                    {
                        dma[i].Active = dma[i].Loaded = dma[i].Pending = dma[i].Started = false;
                        dma[i].Enable = 0;
                    }
                    activeDMA = -1;
                }
                return 0;
            }
            // The DMA status register is read-only.
            if (offset == 0x7C) return 0;
            if (offset >= 0x60) return -2;
            int index = (int)(offset >> 5);
            ref DMAChannel channel = ref dma[index];
            uint register = offset & 0x1F;
            if (register > 0x14 || (register & 3) != 0) return -2;
            // The register bank is write-protected while this level is active.
            // Keep the programmed registers and the live transfer intact. Do not
            // turn a prohibited guest write into a missing-device host error.
            if (channel.Active) return 0;
            switch (register)
            {
                case 0x00: channel.ReadAddress = ((channel.ReadAddress & ~mask) | value) & 0x07FFFFFF; return 0;
                case 0x04: channel.WriteAddress = ((channel.WriteAddress & ~mask) | value) & 0x07FFFFFF; return 0;
                case 0x08: channel.Count = ((channel.Count & ~mask) | value) & (index == 0 ? 0xFFFFFu : 0xFFFu); return 0;
                case 0x0C: channel.Addition = ((channel.Addition & ~mask) | value) & 0x107; return 0;
                case 0x10:
                    channel.Enable = ((channel.Enable & ~mask) | value) & 0x100;
                    if ((channel.Enable & 0x100) != 0 && (value & 1) != 0 && (channel.Mode & 7) == 7)
                    {
                        StartDMA(index);
                        if (CPUBusDMAActive) return CPUBusRequest;
                    }
                    return 0;
                case 0x14: channel.Mode = ((channel.Mode & ~mask) | value) & 0x01010107; return 0;
                default: return -2;
            }
        }

        private void SignalDMA(int factor)
        {
            for (int i = 0; i < dma.Length; i++)
            {
                ref DMAChannel channel = ref dma[i];
                if ((channel.Enable & 0x100) == 0 || (channel.Mode & 7) != (uint)factor)
                    continue;
                // An activation received during a transfer is held until completion.
                if (channel.Active)
                    channel.Pending = true;
                else
                    StartDMA(i);
            }
        }

        private void StartDMA(int index)
        {
            ref DMAChannel channel = ref dma[index];
            channel.Active = true;
            channel.Pending = channel.Started = false;
            channel.Indirect = (channel.Mode & 0x1000000) != 0;
            channel.Loaded = !channel.Indirect;
            channel.LastDescriptor = !channel.Indirect;
            channel.Source = channel.ReadAddress;
            channel.Destination = channel.WriteAddress;
            channel.Descriptor = channel.WriteAddress;
            channel.Remaining = channel.Count != 0 ? channel.Count : index == 0 ? 0x100000u : 0x1000u;
            // Arbitration state must be visible to register reads in this same CPU slice.
            if (index > activeDMA)
            {
                activeDMA = index;
                channel.Started = true;
            }
        }

        internal int AdvanceDMA(ref int cycles, TLB tlb, bool cpuBus)
        {
            // Never spend concurrent-bus time on CPU-bus transfers, or vice versa.
            while (cycles > 0)
            {
                if (activeDMA < 0 || CPUBusDMAActive != cpuBus) return 0;
                Debugger.MemoryWatches.Cpu = -1;
                int index = activeDMA;
                ref DMAChannel channel = ref dma[index];
                if (!channel.Loaded)
                {
                    uint address = channel.Descriptor;
                    if ((address & 3) != 0 || address < 0x06000000 || address >= 0x08000000)
                    {
                        DMAError = $"SCU DMA{index} invalid indirect descriptor {address:X8}.";
                        return -2;
                    }
                    int read = tlb.TLB_Read(address, 32, out uint count);
                    if (read < 0) return read;
                    read = tlb.TLB_Read(address + 4, 32, out uint destination);
                    if (read < 0) return read;
                    read = tlb.TLB_Read(address + 8, 32, out uint source);
                    if (read < 0) return read;
                    channel.Remaining = count & 0xFFFFF;
                    if (channel.Remaining == 0) channel.Remaining = 0x100000;
                    channel.Source = source & 0x07FFFFFF;
                    channel.Destination = destination & 0x07FFFFFF;
                    channel.LastDescriptor = (source & 0x80000000) != 0;
                    channel.Descriptor = address + 12;
                    channel.Loaded = true;
                    cycles--;
                    continue;
                }

                uint src = channel.Source;
                uint dst = channel.Destination;
                bool sourceB = src >= 0x05A00000 && src < 0x05FE0000;
                bool destinationB = dst >= 0x05A00000 && dst < 0x05FE0000;
                uint sourceStep = (channel.Addition & 0x100) != 0 ? 4u : 0u;
                uint destinationStep = (channel.Addition & 7) == 0 ? 0u : 1u << (int)(channel.Addition & 7);
                ref TLB.MapEntry sourceMap = ref tlb.table[src >> 16];
                ref TLB.MapEntry destinationMap = ref tlb.table[dst >> 16];
                bool sourceMemory = sourceMap.ramType == TLB.RAM_TYPE_RAM || sourceMap.ramType == TLB.RAM_TYPE_ROM;
                // A halfword-aligned memory stream can feed a 16-bit B-bus device.
                // Preserve the source byte address instead of rounding it to a longword.
                bool halfwordSource = sourceB || sourceMemory;
                if (sourceStep == 0 && (src < 0x05000000 || src >= 0x05A00000) ||
                    !destinationB && destinationStep != 4 && !(dst >= 0x05000000 && dst < 0x05A00000 && destinationStep == 0) ||
                    (src & (halfwordSource ? 1u : 3u)) != 0 || (dst & (destinationB ? 1u : 3u)) != 0)
                {
                    DMAError = $"SCU DMA{index} unsupported bus/alignment configuration R={src:X8} W={dst:X8} AD={channel.Addition:X3}.";
                    return -2;
                }
                uint length = Math.Min(channel.Remaining, 4u);
                // VDP1 framebuffer-to-RAM transfers consume consecutive native
                // framebuffer bytes. Batch only the words due in this bus interval;
                // do not read future fields, extend the slice, or alter DMA timing.
                if (cpuBus && length == 4 && sourceStep == 4 && destinationStep == 4 &&
                    src >= 0x05C80000u && src < 0x05CC0000u &&
                    destinationMap.ramType == TLB.RAM_TYPE_RAM && IsWorkRAM(dst))
                {
                    uint bytes = Math.Min(channel.Remaining & ~3u, (uint)Math.Min(cycles, 0x4000) * 4);
                    bytes = Math.Min(bytes, (0x05CC0000u - src) & ~3u);
                    bytes = Math.Min(bytes, 0x10000u - (dst & 0xFFFF));
                    if (bytes != 0)
                    {
                        byte* output = destinationMap.mem8 + (dst - destinationMap.vBase);
                        int readback = tlb.hw.vdp1.ReadFramebufferDMA(src - 0x05C80000u, output, (int)bytes);
                        if (readback < 0)
                        {
                            DMAError = tlb.hw.vdp1.Error;
                            return readback;
                        }
                        channel.Source += bytes;
                        channel.Destination += bytes;
                        channel.Remaining -= bytes;
                        cycles -= (int)(bytes >> 2);
                        if (channel.Remaining == 0) CompleteDMA(index);
                        continue;
                    }
                }
                // Native copying is safe only for contiguous mapped memory, not for
                // a device port or for an overlapping transaction sequence.
                if (length == 4 && (src & 3) == 0 && sourceStep == 4 && destinationStep == 4 && !destinationB &&
                    sourceMemory &&
                    destinationMap.ramType == TLB.RAM_TYPE_RAM)
                {
                    uint bytes = Math.Min(channel.Remaining & ~3u, (uint)Math.Min(cycles, 0x4000) * 4);
                    bytes = Math.Min(bytes, 0x10000u - (src & 0xFFFF));
                    bytes = Math.Min(bytes, 0x10000u - (dst & 0xFFFF));
                    byte* input = sourceMap.mem8 + (src - sourceMap.vBase);
                    byte* output = destinationMap.mem8 + (dst - destinationMap.vBase);
                    if (input + bytes <= output || output + bytes <= input)
                    {
                        Buffer.MemoryCopy(input, output, (long)bytes, (long)bytes);
                        channel.Source += bytes;
                        channel.Destination += bytes;
                        channel.Remaining -= bytes;
                        cycles -= (int)(bytes >> 2);
                        if (channel.Remaining == 0) CompleteDMA(index);
                        continue;
                    }
                }

                // B-bus devices receive two independent 16-bit writes per longword.
                // Preserve the device write ordering and read exactly the requested
                // halfwords from memory, including a final two-byte transfer.
                if (length < 4)
                {
                    // A transfer count is in bytes. Finish the partial longword
                    // using the destination's actual bus access widths.
                    uint transferred = 0;
                    while (transferred < length)
                    {
                        uint from = src + transferred;
                        uint to = destinationB ? channel.Destination : dst + transferred;
                        uint bytes = length - transferred >= 2 && ((from | to) & 1) == 0 ? 2u : 1u;
                        int width = (int)(bytes * 8);
                        // Devices are read 16 bits at a time: an odd byte is its half of one.
                        bool half = bytes == 1 && !sourceMemory;
                        int tail = tlb.TLB_Read(half ? from & ~1u : from, half ? 16 : width, out uint value);
                        if (tail < 0) return tail;
                        if (half) value = (from & 1) == 0 ? value >> 8 & 0xFF : value & 0xFF;
                        tail = tlb.TLB_Write(to, width, value);
                        if (tail < 0) return tail;
                        transferred += bytes;
                        if (destinationB) channel.Destination += destinationStep;
                    }
                    if (!destinationB && destinationStep != 0) channel.Destination += length;
                    if (sourceStep != 0) channel.Source += length;
                    channel.Remaining = 0;
                    cycles--;
                    CompleteDMA(index);
                    continue;
                }
                uint data;
                int result;
                if (sourceB || (halfwordSource && (src & 2) != 0))
                {
                    result = tlb.TLB_Read(src, 16, out uint high);
                    if (result < 0) return result;
                    data = high << 16;
                    result = tlb.TLB_Read(src + 2, 16, out uint low);
                    if (result < 0) return result;
                    data |= low;
                }
                else
                {
                    result = tlb.TLB_Read(src, 32, out data);
                    if (result < 0) return result;
                }
                if (destinationB)
                {
                    result = tlb.TLB_Write(dst, 16, data >> 16);
                    if (result < 0) return result;
                    if (length == 4)
                    {
                        result = tlb.TLB_Write(dst + destinationStep, 16, data & 0xFFFF);
                        if (result < 0) return result;
                    }
                    channel.Destination += destinationStep * (length >> 1);
                }
                else
                {
                    result = tlb.TLB_Write(dst, 32, data);
                    if (result < 0) return result;
                    channel.Destination += destinationStep;
                }
                channel.Source += sourceStep;
                channel.Remaining -= length;
                cycles--;
                if (channel.Remaining == 0) CompleteDMA(index);
            }
            return 0;
        }

        private void CompleteDMA(int index)
        {
            ref DMAChannel channel = ref dma[index];
            if (channel.Indirect && !channel.LastDescriptor)
            {
                channel.Loaded = false;
                return;
            }
            if ((channel.Mode & 0x10000) != 0 && !channel.Indirect)
                channel.ReadAddress = channel.Source & 0x07FFFFFF;
            if ((channel.Mode & 0x100) != 0)
                channel.WriteAddress = (channel.Indirect ? channel.Descriptor : channel.Destination) & 0x07FFFFFF;
            bool pending = channel.Pending;
            channel.Active = channel.Loaded = channel.Pending = channel.Started = false;
            activeDMA = -1;
            for (int i = dma.Length - 1; i >= 0; i--)
            {
                if (!dma[i].Active) continue;
                activeDMA = i;
                dma[i].Started = true;
                break;
            }
            RaiseInterrupt(11 - index);
            if (pending && (channel.Enable & 0x100) != 0)
                StartDMA(index);
        }
    }
}
