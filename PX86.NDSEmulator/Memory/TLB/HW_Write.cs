using PX86.NDSEmulator.HWController;

namespace PX86.NDSEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int HW_Write_ARM9(uint pAddr, byte* mem8, int bits, uint value, bool dma = false)
        {
            if (bits != 8 && bits != 16 && bits != 32) return -2;
            int shift = (int)(pAddr & 3) * 8;
            uint mask = (uint.MaxValue >> (32 - bits)) << shift;
            uint data = (value << shift) & mask;
            switch (pAddr & ~3u)
            {
                // Unpopulated word slots in the original NDS ARM9 I/O map.
                // Keep defined device registers in their own cases below.
                case 0x058: case 0x05C:
                case >= 0x070 and <= 0x0AC:
                case >= 0x0F0 and <= 0x0FC:
                case >= 0x110 and <= 0x12C:
                case >= 0x134 and <= 0x17C:
                case >= 0x18C and <= 0x19C:
                case >= 0x1BC and <= 0x200:
                case 0x20C:
                case >= 0x218 and <= 0x23C:
                case >= 0x24C and <= 0x27C:
                case 0x284: case 0x288: case 0x28C:
                case >= 0x2C0 and <= 0x2FC:
                case >= 0x308 and <= 0x31C:
                case >= 0x6A4 and <= 0xFFC:
                case >= 0x1070 and <= 0x1FFC:
                case 0x320: case 0x324: case 0x328: case 0x32C:
                case 0x344: case 0x348: case 0x34C:
                case >= 0x3C0 and <= 0x3FC:
                case >= 0x474 and <= 0x47C: case >= 0x4B0 and <= 0x4BC:
                case >= 0x4D4 and <= 0x4FC: case >= 0x508 and <= 0x53C:
                case >= 0x544 and <= 0x57C: case >= 0x584 and <= 0x5BC:
                case >= 0x5CC and <= 0x5FC:
                case 0x604: case 0x608: case 0x60C:
                case >= 0x614 and <= 0x6A0:
                case 0x1004: case >= 0x1058 and <= 0x1068:
                    return 0;
                case 0x000: case >= 0x008 and <= 0x054: case 0x060: case 0x064: case 0x06C:
                case >= 0x330 and <= 0x340: case >= 0x350 and <= 0x3BC: case 0x610:
                case 0x1000: case >= 0x1008 and <= 0x1054: case 0x106C:
                    return ppu.WriteRegister(pAddr & ~3u, mem8, data, mask);
                case 0x068:
                    ppu.WriteDisplayFIFO(data, mask); return 0;
                case >= 0x400 and <= 0x470:
                case >= 0x480 and <= 0x4AC:
                case >= 0x4C0 and <= 0x4D0:
                case 0x500: case 0x504: case 0x540: case 0x580:
                case 0x5C0: case 0x5C4: case 0x5C8:
                    if (bits != 32) return -2;
                    if (dma) return ppu.geometry.WriteCommand(pAddr & ~3u, data);
                    int geometryResult = ppu.geometry.WriteCPUCommand(pAddr & ~3u, data);
                    if (ppu.geometry.CPUWritePending) arm9.BusStalled = true;
                    return geometryResult;
                case 0x600:
                    ppu.geometry.WriteStatus(data, mask); return 0;
                case >= 0x0B0 and <= 0x0DC:
                    arm9.dmac.Write(pAddr & ~3u, data, mask, arm9.Position); return 0;
                case 0x280:
                    if ((mask & 0xFFFF) == 0) return 0;
                    arm9.division.Control = (ushort)((arm9.division.Control & ~mask) | (data & 3));
                    arm9.division.Start(); return 0;
                case 0x290:
                    arm9.division.Numerator = (arm9.division.Numerator & ~(ulong)mask) | data;
                    arm9.division.Start(); return 0;
                case 0x294:
                    arm9.division.Numerator = (arm9.division.Numerator & ~((ulong)mask << 32)) | ((ulong)data << 32);
                    arm9.division.Start(); return 0;
                case 0x298:
                    arm9.division.Denominator = (arm9.division.Denominator & ~(ulong)mask) | data;
                    arm9.division.Start(); return 0;
                case 0x29C:
                    arm9.division.Denominator = (arm9.division.Denominator & ~((ulong)mask << 32)) | ((ulong)data << 32);
                    arm9.division.Start(); return 0;
                case 0x2B0:
                    if ((mask & 0xFFFF) == 0) return 0;
                    arm9.squareRoot.Control = (ushort)((arm9.squareRoot.Control & ~mask) | (data & 1));
                    arm9.squareRoot.Start(); return 0;
                case 0x2B8:
                    arm9.squareRoot.Parameter = (arm9.squareRoot.Parameter & ~(ulong)mask) | data;
                    arm9.squareRoot.Start(); return 0;
                case 0x2BC:
                    arm9.squareRoot.Parameter = (arm9.squareRoot.Parameter & ~((ulong)mask << 32)) | ((ulong)data << 32);
                    arm9.squareRoot.Start(); return 0;
                case 0x2A0: case 0x2A4: case 0x2A8: case 0x2AC: case 0x2B4: return 0;
                case >= 0x0E0 and <= 0x0EC:
                    uint* fill = (uint*)(mem8 + (pAddr & ~3u));
                    *fill = (*fill & ~mask) | data; return 0;
                case 0x004: // DISPSTAT: only control bits writable; VCOUNT is read-only.
                    mask &= 0xFFB8;
                    *(uint*)(mem8 + 0x004) = (*(uint*)(mem8 + 0x004) & ~mask) | (data & mask);
                    return 0;
                case 0x100: case 0x104: case 0x108: case 0x10C:
                    int channel = (int)((pAddr - 0x100) >> 2);
                    arm9.timers.Write(channel, data, mask);
                    return 0;
                case 0x130:
                    mask &= 0xC3FF0000;
                    *(uint*)(mem8 + 0x130) = (*(uint*)(mem8 + 0x130) & ~mask) | (data & mask);
                    return 0;
                case 0x100000: return 0; // Read-only IPC receive port.
                case 0x100010:
                    if ((mem8[0x205] & 8) != 0) return 0;
                    if (bits != 32) return -2;
                    return cartridge.WriteData(value);
                case 0x180: ipc.WriteSync(0, data, mask); return 0;
                case 0x184: ipc.WriteControl(0, data, mask); return 0;
                case 0x188:
                    if (bits != 32) return -2;
                    ipc.Send(0, value);
                    return 0;
                case 0x1A0:
                    if ((mem8[0x205] & 8) != 0) return 0;
                    return cartridge.WriteAux(data, mask);
                case 0x1A4:
                    if ((mem8[0x205] & 8) != 0) return 0;
                    if ((data & 0x8000) != 0)
                        cartridge.ApplySeed(*(uint*)(mem8 + 0x1B0) | ((ulong)(mem8[0x1B8] & 0x7F) << 32),
                            *(uint*)(mem8 + 0x1B4) | ((ulong)(mem8[0x1BA] & 0x7F) << 32));
                    return cartridge.WriteControl((cartridge.ROMControl & ~mask) | data, arm9.cpuio);
                case 0x1A8: case 0x1AC:
                    if ((mem8[0x205] & 8) != 0) return 0;
                    fixed (byte* p = cartridge.Command)
                    {
                        uint* word = (uint*)(p + ((pAddr & ~3u) - 0x1A8));
                        *word = (*word & ~mask) | data;
                    }
                    return 0;
                case 0x1B0: case 0x1B4: case 0x1B8:
                    if ((mem8[0x205] & 8) != 0) return 0;
                    uint* seed = (uint*)(mem8 + (pAddr & ~3u));
                    if ((pAddr & ~3u) == 0x1B8) mask &= 0x007F007F;
                    *seed = (*seed & ~mask) | (data & mask);
                    return 0;
                case 0x204:
                    {
                        mask &= 0xE8FF;
                        ushort* control = (ushort*)(mem8 + 0x204);
                        ushort previous = *control;
                        *control = (ushort)((previous & ~mask) | (data & mask));
                        ushort* other = (ushort*)(pointers[ARM7_HW] + 0x204);
                        *other = (ushort)((*other & 0x7F) | (*control & 0xFF80));
                        uint changed = (uint)(previous ^ *control);
                        if ((changed & 0x8C) != 0) UpdateSlot2();
                        if ((changed & 0x80) != 0) arm7.tlb.UpdateSlot2();
                        return 0;
                    }
                case 0x208:
                    if ((mask & 1) != 0) arm9.cpuio.IME = (data & 1) != 0;
                    return 0;
                case 0x210:
                    arm9.cpuio.IE = ((arm9.cpuio.IE & ~mask) | data) & 0x003F3F7Fu;
                    return 0;
                case 0x214: arm9.cpuio.IF &= ~data; return 0;
                case 0x304:
                    mask &= 0x820F;
                    *(ushort*)(mem8 + 0x304) = (ushort)((*(ushort*)(mem8 + 0x304) & ~mask) | (data & mask));
                    return 0;
                case 0x240: case 0x244: case 0x248:
                    uint bankWord = pAddr & ~3u;
                    uint bankMask = bankWord == 0x240 ? 0x9F9F9B9Bu : bankWord == 0x244 ? 0x039F9F87u : 0x00008383u;
                    mask &= bankMask;
                    uint* bankControl = (uint*)(mem8 + bankWord);
                    uint oldBankControl = *bankControl;
                    uint newBankControl = (oldBankControl & ~mask) | (data & mask);
                    if (newBankControl == oldBankControl) return 0;
                    // Queued display-capture lines are rendered with the mapping
                    // they were displayed under.
                    ppu.FlushCapture();
                    *bankControl = newBankControl;
                    uint bankChanges = oldBankControl ^ *bankControl;
                    // Texture banks A-G are inaccessible to CPU/DMA while mapped
                    // for 3D. Invalidate on either end of a texture mapping change,
                    // including temporary remaps between two captured scanlines.
                    if (bankWord != 0x248)
                    {
                        int banks = bankWord == 0x240 ? 4 : 3;
                        for (int i = 0; i < banks; i++)
                        {
                            uint before = (oldBankControl >> (i * 8)) & 255;
                            uint after = (*bankControl >> (i * 8)) & 255;
                            if (before != after && ((before & 0x87) == 0x83 || (after & 0x87) == 0x83))
                            {
                                ppu.CaptureRenderer?.InvalidateCapture();
                                break;
                            }
                        }
                    }
                    if (bankWord == 0x244 && (bankChanges & 0x03000000u) != 0)
                    {
                        pointers[ARM7_HW][0x241] = mem8[0x247];
                        UpdateARM9WRAM(mem8[0x247]);
                        arm7.tlb.Initialize_ARM7_WRAM(mem8[0x247]);
                        if (arm7.tlb.WatchesMarked) arm7.tlb.MarkWatches(0x3000, 0x3800, true);
                    }
                    if (bankWord != 0x244 || (bankChanges & 0x00FFFFFFu) != 0)
                        UpdateARM9VRAM();
                    // ARM7 can only see banks C/D in MST 2; unrelated bank
                    // switches must not rebuild its aperture.
                    if (bankWord == 0x240 && (bankChanges & 0xFFFF0000u) != 0)
                    {
                        pointers[ARM7_HW][0x240] = (byte)(((mem8[0x242] & 0x87) == 0x82 ? 1 : 0) | ((mem8[0x243] & 0x87) == 0x82 ? 2 : 0));
                        arm7.tlb.MapVRAMBanks();
                        // While a bank is the ARM7's, only its own stores and DMA write it, and
                        // those invalidate. What the ARM9 or display capture wrote before counts here.
                        arm7.InvalidateICacheVRAM();
                        if (arm7.tlb.WatchesMarked) arm7.tlb.MarkWatches(0x6000, 0x7000, true);
                    }
                    return 0;
                case 0x300:
                    if ((mask & 0xFF) != 0) mem8[0x300] = (byte)((mem8[0x300] & 1) | (data & 1));
                    return 0;
                default: return -2;
            }
        }

        public int HW_Write_ARM7(uint pAddr, byte* mem8, int bits, uint value)
        {
            if (bits != 8 && bits != 16 && bits != 32) return -2;
            int shift = (int)(pAddr & 3) * 8;
            uint mask = (uint.MaxValue >> (32 - bits)) << shift;
            uint data = (value << shift) & mask;
            switch (pAddr & ~3u)
            {
                // Original DS ARM7 has no 2D/3D engine, DMA fill registers or math unit.
                // Unpopulated word slots in the ordinary ARM7 I/O pages.
                case 0x000:
                case >= 0x008 and <= 0x0AC:
                case >= 0x0E0 and <= 0x0FC:
                case >= 0x110 and <= 0x11C:
                case 0x124: case 0x12C:
                case >= 0x13C and <= 0x17C:
                case >= 0x18C and <= 0x19C:
                case 0x1BC:
                case >= 0x1C4 and <= 0x200:
                case 0x20C:
                case >= 0x218 and <= 0x23C:
                case >= 0x244 and <= 0x2FC:
                case >= 0x30C and <= 0x3FC:
                case 0x50C:
                case >= 0x520 and <= 0x107C:
                case >= 0x1084 and <= 0x1FFC:
                    return 0;
                case >= 0x800000 and < 0x810000:
                    return arm7.wifi.Write(pAddr - 0x800000, bits, value);
                case >= 0x400 and <= 0x508:
                case 0x510: case 0x514: case 0x518: case 0x51C:
                    arm7.spu.Write(pAddr & ~3u, data, mask); return 0;
                case 0x1080: return 0; // DS Lite firmware debug port; no readable state.
                case 0x120: case 0x128:
                    uint* sio = (uint*)(mem8 + (pAddr & ~3u));
                    *sio = (*sio & ~mask) | data;
                    return 0;
                case >= 0x0B0 and <= 0x0DC:
                    arm7.dmac.Write(pAddr & ~3u, data, mask, arm7.Position); return 0;
                case 0x134:
                    uint* rcnt = (uint*)(mem8 + 0x134);
                    mask &= 0xFFFF;
                    *rcnt = (*rcnt & ~mask) | (data & mask); return 0;
                case 0x138: arm7.rtc.Write((ushort)data, (ushort)mask); return 0;
                case 0x240: return 0; // VRAMSTAT / WRAMSTAT are read-only.
                case 0x004: // DISPSTAT: only control bits writable; VCOUNT is read-only.
                    mask &= 0xFFB8;
                    *(uint*)(mem8 + 0x004) = (*(uint*)(mem8 + 0x004) & ~mask) | (data & mask);
                    return 0;
                case 0x100: case 0x104: case 0x108: case 0x10C:
                    int channel = (int)((pAddr - 0x100) >> 2);
                    arm7.timers.Write(channel, data, mask);
                    return 0;
                case 0x130:
                    mask &= 0xC3FF0000;
                    *(uint*)(mem8 + 0x130) = (*(uint*)(mem8 + 0x130) & ~mask) | (data & mask);
                    return 0;
                case 0x100000: return 0; // Read-only IPC receive port.
                case 0x100010:
                    if ((mem8[0x205] & 8) == 0) return 0;
                    if (bits != 32) return -2;
                    return cartridge.WriteData(value);
                case 0x180: ipc.WriteSync(1, data, mask); return 0;
                case 0x184: ipc.WriteControl(1, data, mask); return 0;
                case 0x188:
                    if (bits != 32) return -2;
                    ipc.Send(1, value);
                    return 0;
                case 0x1A0:
                    if ((mem8[0x205] & 8) == 0) return 0;
                    return cartridge.WriteAux(data, mask);
                case 0x1A4:
                    if ((mem8[0x205] & 8) == 0) return 0;
                    if ((data & 0x8000) != 0)
                        cartridge.ApplySeed(*(uint*)(mem8 + 0x1B0) | ((ulong)(mem8[0x1B8] & 0x7F) << 32),
                            *(uint*)(mem8 + 0x1B4) | ((ulong)(mem8[0x1BA] & 0x7F) << 32));
                    return cartridge.WriteControl((cartridge.ROMControl & ~mask) | data, arm7.cpuio);
                case 0x1A8: case 0x1AC:
                    if ((mem8[0x205] & 8) == 0) return 0;
                    fixed (byte* p = cartridge.Command)
                    {
                        uint* word = (uint*)(p + ((pAddr & ~3u) - 0x1A8));
                        *word = (*word & ~mask) | data;
                    }
                    return 0;
                case 0x1B0: case 0x1B4: case 0x1B8:
                    if ((mem8[0x205] & 8) == 0) return 0;
                    uint* seed = (uint*)(mem8 + (pAddr & ~3u));
                    if ((pAddr & ~3u) == 0x1B8) mask &= 0x007F007F;
                    *seed = (*seed & ~mask) | (data & mask);
                    return 0;
                case 0x204:
                    {
                        mask &= 0x003F007F;
                        if ((*(ushort*)(mem8 + 0x304) & 2) == 0) mask &= 0x0000FFFF;
                        uint* control = (uint*)(mem8 + 0x204);
                        uint previous = *control;
                        *control = (previous & ~mask) | (data & mask);
                        if (((previous ^ *control) & 0x0C) != 0) UpdateSlot2();
                        return 0;
                    }
                case 0x208:
                    if ((mask & 1) != 0) arm7.cpuio.IME = (data & 1) != 0;
                    return 0;
                case 0x210:
                    arm7.cpuio.IE = ((arm7.cpuio.IE & ~mask) | data) & 0x01DF3FFFu;
                    return 0;
                case 0x214: arm7.cpuio.IF &= ~data; return 0;
                case 0x304:
                    mask &= 3;
                    *(ushort*)(mem8 + 0x304) = (ushort)((*(ushort*)(mem8 + 0x304) & ~mask) | (data & mask));
                    arm7.spu.SetPower((*(ushort*)(mem8 + 0x304) & 1) != 0);
                    arm7.wifi.SetPower((*(ushort*)(mem8 + 0x304) & 2) != 0);
                    return 0;
                case 0x1C0:
                    if ((mask & 0xFFFF) != 0)
                        spi.WriteControl((ushort)((spi.Control & ~mask) | data));
                    if ((mask & 0xFF0000) != 0)
                        return spi.Transfer((byte)(data >> 16));
                    return 0;
                case 0x300:
                    if ((mask & 0xFF) != 0 && arm7.Position < 0x4000)
                        mem8[0x300] |= (byte)(data & 1);
                    if ((mask & 0xFF00) != 0)
                    {
                        switch (data & 0xC000)
                        {
                            case 0: mem8[0x301] = 0; break;
                            case 0x8000:
                                mem8[0x301] = 0x80;
                                arm7.Halted = true;
                                break;
                            default: return -2; // GBA mode and sleep remain unavailable.
                        }
                    }
                    return 0;
                case 0x308:
                    if (arm7.Position < 0x4000 && *(ushort*)(mem8 + 0x308) == 0)
                        *(ushort*)(mem8 + 0x308) = (ushort)(data & 0xFFFE);
                    return 0;
                default: return -2;
            }
        }

    }
}
