using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PI
    {
        public long RunX(long cycles)
        {
            if (cycles <= 0 || remaining == 0)
                return 0;
            if ((Registers[4] & 1u) == 0)
            {
                ErrorMessage = "PI DMA has pending bytes without the DMA busy flag.";
                return -2;
            }

            phase += cycles;
            int domain = Registers[1] >= 0x05000000 && Registers[1] < 0x10000000 ? 9 : 5;
            long halfwordCycles = (long)Registers[domain + 1] + Registers[domain + 3] + 2;
            while (remaining != 0 && phase >= halfwordCycles)
            {
                phase -= halfwordCycles;
                uint count = Math.Min(remaining, 2);
                for (uint i = 0; i < count; i++)
                {
                    uint dram = (Registers[0] + i) & 0xffffff;
                    uint cart = Registers[1] + i;
                    if (cart >= 0x10000000 && cart - 0x10000000 < bus.cartridge.ROMSize)
                    {
                        if (!toCartridge && dram < RAM.InstalledRDRAMSize)
                            RAM.RDRAMPtr[dram ^ 3] = bus.cartridge.ROM[(cart - 0x10000000) ^ 3];
                    }
                    else if (cart >= 0x08000000 && cart < 0x10000000 &&
                        bus.cartridge.SaveType == Cartridge.SaveKind.FlashRAM)
                    {
                        if (toCartridge)
                            bus.cartridge.FlashDmaWrite(cart, dram < RAM.InstalledRDRAMSize ? RAM.RDRAMPtr[dram ^ 3] : (byte)0);
                        else if (dram < RAM.InstalledRDRAMSize)
                            RAM.RDRAMPtr[dram ^ 3] = bus.cartridge.FlashDmaRead(cart);
                    }
                    else if (cart >= 0x08000000 && cart < 0x10000000 &&
                        (bus.cartridge.SaveType == Cartridge.SaveKind.SRAM || bus.cartridge.SaveType == Cartridge.SaveKind.None))
                    {
                        // A save DMA before any FlashRAM command: SRAM.
                        bus.cartridge.DetectSave(Cartridge.SaveKind.SRAM);
                        uint offset = cart & 0x7fff;
                        if (toCartridge)
                        {
                            bus.cartridge.Save[offset ^ 3] = dram < RAM.InstalledRDRAMSize ? RAM.RDRAMPtr[dram ^ 3] : (byte)0;
                            bus.cartridge.Dirty = true;
                        }
                        else if (dram < RAM.InstalledRDRAMSize)
                        {
                            RAM.RDRAMPtr[dram ^ 3] = bus.cartridge.Save[offset ^ 3];
                        }
                    }
                    else if (!toCartridge && dram < RAM.InstalledRDRAMSize)
                    {
                        RAM.RDRAMPtr[dram ^ 3] = (byte)((cart & 1) == 0 ? cart >> 8 : cart);
                    }
                }
                // Bytes DMA'd over decoded code stop it being valid.
                if (!toCartridge)
                    JITx86_VR4300.InvalidatePhysicalWrite(Registers[0] & 0xffffff, count);
                Registers[0] = (Registers[0] + count) & 0xffffff;
                Registers[1] += count;
                remaining -= count;
            }
            if (remaining == 0)
            {
                Registers[4] = (Registers[4] & ~1u) | 8;
                bus.mi.Pending |= MI.PI;
            }
            return cycles;
        }
    }
}
