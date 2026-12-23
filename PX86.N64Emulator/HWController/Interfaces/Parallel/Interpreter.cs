using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PI
    {
        private void Transfer()
        {
            uint initialDram = Registers[0] & 0x00ffffff;
            uint total = remaining;
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.DeviceAccess(initialDram, total, !toCartridge);
            while (remaining != 0)
            {
                // ROM-to-RDRAM copies dominate PI traffic. Both buffers are
                // word-swapped, so aligned full words can be copied directly.
                uint dramStart = Registers[0] & 0x00ffffff;
                uint cartStart = Registers[1];
                if (!toCartridge && (dramStart & 3u) == 0 && (cartStart & 3u) == 0 &&
                    dramStart < RAM.InstalledRDRAMSize && cartStart >= 0x10000000u)
                {
                    uint offset = cartStart - 0x10000000u;
                    if (offset < (uint)bus.cartridge.ROMSize)
                    {
                        uint bytes = Math.Min(remaining, Math.Min(RAM.InstalledRDRAMSize - dramStart,
                            (uint)bus.cartridge.ROMSize - offset)) & ~3u;
                        if (bytes != 0)
                        {
                            fixed (byte* rom = bus.cartridge.ROM)
                                NativeMemory.Copy(rom + offset, RAM.RDRAMPtr + dramStart, bytes);
                            Registers[0] = (Registers[0] + bytes) & 0x00ffffff;
                            Registers[1] += bytes;
                            remaining -= bytes;
                            continue;
                        }
                    }
                }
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
                Registers[0] = (Registers[0] + count) & 0xffffff;
                Registers[1] += count;
                remaining -= count;
            }
            // Invalidate the entire populated destination range once, rather
            // than invalidating two bytes for every ROM halfword.
            if (!toCartridge)
            {
                uint beforeWrap = Math.Min(total, 0x01000000u - initialDram);
                if (initialDram < RAM.InstalledRDRAMSize)
                    JITx86_VR4300.InvalidatePhysicalWrite(initialDram, Math.Min(beforeWrap, RAM.InstalledRDRAMSize - initialDram));
                if (total > beforeWrap)
                    JITx86_VR4300.InvalidatePhysicalWrite(0, Math.Min(total - beforeWrap, RAM.InstalledRDRAMSize));
            }

        }
    }
}
