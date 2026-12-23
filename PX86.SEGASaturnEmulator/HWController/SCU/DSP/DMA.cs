using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCUDSP
    {
        private static int DMA(SCUDSP d, ref Entry e)
        {
            uint raw = e.Raw;
            int bank = (int)((raw >> 8) & 7);
            bool write = (raw & 0x1000) != 0;
            bool indirect = (raw & 0x2000) != 0;
            int addition = (int)((raw >> 15) & 7);
            if (bank > 4 || (write && bank == 4)) return -1;
            uint count;
            if (indirect)
            {
                int source = (int)(raw & 3);
                count = d.data[(source << 6) | d.CT[source]] & 0xFF;
                if ((raw & 4) != 0) d.CT[source] = (byte)((d.CT[source] + 1) & 63);
            }
            else count = raw & 255;
            if (count == 0) count = 256;
            uint address = (write ? d.WA0 : d.RA0) << 2;
            bool bbus = address >= 0x05A00000 && address < 0x05FE0000;
            d.dmaCount = count;
            d.dmaWrite = write;
            d.dmaHold = (raw & 0x4000) != 0;
            d.dmaBank = bank;
            d.dmaProgramLead = bank == 4;
            d.dmaProgramIndex = 0;
            d.dmaAddress = address;
            // D0 reads advance one longword when the read-add bit is set.
            // D0 writes use the encoded byte spacing for each bus transaction.
            if (write)
            {
                uint stride = addition == 0 ? 0u : 1u << addition;
                d.dmaStep = bbus ? stride << 1 : stride;
            }
            else d.dmaStep = (raw & 0x10000) != 0 ? 4u : 0u;
            d.flags |= T0;
            return 0;
        }

        private int AdvanceDMA(TLB tlb)
        {
            Debugger.MemoryWatches.Cpu = -1;
            uint address = dmaAddress & 0x07FFFFFF;
            bool bbus = address >= 0x05A00000 && address < 0x05FE0000;
            int result;
            if (dmaWrite)
            {
                uint value = data[(dmaBank << 6) | CT[dmaBank]];
                if (bbus)
                {
                    result = tlb.TLB_Write(address, 16, value >> 16);
                    if (result >= 0) result = tlb.TLB_Write(address + (dmaStep >> 1), 16, value & 0xFFFF);
                }
                else result = tlb.TLB_Write(address & ~3u, 32, value);
            }
            else
            {
                uint value;
                if (bbus)
                {
                    result = tlb.TLB_Read(address, 16, out uint high);
                    value = high << 16;
                    if (result >= 0)
                    {
                        result = tlb.TLB_Read(address + 2, 16, out uint low);
                        value |= low;
                    }
                }
                else result = tlb.TLB_Read(address, 32, out value);
                if (result >= 0)
                {
                    if (dmaBank == 4)
                    {
                        program[dmaProgramIndex] = value;
                        XCache[dmaProgramIndex].Exec = null;
                        dmaProgramIndex = (dmaProgramIndex + 1) & 255;
                    }
                    else data[(dmaBank << 6) | CT[dmaBank]] = value;
                }
            }
            if (result < 0)
            {
                Error = $"SCU DSP DMA {(dmaWrite ? "write" : "read")} at {address:X8} returned {result}.";
                return result;
            }
            if (dmaBank < 4) CT[dmaBank] = (byte)((CT[dmaBank] + 1) & 63);
            dmaAddress = (dmaAddress + dmaStep) & 0x07FFFFFF;
            if (!dmaHold)
            {
                if (dmaWrite) WA0 = dmaAddress >> 2;
                else RA0 = dmaAddress >> 2;
            }
            if (--dmaCount == 0)
            {
                flags &= ~T0;
                if (dmaBank == 4)
                {
                    PC = TOP;
                    branch = repeat = -1;
                }
            }
            return 0;
        }
    }
}
