using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SH2OnChip
    {
        private struct DMAChannel
        {
            public uint SAR, DAR, TCR, CHCR, VCRDMA, DRCR;
            public bool EndRead;
        }

        private DMAChannel dma0, dma1;
        private uint DMAOR, dmaFlagsRead;
        private bool dmaNext1;
        public bool DMAAddressErrorPending { get; set; }
        public string DMAError { get; private set; } = string.Empty;

        private void ResetDMA()
        {
            dma0 = dma1 = default;
            DMAOR = dmaFlagsRead = 0;
            dmaNext1 = true;
            DMAAddressErrorPending = false;
            DMAError = string.Empty;
        }

        private int ReadDMA(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits == 8)
            {
                switch (address)
                {
                    case 0xFFFFFE71u: value = dma0.DRCR; return 0;
                    case 0xFFFFFE72u: value = dma1.DRCR; return 0;
                }
                return -2;
            }
            if (bits != 32)
                return -2;
            switch (address)
            {
                case 0xFFFFFF80u: value = dma0.SAR; return 0;
                case 0xFFFFFF84u: value = dma0.DAR; return 0;
                case 0xFFFFFF88u: value = dma0.TCR; return 0;
                case 0xFFFFFF8Cu:
                    value = dma0.CHCR;
                    dma0.EndRead = (value & 2) != 0;
                    return 0;
                case 0xFFFFFF90u: value = dma1.SAR; return 0;
                case 0xFFFFFF94u: value = dma1.DAR; return 0;
                case 0xFFFFFF98u: value = dma1.TCR; return 0;
                case 0xFFFFFF9Cu:
                    value = dma1.CHCR;
                    dma1.EndRead = (value & 2) != 0;
                    return 0;
                case 0xFFFFFFA0u: value = dma0.VCRDMA; return 0;
                case 0xFFFFFFA8u: value = dma1.VCRDMA; return 0;
                case 0xFFFFFFB0u:
                    value = DMAOR;
                    dmaFlagsRead = DMAOR & 6;
                    return 0;
            }
            return -2;
        }

        private int WriteDMA(uint address, int bits, uint value)
        {
            if (bits == 8)
            {
                switch (address)
                {
                    case 0xFFFFFE71u:
                        if ((dma0.CHCR & 1) == 0) dma0.DRCR = value & 3;
                        return 0;
                    case 0xFFFFFE72u:
                        if ((dma1.CHCR & 1) == 0) dma1.DRCR = value & 3;
                        return 0;
                }
                return -2;
            }
            if (bits != 32)
                return -2;
            switch (address)
            {
                case 0xFFFFFF80u: dma0.SAR = value; return 0;
                case 0xFFFFFF84u: dma0.DAR = value; return 0;
                case 0xFFFFFF88u: dma0.TCR = value & 0xFFFFFF; return 0;
                case 0xFFFFFF8Cu:
                    dma0.CHCR = (value & 0xFFFD) | ((dma0.CHCR & 2) & (dma0.EndRead ? value : 2u));
                    dma0.EndRead = false;
                    return 0;
                case 0xFFFFFF90u: dma1.SAR = value; return 0;
                case 0xFFFFFF94u: dma1.DAR = value; return 0;
                case 0xFFFFFF98u: dma1.TCR = value & 0xFFFFFF; return 0;
                case 0xFFFFFF9Cu:
                    dma1.CHCR = (value & 0xFFFD) | ((dma1.CHCR & 2) & (dma1.EndRead ? value : 2u));
                    dma1.EndRead = false;
                    return 0;
                case 0xFFFFFFA0u: dma0.VCRDMA = value & 0xFF; return 0;
                case 0xFFFFFFA8u: dma1.VCRDMA = value & 0xFF; return 0;
                case 0xFFFFFFB0u:
                    DMAOR = (value & 9) | ((DMAOR & 6) & ~(dmaFlagsRead & ~value));
                    dmaFlagsRead = 0;
                    return 0;
            }
            return -2;
        }

        private int AdvanceDMA(int cycles, TLB tlb)
        {
            if ((DMAOR & 7) != 1)
                return 0;
            Debugger.MemoryWatches.Cpu = -1;

            // Automatic and SCI requests share the two DMA channels.
            // External DREQ remains inactive with no external request source.
            uint* data = stackalloc uint[4];
            while (cycles > 0 && (DMAOR & 7) == 1)
            {
                bool active0 = (dma0.CHCR & 3) == 1 && ((dma0.CHCR & 0x200) != 0 ||
                    (dma0.DRCR == 1 && (SCR & SSR & 0x40) != 0) ||
                    (dma0.DRCR == 2 && (SCR & SSR & 0x80) != 0));
                bool active1 = (dma1.CHCR & 3) == 1 && ((dma1.CHCR & 0x200) != 0 ||
                    (dma1.DRCR == 1 && (SCR & SSR & 0x40) != 0) ||
                    (dma1.DRCR == 2 && (SCR & SSR & 0x80) != 0));
                if (!active0 && !active1)
                    break;

                bool roundRobin = (DMAOR & 8) != 0;
                bool channel1 = active1 && (!active0 || (roundRobin && dmaNext1));
                ref DMAChannel channel = ref (channel1 ? ref dma1 : ref dma0);
                uint source = channel.SAR;
                uint destination = channel.DAR;
                uint control = channel.CHCR;
                int size = (int)((control >> 10) & 3);
                int bytes = size == 3 ? 16 : 1 << size;
                int words = size == 3 ? 4 : 1;
                int sourceMode = (int)((control >> 12) & 3);
                int destinationMode = (int)((control >> 14) & 3);
                uint count = channel.TCR == 0 ? 0x1000000u : channel.TCR;
                bool sciRX = (control & 0x200) == 0 && channel.DRCR == 1;
                bool sciTX = (control & 0x200) == 0 && channel.DRCR == 2;
                if ((sciRX && (size != 0 || source != 0xFFFFFE05u)) ||
                    (sciTX && (size != 0 || destination != 0xFFFFFE03u)))
                {
                    DMAError = $"SH2 DMA{(channel1 ? 1 : 0)} invalid SCI transfer CHCR={control:X8} SAR={source:X8} DAR={destination:X8}.";
                    return -2;
                }

                if (sourceMode == 3 || destinationMode == 3 ||
                    (size == 3 && (count & 3) != 0))
                {
                    DMAError = $"SH2 DMA{(channel1 ? 1 : 0)} invalid transfer configuration CHCR={control:X8} TCR={channel.TCR:X6}.";
                    return -2;
                }
                int destinationAlignment = size == 3 ? 4 : bytes;
                if ((source & (uint)(bytes - 1)) != 0 || (destination & (uint)(destinationAlignment - 1)) != 0)
                {
                    DMAOR |= 4;
                    DMAAddressErrorPending = true;
                    return 0;
                }
                if (cycles < words)
                    break;

                int sourceStep = size == 3 || sourceMode == 1 ? bytes : sourceMode == 2 ? -bytes : 0;
                int destinationStep = destinationMode == 1 ? bytes : destinationMode == 2 ? -bytes : 0;
                uint transfers = 1;

                // Native copy for contiguous RAM/ROM ranges; never cross a mapped
                // page or merge overlapping bus transactions or device accesses.
                ref TLB.MapEntry src = ref tlb.table[source >> 16];
                ref TLB.MapEntry dst = ref tlb.table[destination >> 16];
                bool copied = false;
                if (sourceStep == bytes && destinationStep == bytes &&
                    (src.ramType == TLB.RAM_TYPE_RAM || src.ramType == TLB.RAM_TYPE_ROM) &&
                    dst.ramType == TLB.RAM_TYPE_RAM)
                {
                    if (!roundRobin || !active0 || !active1)
                    {
                        transfers = Math.Min(count / (uint)words, (uint)(cycles / words));
                        transfers = Math.Min(transfers, (0x10000u - (source & 0xFFFF)) / (uint)bytes);
                        transfers = Math.Min(transfers, (0x10000u - (destination & 0xFFFF)) / (uint)bytes);
                    }
                    uint length = transfers * (uint)bytes;
                    byte* input = src.mem8 + (source - src.vBase);
                    byte* output = dst.mem8 + (destination - dst.vBase);
                    if (length != 0 && (input + length <= output || output + length <= input))
                    {
                        Buffer.MemoryCopy(input, output, (long)length, (long)length);
                        copied = true;
                    }
                }
                if (!copied)
                {
                    transfers = 1;
                    int bits = size == 3 ? 32 : bytes * 8;
                    if (size == 3)
                    {
                        // A burst reads four longwords before writing the block.
                        for (uint i = 0; i < 4; i++)
                        {
                            int result = tlb.TLB_Read(source + i * 4, 32, out data[i]);
                            if (result < 0)
                            {
                                DMAError = $"SH2 DMA{(channel1 ? 1 : 0)} read {source + i * 4:X8}.";
                                return result;
                            }
                        }
                        for (uint i = 0; i < 4; i++)
                        {
                            int result = tlb.TLB_Write(destination + i * 4, 32, data[i]);
                            if (result < 0)
                            {
                                DMAError = $"SH2 DMA{(channel1 ? 1 : 0)} write {destination + i * 4:X8}.";
                                return result;
                            }
                        }
                    }
                    else
                    {
                        int result = tlb.TLB_Read(source, bits, out uint value);
                        if (result < 0)
                        {
                            DMAError = $"SH2 DMA{(channel1 ? 1 : 0)} read {source:X8}.";
                            return result;
                        }
                        result = tlb.TLB_Write(destination, bits, value);
                        if (result < 0)
                        {
                            DMAError = $"SH2 DMA{(channel1 ? 1 : 0)} write {destination:X8}.";
                            return result;
                        }
                    }
                }
                // The SCI acknowledges the request only after the bus transfer.
                if (sciRX)
                {
                    SSR &= 0xBF;
                    sciFlagsRead &= 0xBF;
                }
                if (sciTX)
                {
                    SSR &= 0x7B;
                    sciFlagsRead &= 0x7F;
                }
                channel.SAR = unchecked(source + (uint)(sourceStep * (int)transfers));
                channel.DAR = unchecked(destination + (uint)(destinationStep * (int)transfers));
                channel.TCR = (count - transfers * (uint)words) & 0xFFFFFF;
                cycles -= (int)transfers * words;
                dmaNext1 = !channel1;
                if (channel.TCR == 0)
                {
                    channel.CHCR |= 2;
                    channel.EndRead = false;
                }
            }
            return 0;
        }
    }
}
