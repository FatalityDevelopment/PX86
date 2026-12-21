using PX86.NDSEmulator.Memory;
using PX86.NDSEmulator.HWController;
using ARM9Processor = PX86.NDSEmulator.ARM9.ARM9;
using ARM7Processor = PX86.NDSEmulator.ARM7.ARM7;

internal static unsafe class Program
{
    private static int Main(string[] args)
    {
        PX86.UnifiedMemory.Require(MemoryLayout.TOTAL);
        PX86.UnifiedMemory.Allocate();
        using ARM9Processor arm9 = new ARM9Processor();
        using ARM7Processor arm7 = new ARM7Processor();
        arm9.Init();
        arm7.Init();
        HWController hw = new(arm9, arm7);
        if (args.Length != 0) return Boot(args, arm9, arm7, hw);
        Firmware firmware = hw.firmware;
        SPI spi = hw.spi;
        Cartridge cartridge = hw.cartridge;
        const uint address = 0x02000000;
        // MOV r0,#1, using the same physical code from both processors.
        if (arm9.tlb.TLB_Write(address, 32, 0xE3A00001) != 0) return 1;
        arm9.Position = arm7.Position = address;
        if (arm9.RunX(1) != 1 || arm7.RunX(1) != 1) return 2;
        if (arm9.GPr[0].u32 != 1 || arm7.GPr[0].u32 != 1) return 3;
        int cached9 = arm9.CacheCounter, cached7 = arm7.CacheCounter;
        arm9.Position = arm7.Position = address + 0x400000;
        if (arm9.RunX(1) != 1 || arm7.RunX(1) != 1) return 4;
        if (arm9.CacheCounter != cached9 || arm7.CacheCounter != cached7) return 5;
        // Overwrite through the other processor's mirrored address.
        if (arm7.tlb.TLB_Write(address + 0x400000, 32, 0xE3A00002) != 0) return 6;
        if (ARM9Processor.ARM9_RAM_Cache[0].Width != 0 || ARM7Processor.ARM7_RAM_Cache[0].Width != 0) return 7;
        arm9.Position = arm7.Position = address;
        if (arm9.RunX(1) != 1 || arm7.RunX(1) != 1) return 8;
        if (arm9.GPr[0].u32 != 2 || arm7.GPr[0].u32 != 2) return 9;
        // A Thumb instruction starting at the second halfword must have its own entry.
        if (arm9.tlb.TLB_Write(address + 2, 16, 0x2003) != 0) return 10;
        *arm9.CPSR |= ARM9Processor.T;
        *arm7.CPSR |= ARM7Processor.T;
        arm9.Position = arm7.Position = address + 2;
        if (arm9.RunX(1) != 1 || arm7.RunX(1) != 1) return 11;
        if (arm9.GPr[0].u32 != 3 || arm7.GPr[0].u32 != 3) return 12;
        if (ARM9Processor.ARM9_RAM_Cache[1].Width != 2 || ARM7Processor.ARM7_RAM_Cache[1].Width != 2) return 13;
        // Shared-WRAM split, private ARM7 WRAM, and cross-processor ownership.
        if (arm9.tlb.TLB_Write(0x04000247, 8, 1) != 0) return 14;
        if (arm9.tlb.TLB_Write(0x03000000, 32, 0x11223344) != 0) return 15;
        if (arm7.tlb.TLB_Write(0x03000000, 32, 0x55667788) != 0) return 16;
        if (arm9.tlb.TLB_Read(0x03004000, 32, out uint a) != 0 || a != 0x11223344) return 17;
        if (arm7.tlb.TLB_Read(0x03004000, 32, out uint b) != 0 || b != 0x55667788) return 18;
        // WRAMCNT is routed through the ARM9 hardware page, not ordinary RAM.
        if (arm9.tlb.TLB_Read(0x04000247, 8, out uint cnt) != 0 || cnt != 1) return 19;
        if (arm7.tlb.TLB_Read(0x04000241, 8, out uint stat) != 0 || stat != 1) return 20;
        if (arm7.tlb.TLB_Write(0x04000241, 8, 3) != 0) return 21;
        if (arm9.tlb.TLB_Write(0x04000247, 8, 2) != 0) return 22;
        if (arm9.tlb.TLB_Read(0x03000000, 32, out a) != 0 || a != 0x55667788) return 23;
        if (arm7.tlb.TLB_Read(0x03000000, 32, out b) != 0 || b != 0x11223344) return 24;
        if (arm9.tlb.TLB_Write(0x04000247, 8, 3) != 0) return 25;
        if (arm9.tlb.TLB_Read(0x03000000, 32, out _) != -2) return 26;
        if (arm7.tlb.TLB_Read(0x03004000, 32, out b) != 0 || b != 0x11223344) return 27;
        if (arm9.tlb.TLB_Write(0x04000247, 8, 0) != 0) return 28;
        if (arm7.tlb.TLB_Write(0x03800000, 32, 0x12345678) != 0) return 29;
        if (arm7.tlb.TLB_Read(0x03000000, 32, out b) != 0 || b != 0x12345678) return 30;
        if (arm9.tlb.TLB_Read(0x03004000, 32, out a) != 0 || a != 0x11223344) return 31;
        if (arm9.tlb.TLB_Read(0x04000241, 8, out a) != 0 || a != 0) return 32;
        if (arm7.tlb.TLB_Read(0x04000247, 8, out a) != 0 || a != 0) return 33;
        if (arm9.tlb.TLB_Write(0xFFFF0000, 32, 1) != 0) return 34;
        if (arm7.tlb.TLB_Write(0, 32, 1) != 0) return 35;
        if (arm9.tlb.TLB_Read(0x01000000, 32, out _) != -2) return 36;
        // CP15 read ID, TCM configuration, and physical aliases.
        *arm9.CPSR &= ~ARM9Processor.T;
        if (arm9.tlb.TLB_Write(address, 32, 0xEE100F10) != 0) return 37; // MRC p15,0,r0,c0,c0,0
        arm9.Position = address;
        if (arm9.RunX(1) != 1 || arm9.GPr[0].u32 != 0x41059461) return 38;
        arm9.tlb.MapTCM(0x50000, 0x027C000A, 0x20);
        if (arm9.tlb.TLB_Write(0, 32, 0xE3A00009) != 0) return 39;
        arm9.Position = 0x8000;
        if (arm9.RunX(1) != 1 || arm9.GPr[0].u32 != 9) return 40;
        if (arm9.tlb.TLB_Write(0x027C0000, 32, 0x12345678) != 0) return 41;
        if (arm9.tlb.TLB_Read(0x027C0000, 32, out a) != 0 || a != 0x12345678) return 42;
        // DTCM doesn't replace the instruction mapping.
        if (arm9.tlb.fetchTable[0x027C0000 >> 12].region != TLB.MAIN_RAM) return 43;
        arm9.tlb.MapTCM(0, 0, 0);
        if (arm9.tlb.TLB_Read(0, 32, out _) != -2) return 44;
        if (arm9.tlb.TLB_Write(0x04000180, 16, 0x0A00) != 0) return 45;
        if (arm7.tlb.TLB_Read(0x04000180, 16, out a) != 0 || (a & 15) != 10) return 46;
        if (arm9.tlb.TLB_Write(0x04000184, 16, 0x8000) != 0 || arm7.tlb.TLB_Write(0x04000184, 16, 0x8400) != 0) return 47;
        if (arm9.tlb.TLB_Write(0x04000188, 32, 0xC0FFEE01) != 0) return 48;
        if ((arm7.cpuio.IF & (1u << 18)) == 0) return 49;
        if (arm7.tlb.TLB_Read(0x04100000, 32, out a) != 0 || a != 0xC0FFEE01) return 50;
        // SPI busy timing and firmware READ transaction.
        firmware.Data = new byte[0x40000];
        firmware.Data[0x123] = 0xA5;
        if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8900) != 0) return 51;
        byte[] command = [3, 0, 1, 0x23, 0];
        foreach (byte data in command)
        {
            if (arm7.tlb.TLB_Write(0x040001C2, 8, data) != 0 || (spi.Control & 0x80) == 0) return 52;
            spi.Advance(64);
        }
        if (arm7.tlb.TLB_Read(0x040001C2, 8, out a) != 0 || a != 0xA5) return 53;
        arm7.timers.Write(0, 0x00C0FFFE, uint.MaxValue);
        arm7.timers.Advance(2);
        if (arm7.timers.Counter[0] != 0xFFFE || (arm7.cpuio.IF & 8) == 0) return 54;
        // ARM9 BIOS-style unaligned word store to AUXSPICNT/AUXSPIDATA.
        cartridge.Reset();
        arm9.GPr[4].u32 = 0x04000000;
        arm9.GPr[1].u32 = 0x80;
        if (arm9.tlb.TLB_Write(address, 32, 0xE58411A1) != 0) return 55;
        arm9.Position = address;
        if (arm9.RunX(1) != 1) return 56;
        if (arm9.tlb.TLB_Read(0x040001A0, 32, out a) != 0 || a != 0) return 57;
        // Both processors share one Slot-1 device, but only the EXMEMCNT owner can access it.
        if (cartridge.backup.Configure("EEPROM 8 KiB") != 0) return 58;
        if (arm9.tlb.TLB_Write(0x040001A0, 32, 0x007F8000) != 0 ||
            arm9.tlb.TLB_Read(0x040001A0, 32, out a) != 0 || a != 0x8000) return 59;
        if (arm9.tlb.TLB_Write(0x040001A0, 16, 0xA043) != 0 ||
            arm9.tlb.TLB_Write(0x040001A3, 8, 0xFF) != 0 ||
            arm9.tlb.TLB_Read(0x040001A0, 32, out a) != 0 || a != 0xA043) return 60;
        if (arm7.tlb.TLB_Write(0x040001A0, 16, 0) != 0 ||
            arm7.tlb.TLB_Read(0x040001A0, 32, out a) != 0 || a != 0 || cartridge.AuxControl != 0xA043) return 61;
        if (arm9.tlb.TLB_Write(0x04000204, 16, 0x0800) != 0 ||
            arm9.tlb.TLB_Read(0x040001A0, 32, out a) != 0 || a != 0 ||
            arm7.tlb.TLB_Read(0x040001A0, 16, out a) != 0 || a != 0xA043) return 62;
        // Exact reported STRH r2,[r1] opcode, including ignored upper data byte.
        *arm7.CPSR &= ~ARM7Processor.T;
        arm7.GPr[1].u32 = 0x040001A2;
        arm7.GPr[2].u32 = 0xAB06;
        if (arm7.tlb.TLB_Write(0x040001A0, 16, 0xA000) != 0 ||
            arm7.tlb.TLB_Write(address, 32, 0xE1C120B0) != 0) return 63;
        arm7.Position = address;
        if (arm7.RunX(1) != 1 || (cartridge.AuxControl & 0x80) == 0) return 64;
        cartridge.Advance(63);
        if ((cartridge.AuxControl & 0x80) == 0) return 65;
        cartridge.Advance(1);
        if ((cartridge.AuxControl & 0x80) != 0 ||
            arm7.tlb.TLB_Read(0x040001A2, 16, out a) != 0 || a != 0xFF) return 66;
        // Status, page write, completion, readback via real ARM7 MMIO.
        if (!AuxTransaction(arm7.tlb, cartridge, [5, 0], out a) || a != 2) return 269;
        if (!AuxTransaction(arm7.tlb, cartridge, [2, 0, 0x1F, 0xA5, 0x5A], out a) ||
            cartridge.backup.Data[0x1F] != 0xA5 || cartridge.backup.Data[0] != 0x5A) return 270;
        if (!AuxTransaction(arm7.tlb, cartridge, [5, 0], out a) || a != 1) return 271;
        cartridge.Advance(200000);
        if (!AuxTransaction(arm7.tlb, cartridge, [3, 0, 0x1F, 0], out a) || a != 0xA5) return 272;
        if (!AuxTransaction(arm7.tlb, cartridge, [2, 0, 0x1F, 0], out a) || cartridge.backup.Data[0x1F] != 0xA5) return 273;
        if (arm7.tlb.TLB_Write(0x040001A0, 16, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000204, 16, 0) != 0) return 274;
        cartridge.Reset();
        if (cartridge.backup.Data[0x1F] != 0xA5 || arm9.tlb.TLB_Read(0x040001A0, 32, out a) != 0 || a != 0) return 275;
        // Reported Thumb STRB r0,[r4,#8] must clock the real RTC port.
        arm7.GPr[0].u32 = 0x70;
        arm7.GPr[4].u32 = 0x04000130;
        *arm7.CPSR |= ARM7Processor.T;
        if (arm7.tlb.TLB_Write(address, 16, 0x7220) != 0) return 67;
        arm7.Position = address;
        if (arm7.RunX(1) != 1) return 68;
        // Select, send status-1 read command LSB first, then read eight bits.
        const uint rtc = 0x04000138;
        if (arm7.tlb.TLB_Write(rtc, 8, 0x72) != 0 || arm7.tlb.TLB_Write(rtc, 8, 0x76) != 0) return 69;
        for (int i = 0; i < 8; i++)
        {
            uint bit = (0x86u >> i) & 1;
            if (arm7.tlb.TLB_Write(rtc, 8, 0x74 | bit) != 0 || arm7.tlb.TLB_Write(rtc, 8, 0x76 | bit) != 0) return 70;
        }
        uint rtcStatus = 0;
        for (int i = 0; i < 8; i++)
        {
            if (arm7.tlb.TLB_Write(rtc, 8, 0x64) != 0 || arm7.tlb.TLB_Write(rtc, 8, 0x66) != 0 || arm7.tlb.TLB_Read(rtc, 8, out a) != 0) return 71;
            rtcStatus |= (a & 1) << i;
        }
        if (rtcStatus != 2 || arm7.tlb.TLB_Write(rtc, 8, 0x62) != 0) return 72;
        // Signed division, busy timing, and divide-by-zero flags.
        if (arm9.tlb.TLB_Write(0x04000290, 32, unchecked((uint)-17)) != 0 || arm9.tlb.TLB_Write(0x04000298, 32, 5) != 0) return 73;
        arm9.division.Advance(17);
        if ((arm9.division.Control & 0x8000) == 0) return 74;
        arm9.division.Advance(1);
        if (arm9.division.Quotient != unchecked((ulong)-3L) || arm9.division.Remainder != unchecked((ulong)-2L)) return 75;
        if (arm9.tlb.TLB_Write(0x04000298, 32, 0) != 0) return 76;
        arm9.division.Advance(18);
        if (arm9.division.Quotient != 0xFFFFFFFF00000001UL || (arm9.division.Control & 0xC000) != 0x4000) return 77;
        if (arm9.tlb.TLB_Write(0x040002B0, 16, 1) != 0 || arm9.tlb.TLB_Write(0x040002B8, 32, uint.MaxValue) != 0 || arm9.tlb.TLB_Write(0x040002BC, 32, uint.MaxValue) != 0) return 78;
        arm9.squareRoot.Advance(13);
        if (arm9.squareRoot.Result != uint.MaxValue) return 79;
        // DMA writes into already-cached instructions invalidate both caches.
        arm9.tlb.TLB_Write(address, 32, 0xE3A00001);
        arm9.tlb.TLB_Write(address + 0x100, 32, 0xE3A00002);
        *arm9.CPSR &= ~ARM9Processor.T;
        *arm7.CPSR &= ~ARM7Processor.T;
        arm9.Position = arm7.Position = address;
        if (arm9.RunX(1) != 1 || arm7.RunX(1) != 1) return 80;
        if (arm9.tlb.TLB_Write(0x040000B0, 32, address + 0x100) != 0 || arm9.tlb.TLB_Write(0x040000B4, 32, address) != 0 || arm9.tlb.TLB_Write(0x040000B8, 32, 0xC4000001) != 0) return 81;
        if (arm9.dmac.Advance(1, false) != 0 || (arm9.cpuio.IF & 0x100) == 0) return 82;
        if (ARM9Processor.ARM9_RAM_Cache[0].Width != 0 || ARM7Processor.ARM7_RAM_Cache[0].Width != 0) return 83;
        if (arm7.tlb.TLB_Read(address, 32, out a) != 0 || a != 0xE3A00002) return 84;
        // VRAM banks A/B overlap: writes broadcast, reads OR; LCDC exposes each bank.
        if (arm9.tlb.TLB_Write(0x04000240, 16, 0x8181) != 0 || arm9.tlb.TLB_Write(0x06000000, 32, 0x12345678) != 0) return 85;
        if (arm9.tlb.TLB_Write(0x04000240, 16, 0x8080) != 0) return 86;
        if (arm9.tlb.TLB_Read(0x06800000, 32, out a) != 0 || a != 0x12345678 || arm9.tlb.TLB_Read(0x06820000, 32, out b) != 0 || b != a) return 87;
        arm9.tlb.TLB_Write(0x06800000, 32, 1);
        arm9.tlb.TLB_Write(0x06820000, 32, 2);
        arm9.tlb.TLB_Write(0x04000240, 16, 0x8181);
        if (arm9.tlb.TLB_Read(0x06000000, 32, out a) != 0 || a != 3) return 88;
        // ARM7-owned VRAM C has byte writes, and is removed from ARM9 LCDC space.
        if (arm9.tlb.TLB_Write(0x04000242, 8, 0x82) != 0 || arm7.tlb.TLB_Write(0x06000000, 8, 0xAB) != 0) return 89;
        if (arm7.tlb.TLB_Read(0x04000240, 8, out a) != 0 || a != 1 || arm7.tlb.TLB_Read(0x06000000, 8, out b) != 0 || b != 0xAB) return 90;
        // STRB lr,[r12,#0x301]: exercise both the stale-base and valid HALTCNT paths.
        // Synthetic code: no proprietary BIOS contents included in the tests.
        *arm7.CPSR &= ~ARM7Processor.T;
        *arm7.CPSR |= ARM7Processor.I;
        arm7.cpuio.Reset();
        arm7.Halted = false;
        arm7.GPr[12].u32 = 0x1000;
        arm7.GPr[14].u32 = 0x80;
        RAM.ARM7_BIOS[0x1301] = 0xA5;
        if (arm7.tlb.TLB_Write(address, 32, 0xE5CCE301) != 0) return 91;
        arm7.Position = address;
        if (arm7.RunX(1) != 1 || arm7.Halted || RAM.ARM7_BIOS[0x1301] != 0xA5) return 92;
        arm7.GPr[12].u32 = 0x4000;
        arm7.Position = address;
        if (arm7.RunX(1) != 1 || arm7.Halted) return 93;
        arm7.GPr[12].u32 = 0x04000000;
        arm7.Position = address;
        if (arm7.RunX(1) != 1 || !arm7.Halted) return 94;
        if (arm7.tlb.TLB_Read(0x04000301, 8, out a) != 0 || a != 0x80) return 95;
        if (arm7.RunX(8) != 8 || arm7.Position != address + 4) return 96;
        if (arm7.tlb.TLB_Write(address + 4, 32, 0xE3A00009) != 0) return 97;
        arm7.cpuio.IE = 1;
        arm7.cpuio.IF = 1;
        if (arm7.RunX(1) != 1 || arm7.Halted || arm7.GPr[0].u32 != 9) return 98;
        // BIOSPROT applies only to the ROM data-read path. RAM cannot see BIOS contents.
        if (arm7.tlb.TLB_Read(0x1301, 8, out a) != 0 || a != 0xFF) return 99;
        arm7.GPr[15].u32 = 0x2F30; // visible PC for an ARM instruction in BIOS
        if (arm7.tlb.TLB_Read(0x1301, 8, out a) != 0 || a != 0xA5) return 100;
        arm7.Position = 0x2F28;
        if (arm7.tlb.TLB_Write(0x04000308, 16, 0x1401) != 0) return 101;
        if (arm7.tlb.TLB_Read(0x1301, 8, out a) != 0 || a != 0xFF) return 102;
        if (arm7.tlb.TLB_Write(0x04000308, 16, 0) != 0 || arm7.tlb.TLB_Read(0x04000308, 16, out a) != 0 || a != 0x1400) return 103;
        // Unsupported devices still fail, with exact bus address and mapping type.
        arm7.GPr[12].u32 = 0x0F000000;
        arm7.Position = address;
        if (arm7.RunX(1) != -2 || arm7.tlb.LastAccessAddress != 0x0F000301 ||
            arm7.tlb.LastAccessWidth != 8 || !arm7.tlb.LastAccessWrite || arm7.tlb.LastAccessType != TLB.RAM_TYPE_UNMAPPED) return 104;
        if (arm7.tlb.TLB_Write(0x04000400, 32, 0x80000000) != 0 ||
            arm7.tlb.TLB_Read(0x04000400, 32, out a) != 0 || a != 0x80000000) return 105;
        arm7.tlb.TLB_Write(0x04000400, 32, 0);
        // ARM9 WFI depends on IME; ARM7 HALTCNT does not.
        *arm9.CPSR |= ARM9Processor.I;
        arm9.cpuio.IE = arm9.cpuio.IF = 1;
        arm9.cpuio.IME = false;
        arm9.Halted = true;
        arm9.Position = address + 4;
        if (arm9.RunX(8) != 8 || !arm9.Halted || arm9.Position != address + 4) return 106;
        arm9.cpuio.IME = true;
        if (arm9.RunX(1) != 1 || arm9.Halted || arm9.GPr[0].u32 != 9) return 107;
        // DS Lite firmware's 0x04001080 debug port is not an ARM9 display register.
        if (arm7.tlb.TLB_Write(0x04001080, 16, 0xFFFF) != 0 ||
            arm7.tlb.TLB_Read(0x04001080, 16, out a) != 0 || a != 0) return 108;
        if (arm9.tlb.TLB_Write(0x04000000, 32, 0x00010100) != 0 ||
            arm9.tlb.TLB_Write(0x04001000, 32, 0x00010200) != 0) return 109;
        if (arm9.tlb.TLB_Read(0x04000000, 32, out a) != 0 || a != 0x00010100 ||
            arm9.tlb.TLB_Read(0x04001000, 32, out b) != 0 || b != 0x00010200) return 110;
        if (arm9.tlb.TLB_Write(0x04000240, 16, 0x8181) != 0) return 111;
        PPU ppu = hw.ppu;
        ppu.Reset();
        ppu.CaptureVRAM(arm9.tlb);
        fixed (byte* frame = ppu.FrameState)
        {
            int* mappings = (int*)(frame + PPU.MappingOffset);
            if (mappings[0] != 0 || mappings[1] != 0x20000 || mappings[2] != -1) return 112;
        }
        for (int i = 0; i < (PPU.ScanlineCycles * PPU.ScreenHeight + 63) / 64; i++) ppu.Advance(64);
        if (ppu.Frames != 1) return 113;
        fixed (byte* frame = ppu.FrameState)
        {
            if (*(uint*)(frame + PPU.ScanlineOffset) != 0x00010100 ||
                *(uint*)(frame + PPU.ScanlineOffset + 0x80) != 0x00010200) return 114;
        }
        // ARM7 BIOS LDRH r2,[r3] at 0x2F70 and sound-bias register masks.
        arm7.spu.Reset();
        arm7.cpuio.IE = arm7.cpuio.IF = 0;
        arm7.Halted = false;
        if (arm7.tlb.TLB_Write(address, 16, 0x881A) != 0) return 115;
        *arm7.CPSR |= ARM7Processor.T;
        arm7.GPr[3].u32 = 0x04000504;
        arm7.Position = address;
        if (arm7.RunX(1) != 1 || arm7.GPr[2].u32 != 0) return 116;
        if (arm7.tlb.TLB_Write(0x04000504, 16, 0xFFFF) != 0 ||
            arm7.tlb.TLB_Read(0x04000504, 16, out a) != 0 || a != 0x3FF) return 117;
        if (arm7.tlb.TLB_Write(0x04000504, 16, 0x200) != 0 ||
            arm7.tlb.TLB_Write(0x04000500, 16, 0x807F) != 0) return 118;
        // PCM16 one-shot, left speaker, sixteen-byte source, 1024-cycle period.
        for (uint i = 0; i < 16; i += 2)
            if (arm7.tlb.TLB_Write(address + 0x100 + i, 16, 0x4000) != 0) return 119;
        if (arm7.tlb.TLB_Write(0x04000404, 32, address + 0x100) != 0 ||
            arm7.tlb.TLB_Write(0x04000408, 32, 0xFE00) != 0 ||
            arm7.tlb.TLB_Write(0x0400040C, 32, 4) != 0 ||
            arm7.tlb.TLB_Write(0x04000400, 32, 0xB000007F) != 0) return 120;
        // The active-channel mask is derived, not serialized. Restore a running
        // channel and verify that its very next timer event is still processed.
        using (var soundState = new MemoryStream())
        {
            using var writer = new BinaryWriter(soundState, System.Text.Encoding.UTF8, true);
            arm7.spu.WriteState(writer);
            writer.Flush();
            arm7.spu.Reset();
            soundState.Position = 0;
            using var reader = new BinaryReader(soundState, System.Text.Encoding.UTF8, true);
            arm7.spu.ReadState(reader);
        }
        if (arm7.spu.Advance(1024) != 0 || arm7.spu.Left != 0x4000 || arm7.spu.Right != 0) return 121;
        if (arm7.spu.Advance(8192) != 0 ||
            arm7.tlb.TLB_Read(0x04000400, 32, out a) != 0 || (a & 0x80000000) != 0) return 122;
        // ARM7 wireless register bus, including the reported Thumb STRH r1,[r0].
        byte[] wifiFirmware = new byte[0x40000];
        wifiFirmware[0x1D] = 0x20; wifiFirmware[0x40] = 2;
        arm7.wifi.Reset(wifiFirmware);
        arm7.cpuio.IE = arm7.cpuio.IF = 0;
        if (arm7.tlb.TLB_Write(0x04000304, 16, 3) != 0) return 123;
        if (arm7.tlb.TLB_Read(0x04808000, 16, out a) != 0 || a != 0xC340) return 124;
        if (arm7.tlb.TLB_Write(address, 16, 0x8001) != 0) return 125;
        arm7.GPr[0].u32 = 0x04808036; arm7.GPr[1].u32 = 1;
        arm7.Position = address;
        if (arm7.RunX(1) != 1 || arm7.tlb.TLB_Read(0x04800036, 16, out a) != 0 || a != 1) return 126;
        if (arm7.tlb.TLB_Write(0x04808036, 16, 0) != 0 || arm7.tlb.TLB_Write(0x04808004, 16, 1) != 0) return 127;
        if (arm7.tlb.TLB_Write(0x04808012, 16, 0x0800) != 0 || arm7.tlb.TLB_Write(0x0480803C, 16, 2) != 0) return 128;
        if ((arm7.cpuio.IF & (1u << 24)) == 0 || arm7.tlb.TLB_Read(0x04808010, 16, out a) != 0 || a != 0x800) return 129;
        if (arm7.tlb.TLB_Write(0x04808010, 16, 0x800) != 0 || arm7.tlb.TLB_Read(0x04808010, 16, out a) != 0 || a != 0) return 130;
        if (arm7.tlb.TLB_Write(0x04804000, 32, 0x44332211) != 0 || arm7.tlb.TLB_Write(0x04804000, 8, 0xFF) != 0 || arm7.tlb.TLB_Read(0x0480C000, 32, out a) != 0 || a != 0x44332211) return 131;
        if (arm7.tlb.TLB_Write(0x0480815A, 16, 0x34) != 0 || arm7.tlb.TLB_Write(0x04808158, 16, 0x5001) != 0) return 132;
        if (arm7.tlb.TLB_Read(0x0480815E, 16, out a) != 0 || a != 1) return 133;
        arm7.wifi.Advance(64);
        if (arm7.tlb.TLB_Write(0x04808158, 16, 0x6001) != 0) return 134;
        arm7.wifi.Advance(64);
        if (arm7.tlb.TLB_Read(0x0480815C, 16, out a) != 0 || a != 0x34) return 135;
        // ARM9 cannot select ARM7 wireless hardware; an unpopulated bus write
        // is ignored, not dispatched to the other processor's WiFi device.
        if (arm9.tlb.TLB_Write(0x04808036, 16, 1) != 0 ||
            arm9.tlb.TLB_Read(0x04808036, 16, out a) != 0 || a != 0) return 136;
        if (arm7.tlb.TLB_Write(0x04000304, 16, 1) != 0 || arm7.tlb.TLB_Read(0x04808000, 16, out a) != 0 || a != 0) return 137;
        // Conditional STMIA r1!,{r0} from the reported firmware failure.
        *arm9.CPSR = 0x8000001F;
        arm9.cpuio.IME = false;
        arm9.Halted = false;
        arm9.GPr[0].u32 = uint.MaxValue;
        arm9.GPr[1].u32 = 0x04000058;
        if (arm9.tlb.TLB_Write(address, 32, 0xB8A10001) != 0) return 138;
        arm9.Position = address;
        if (arm9.RunX(1) != 1 || arm9.GPr[1].u32 != 0x0400005C) return 139;
        uint[] reservedDisplayWords = [0x04000058, 0x0400005C, 0x04001004, 0x04001058,
            0x0400105C, 0x04001060, 0x04001064, 0x04001068];
        foreach (uint reserved in reservedDisplayWords)
        {
            if (arm9.tlb.TLB_Write(reserved, 32, uint.MaxValue) != 0 ||
                arm9.tlb.TLB_Read(reserved, 32, out a) != 0 || a != 0) return 140;
        }
        // Repeat the exact firmware store across the entire end of Engine A's display block.
        arm9.GPr[0].u32 = 0;
        arm9.GPr[1].u32 = 0x04000058;
        for (int n = 0; n < 6; n++)
        {
            arm9.Position = address;
            if (arm9.RunX(1) != 1 || arm9.GPr[1].u32 != 0x0400005C + 4u * (uint)n) return 141;
        }
        // DISP3DCNT control and sticky error acknowledgement.
        if (arm9.tlb.TLB_Write(0x04000060, 32, uint.MaxValue) != 0 ||
            arm9.tlb.TLB_Read(0x04000060, 32, out a) != 0 || a != 0x4FFF) return 142;
        *(ushort*)(RAM.ARM9_HW_REGS + 0x60) |= 0x3000;
        if (arm9.tlb.TLB_Write(0x04000061, 8, 0x10) != 0 ||
            arm9.tlb.TLB_Read(0x04000060, 32, out a) != 0 || a != 0x20FF) return 143;
        // Disabled capture must retain its configuration without initiating a capture.
        if (arm9.tlb.TLB_Write(0x04000064, 32, 0x12345678) != 0 ||
            arm9.tlb.TLB_Read(0x04000064, 32, out a) != 0 || a != (0x12345678u & 0xEF3F1F1F)) return 144;
        // Rendering parameters and direct geometry commands.
        if (arm9.tlb.TLB_Write(0x04000350, 32, uint.MaxValue) != 0) return 145;
        if (*(uint*)(RAM.ARM9_HW_REGS + 0x350) != 0x3F1FFFFF) return 146;
        ppu.geometry.Reset();
        if (arm9.tlb.TLB_Write(0x04000440, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000454, 32, 0) != 0 ||
            arm9.tlb.TLB_Read(0x04000600, 32, out a) != 0 || (a & 0x01FF0000) != 0x00020000) return 147;
        if (ppu.geometry.Advance(64, false) != 0 || arm9.tlb.TLB_Read(0x04000640, 32, out a) != 0 || a != 4096) return 148;
        // Packed MTX_MODE, MTX_IDENTITY, MTX_PUSH, MTX_SCALE. Scale the projection matrix.
        if (arm9.tlb.TLB_Write(0x04000400, 32, 0x1B111510) != 0 ||
            arm9.tlb.TLB_Write(0x04000400, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000400, 32, 8192) != 0 ||
            arm9.tlb.TLB_Write(0x04000400, 32, 12288) != 0 ||
            arm9.tlb.TLB_Write(0x04000400, 32, 16384) != 0) return 149;
        if (ppu.geometry.Advance(128, false) != 0 ||
            arm9.tlb.TLB_Read(0x04000640, 32, out a) != 0 || a != 8192 ||
            arm9.tlb.TLB_Read(0x04000654, 32, out a) != 0 || a != 12288 ||
            arm9.tlb.TLB_Read(0x04000668, 32, out a) != 0 || a != 16384) return 150;
        if (arm9.tlb.TLB_Write(0x04000448, 32, 1) != 0 || ppu.geometry.Advance(64, false) != 0 ||
            arm9.tlb.TLB_Read(0x04000640, 32, out a) != 0 || a != 4096) return 151;
        // FIFO sampling and Vulkan input layout: distinct pixels from the lower/upper halfwords.
        ppu.Reset();
        if (arm9.tlb.TLB_Write(0x04000000, 32, 0x00030000) != 0 ||
            arm9.tlb.TLB_Write(0x04000068, 16, 0x001F) != 0 ||
            arm9.tlb.TLB_Write(0x0400006A, 16, 0x03E0) != 0) return 152;
        ppu.Advance(12);
        fixed (byte* r = ppu.FrameState)
            if (*(ushort*)(r + PPU.DisplayFIFOOffset) != 0x001F || *(ushort*)(r + PPU.DisplayFIFOOffset + 2) != 0x03E0) return 153;
        // Capture B starts at line zero, copies LCDC VRAM, then clears busy at line 192.
        ppu.Reset();
        if (arm9.tlb.TLB_Write(0x04000000, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000240, 16, 0x8080) != 0 ||
            arm9.tlb.TLB_Write(0x06800000, 32, 0x83E0801F) != 0 ||
            arm9.tlb.TLB_Write(0x04000064, 32, 0xA0010000) != 0) return 154;
        for (int n = 0; n < (PPU.ScanlineCycles * (PPU.Scanlines + 192) + 63) / 64; n++) ppu.Advance(64);
        if (arm9.tlb.TLB_Read(0x06820000, 32, out a) != 0 || a != 0x83E0801F ||
            arm9.tlb.TLB_Read(0x04000064, 32, out a) != 0 || (a & 0x80000000) != 0) return 155;
        // All legal source modes are writable; GPU capture requires the renderer when the scanline executes.
        foreach (uint mode in new uint[] { 0x80000000, 0x81000000, 0xA2000000, 0xC3001010, 0xE0001010 })
            if (arm9.tlb.TLB_Write(0x04000064, 32, mode) != 0 ||
                arm9.tlb.TLB_Read(0x04000064, 32, out a) != 0 || a != mode) return 156;
        arm9.tlb.TLB_Write(0x04000064, 32, 0);
        ppu.geometry.Reset();
        if (arm9.tlb.TLB_Write(0x040004C4, 32, 0x001F0000) != 0 ||
            arm9.tlb.TLB_Write(0x04000400, 32, 0x00000021) != 0 ||
            arm9.tlb.TLB_Write(0x04000400, 32, 0) != 0 ||
            ppu.geometry.Advance(128, false) != 0 || ppu.geometry.VertexColor != 31) return 157;
        // Triangle at identity projection, entirely inside the full-screen viewport.
        if (arm9.tlb.TLB_Write(0x04000580, 32, 0xBFFF0000) != 0 ||
            arm9.tlb.TLB_Write(0x040004A4, 32, 0x001F00C0) != 0 ||
            arm9.tlb.TLB_Write(0x04000500, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x0400048C, 32, 0xF800F800) != 0 ||
            arm9.tlb.TLB_Write(0x0400048C, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000494, 32, 0xF8000800) != 0 ||
            arm9.tlb.TLB_Write(0x04000490, 32, 0x00008000) != 0 ||
            arm9.tlb.TLB_Write(0x04000504, 32, 0) != 0 ||
            ppu.geometry.Advance(256, false) != 0 ||
            arm9.tlb.TLB_Read(0x04000604, 32, out a) != 0 || a != 0x00030001) return 157;
        // The remaining vertex commands must update the current coordinate latch.
        if (arm9.tlb.TLB_Write(0x04000498, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x0400049C, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x040004A0, 32, 1) != 0 ||
            arm9.tlb.TLB_Write(0x04000540, 32, 0) != 0 ||
            ppu.geometry.Advance(256, false) != 0 || ppu.geometry.Advance(512, true) != 0 ||
            ppu.geometry.RAMCount != 0) return 157;
        ppu.CaptureVRAM(arm9.tlb);
        fixed (byte* r = ppu.FrameState)
        {
            uint* list = (uint*)(r + PPU.GeometryOffset);
            if (list[0] != 1 || list[4 + Geometry.TileCount * Geometry.TileWords] != 3) return 157;
        }
        if (arm9.tlb.TLB_Write(0x040005C0, 32, 0xFC00FC00) != 0 ||
            arm9.tlb.TLB_Write(0x040005C0, 32, 0x0800FC00) != 0 ||
            arm9.tlb.TLB_Write(0x040005C0, 32, 0x08000800) != 0 ||
            (ppu.geometry.Status & 1) == 0 || ppu.geometry.Advance(256, false) != 0 ||
            (ppu.geometry.Status & 3) != 2) return 157;
        // A strip retains its two shared vertices in geometry RAM. The next
        // SWAP_BUFFERS parameters select the depth mode of the next build bank.
        ppu.geometry.Reset();
        if (ppu.geometry.WriteCommand(0x580, 0xBFFF0000) != 0 ||
            ppu.geometry.WriteCommand(0x4A4, 0x001F00C0) != 0 ||
            ppu.geometry.WriteCommand(0x500, 2) != 0 ||
            ppu.geometry.WriteCommand(0x48C, 0xF800F800) != 0 || ppu.geometry.WriteCommand(0x48C, 0) != 0 ||
            ppu.geometry.WriteCommand(0x48C, 0xF8000800) != 0 || ppu.geometry.WriteCommand(0x48C, 0) != 0 ||
            ppu.geometry.WriteCommand(0x48C, 0x0800F800) != 0 || ppu.geometry.WriteCommand(0x48C, 0) != 0 ||
            ppu.geometry.WriteCommand(0x48C, 0x08000800) != 0 || ppu.geometry.WriteCommand(0x48C, 0) != 0 ||
            ppu.geometry.WriteCommand(0x504, 0) != 0 ||
            ppu.geometry.Advance(512, false) != 0 || ppu.geometry.RAMCount != 0x00040002) return 157;
        if (ppu.geometry.WriteCommand(0x540, 2) != 0 || ppu.geometry.Advance(512, false) != 0 ||
            ppu.geometry.Advance(512, true) != 0) return 157;
        ppu.CaptureVRAM(arm9.tlb);
        fixed (byte* r = ppu.FrameState)
            if (((uint*)(r + PPU.GeometryOffset))[1] != 0) return 157;
        if (ppu.geometry.WriteCommand(0x540, 0) != 0 || ppu.geometry.Advance(512, false) != 0 ||
            ppu.geometry.Advance(512, true) != 0) return 157;
        ppu.CaptureVRAM(arm9.tlb);
        fixed (byte* r = ppu.FrameState)
            if (((uint*)(r + PPU.GeometryOffset))[1] != 2) return 157;
        // JEDEC ID distinguishes original DS and DS Lite flash, plus 512 KiB firmware.
        firmware.Data = new byte[0x40000];
        firmware.Data[0x1D] = 0xFF;
        firmware.Reset();
        if (firmware.Transfer(0x9F, out _) != 0 || firmware.Transfer(0, out byte flashID) != 0 || flashID != 0x20 ||
            firmware.Transfer(0, out flashID) != 0 || flashID != 0x40 ||
            firmware.Transfer(0, out flashID) != 0 || flashID != 0x12) return 158;
        firmware.Data[0x1D] = 0x20;
        firmware.Deselect();
        if (firmware.Transfer(0x9F, out _) != 0 || firmware.Transfer(0, out flashID) != 0 || flashID != 0x20 ||
            firmware.Transfer(0, out flashID) != 0 || flashID != 0x50 ||
            firmware.Transfer(0, out flashID) != 0 || flashID != 0x12) return 159;
        firmware.Data = new byte[0x80000];
        firmware.Deselect();
        if (firmware.Transfer(0x9F, out _) != 0 || firmware.Transfer(0, out flashID) != 0 || flashID != 0x20 ||
            firmware.Transfer(0, out flashID) != 0 || flashID != 0x80 ||
            firmware.Transfer(0, out flashID) != 0 || flashID != 0x13) return 160;
        firmware.Data[0x123] = 0xA5;
        firmware.Deselect();
        if (firmware.Transfer(0x0B, out _) != 0 || firmware.Transfer(0, out _) != 0 ||
            firmware.Transfer(1, out _) != 0 || firmware.Transfer(0x23, out _) != 0 ||
            firmware.Transfer(0, out flashID) != 0 || flashID != 0 ||
            firmware.Transfer(0, out flashID) != 0 || flashID != 0xA5) return 161;
        // An IRQ scheduler may restore a different task with the opposite instruction set.
        // MSR SPSR_fc,r2 must replace T, not preserve the interrupted task's T bit.
        // The return address is intentionally halfword-aligned for the Thumb task.
        arm9.Reset();
        arm7.Reset();
        const uint irqCode = address + 0x1000;
        if (arm9.tlb.TLB_Write(irqCode, 32, 0xE321F0D2) != 0 || // MSR CPSR_c,#0xD2
            arm9.tlb.TLB_Write(irqCode + 4, 32, 0xE169F002) != 0 || // MSR SPSR_fc,r2
            arm9.tlb.TLB_Write(irqCode + 8, 32, 0xE14F3000) != 0 || // MRS r3,SPSR
            arm9.tlb.TLB_Write(irqCode + 12, 32, 0xE25EF004) != 0 || // SUBS pc,lr,#4
            arm9.tlb.TLB_Write(irqCode + 16, 32, 0xE3A05007) != 0 || // MOV r5,#7 (ARM)
            arm9.tlb.TLB_Write(irqCode + 22, 16, 0x2509) != 0) return 162; // MOVS r5,#9 (Thumb)
        // Synthetic IRQ vector, shared by the two test cases; never part of production BIOS.
        {
            byte* bios9 = RAM.ARM9_BIOS, bios7 = RAM.ARM7_BIOS;
            *(uint*)(bios9 + 0x18) = *(uint*)(bios7 + 0x18) = 0xE51FF004;
            *(uint*)(bios9 + 0x1C) = *(uint*)(bios7 + 0x1C) = irqCode + 4;
        }
        if (arm9.tlb.TLB_Write(irqCode + 24, 32, 0xE321F01F) != 0 || // MSR CPSR_c,#0x1F
            arm9.tlb.TLB_Write(irqCode + 28, 32, 0xE12FFF10) != 0) return 163; // BX r0
        for (int state = 0; state < 2; state++)
        {
            arm7.Reset();
            arm7.Position = irqCode + 24;
            if (arm7.RunX(1) != 1 || (*arm7.CPSR & 0xFF) != 0x1F) return 164;
            // state 0 interrupts Thumb and resumes ARM; state 1 interrupts ARM and resumes Thumb.
            if (state == 0)
            {
                arm7.GPr[0].u32 = irqCode + 23;
                if (arm7.RunX(1) != 1 || (*arm7.CPSR & 0x20) == 0) return 165;
            }
            else arm7.Position = irqCode + 16;
            arm7.cpuio.IE = arm7.cpuio.IF = 1;
            arm7.cpuio.IME = true;
            if (arm7.RunX(1) != 1 || arm7.Position != irqCode + 4 ||
                (*arm7.CPSR & 0xBF) != 0x92) return 166;
            arm7.cpuio.IF = 0;
            uint saved = state == 0 ? 0x4000001Fu : 0x2000003Fu;
            arm7.GPr[2].u32 = saved;
            arm7.GPr[14].u32 = irqCode + (state == 0 ? 20u : 26u);
            if (arm7.RunX(2) != 2 || arm7.GPr[3].u32 != saved) return 167;
            if (arm7.RunX(1) != 1 || *arm7.CPSR != saved ||
                arm7.Position != irqCode + (state == 0 ? 16u : 22u)) return 168;
            if (arm7.RunX(1) != 1 || arm7.GPr[5].u32 != (state == 0 ? 7u : 9u)) return 169;
        }
        for (int state = 0; state < 2; state++)
        {
            arm9.Reset();
            arm9.Position = irqCode + 24;
            if (arm9.RunX(1) != 1 || (*arm9.CPSR & 0xFF) != 0x1F) return 174;
            // state 0 interrupts Thumb and resumes ARM; state 1 interrupts ARM and resumes Thumb.
            if (state == 0)
            {
                arm9.GPr[0].u32 = irqCode + 23;
                if (arm9.RunX(1) != 1 || (*arm9.CPSR & 0x20) == 0) return 175;
            }
            else arm9.Position = irqCode + 16;
            arm9.cpuio.IE = arm9.cpuio.IF = 1;
            arm9.cpuio.IME = true;
            if (arm9.RunX(1) != 1 || arm9.Position != irqCode + 4 ||
                (*arm9.CPSR & 0xBF) != 0x92) return 176;
            arm9.cpuio.IF = 0;
            uint saved = state == 0 ? 0x4000001Fu : 0x2000003Fu;
            arm9.GPr[2].u32 = saved;
            arm9.GPr[14].u32 = irqCode + (state == 0 ? 20u : 26u);
            if (arm9.RunX(2) != 2 || arm9.GPr[3].u32 != saved) return 177;
            if (arm9.RunX(1) != 1 || *arm9.CPSR != saved ||
                arm9.Position != irqCode + (state == 0 ? 16u : 22u)) return 178;
            if (arm9.RunX(1) != 1 || arm9.GPr[5].u32 != (state == 0 ? 7u : 9u)) return 179;
        }
        // Exercise the complete held firmware read, including the last byte after clearing hold.
        firmware.Data = new byte[0x40000];
        firmware.Data[0x12345] = 0x34;
        firmware.Data[0x12346] = 0x12;
        firmware.Data[0x12347] = 0x00;
        spi.Reset();
        if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8900) != 0) return 184;
        byte[] readCommand = [0x03, 0x01, 0x23, 0x45, 0, 0, 0];
        uint length = 0;
        for (int i = 0; i < readCommand.Length; i++)
        {
            if (i == readCommand.Length - 1 && arm7.tlb.TLB_Write(0x040001C0, 16, 0x8100) != 0) return 185;
            if (arm7.tlb.TLB_Write(0x040001C2, 16, readCommand[i]) != 0 ||
                arm7.tlb.TLB_Read(0x040001C0, 16, out a) != 0 || (a & 0x80) == 0) return 186;
            spi.Advance(63);
            if (arm7.tlb.TLB_Read(0x040001C0, 16, out a) != 0 || (a & 0x80) == 0) return 187;
            spi.Advance(1);
            if (arm7.tlb.TLB_Read(0x040001C0, 16, out a) != 0 || (a & 0x80) != 0 ||
                arm7.tlb.TLB_Read(0x040001C2, 16, out a) != 0) return 188;
            if (i >= 4) length |= a << ((i - 4) * 8);
        }
        if (length != 0x1234 || (length >> 2) != 0x48D) return 189;
        // Slot-2 is physically present but no GBA cartridge is inserted.
        arm9.Reset();
        arm7.Reset();
        if (arm9.tlb.TLB_Write(0x04000204, 16, 4) != 0 ||
            arm9.tlb.TLB_Read(0x080000B4, 8, out a) != 0 || a != 0x5A ||
            arm9.tlb.TLB_Read(0x080000B5, 8, out a) != 0 || a != 0 ||
            arm9.tlb.TLB_Read(0x080000B4, 16, out a) != 0 || a != 0x005A ||
            arm9.tlb.TLB_Read(0x080000B4, 32, out a) != 0 || a != 0x005B005A) return 190;
        if (arm9.tlb.TLB_Read(0x09FFFFFE, 16, out a) != 0 || a != 0xFFFF ||
            arm9.tlb.TLB_Read(0x0AFFFFFF, 8, out a) != 0 || a != 0xFF ||
            arm7.tlb.TLB_Read(0x080000B4, 16, out a) != 0 || a != 0 ||
            arm7.tlb.TLB_Read(0x0A000000, 32, out a) != 0 || a != 0) return 191;
        // Execute the reported Thumb LDRB through the real interpreter.
        if (arm9.tlb.TLB_Write(address, 16, 0x7801) != 0) return 192;
        *arm9.CPSR |= ARM9Processor.T;
        arm9.GPr[0].u32 = 0x080000B4;
        arm9.Position = address;
        if (arm9.RunX(1) != 1 || arm9.GPr[1].u32 != 0x5A) return 193;
        if (arm9.tlb.TLB_Write(0x080000B4, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x0A000000, 8, 0) != 0 ||
            arm9.tlb.TLB_Read(0x080000B4, 16, out a) != 0 || a != 0x5A ||
            arm9.tlb.TLB_Read(0x0A000000, 8, out a) != 0 || a != 0xFF) return 194;
        // ARM7 has independent wait controls, but cannot change slot ownership.
        if (arm7.tlb.TLB_Write(0x04000204, 16, 0x88) != 0 ||
            arm7.tlb.TLB_Read(0x04000204, 16, out a) != 0 || (a & 0x8C) != 8 ||
            arm9.tlb.TLB_Write(0x04000204, 16, 0x84) != 0 ||
            arm9.tlb.TLB_Read(0x080000B4, 32, out a) != 0 || a != 0 ||
            arm7.tlb.TLB_Read(0x080000B4, 32, out a) != 0 || a != 0x005B005A ||
            arm7.tlb.TLB_Read(0x0A000000, 16, out a) != 0 || a != 0xFFFF) return 195;
        if (arm7.tlb.DMA_Transfer(0x080000B4, address, 4, 4, 4, 1) != 1 ||
            arm9.tlb.TLB_Read(address, 32, out a) != 0 || a != 0x005B005A ||
            arm9.tlb.DMA_Transfer(0x080000B4, address, 4, 4, 4, 1) != 1 ||
            arm9.tlb.TLB_Read(address, 32, out a) != 0 || a != 0) return 196;
        if (arm7.tlb.TLB_Write(0x04000204, 16, 12) != 0 ||
            arm7.tlb.TLB_Read(0x080000B4, 32, out a) != 0 || a != uint.MaxValue ||
            arm7.tlb.TLB_Write(0x04000204, 16, 0) != 0 ||
            arm7.tlb.TLB_Read(0x080000B4, 16, out a) != 0 || a != 0xFE5A) return 197;
        // Slot ownership changes must not replace an active ARM9 DTCM overlay.
        arm9.tlb.MapTCM(0x10000, 0x0800000A, 0);
        if (arm9.tlb.TLB_Write(0x080000B4, 32, 0x12345678) != 0 ||
            arm9.tlb.TLB_Write(0x04000204, 16, 4) != 0 ||
            arm9.tlb.TLB_Read(0x080000B4, 32, out a) != 0 || a != 0x12345678 ||
            arm9.tlb.DMA_Transfer(0x080000B4, address, 4, 4, 4, 1) != 1 ||
            arm9.tlb.TLB_Read(address, 32, out a) != 0 || a != 0x005B005A) return 198;
        arm9.tlb.MapTCM(0, 0, 0);
        if (arm9.tlb.TLB_Read(0x080000B4, 32, out a) != 0 || a != 0x005B005A) return 199;
        // DS Lite power-management write: held index followed by final STRH.
        firmware.Data = new byte[0x40000];
        firmware.Data[0x1D] = 0x20;
        spi.Reset();
        arm7.Reset();
        if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8802) != 0 ||
            arm7.tlb.TLB_Write(0x040001C2, 16, 4) != 0) return 200;
        spi.Advance(256);
        if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8002) != 0 ||
            arm7.tlb.TLB_Write(address, 16, 0x8004) != 0) return 201;
        *arm7.CPSR |= ARM7Processor.T;
        arm7.GPr[0].u32 = 0x040001C2;
        arm7.GPr[4].u32 = 0xFF;
        arm7.Position = address;
        if (arm7.RunX(1) != 1 || (spi.Control & 0x80) == 0) return 202;
        spi.Advance(256);
        if (spi.powerManagement.Backlight != 0x47 || (spi.Control & 0x80) != 0) return 203;
        // All DS Lite register mirrors, with read direction bit preserved.
        foreach (byte index in new byte[] { 0x84, 0x85, 0x86, 0x87, 0x8C, 0xFF })
        {
            if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8802) != 0 ||
                arm7.tlb.TLB_Write(0x040001C2, 16, index) != 0) return 204;
            spi.Advance(256);
            if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8002) != 0 ||
                arm7.tlb.TLB_Write(0x040001C2, 16, 0) != 0) return 205;
            spi.Advance(256);
            if (arm7.tlb.TLB_Read(0x040001C2, 16, out a) != 0 || a != 0x47) return 206;
        }
        // Original DS mirrors 0-3 instead, and has no fifth register.
        firmware.Data[0x1D] = 0xFF;
        spi.Reset();
        spi.powerManagement.Transfer(0x04);
        spi.powerManagement.Transfer(0xFF);
        spi.powerManagement.Deselect();
        if (spi.powerManagement.Control != 0x7F) return 207;
        spi.powerManagement.Transfer(0x81);
        if (spi.powerManagement.Transfer(0) != 0) return 208;
        spi.powerManagement.Deselect();
        spi.powerManagement.Transfer(0x01);
        spi.powerManagement.Transfer(0xFF);
        if (spi.powerManagement.BatteryStatus != 0) return 209;
        // Flash write-enable, page write, program, erase and status through SPI.
        spi.Reset();
        firmware.Data[0x3FE00] = 0x55;
        firmware.Data[0x3FE01] = 0xA5;
        if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8100) != 0 ||
            arm7.tlb.TLB_Write(0x040001C2, 16, 0x06) != 0) return 210;
        spi.Advance(64);
        if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8900) != 0) return 211;
        byte[] pageWrite = [0x0A, 0x03, 0xFE, 0x00, 0xAA];
        for (int i = 0; i < pageWrite.Length; i++)
        {
            if (i == pageWrite.Length - 1 && arm7.tlb.TLB_Write(0x040001C0, 16, 0x8100) != 0) return 212;
            if (arm7.tlb.TLB_Write(0x040001C2, 16, pageWrite[i]) != 0) return 213;
            spi.Advance(64);
        }
        if (firmware.Data[0x3FE00] != 0xAA || firmware.Data[0x3FE01] != 0xA5) return 214;
        if (firmware.Transfer(0x05, out _) != 0 || firmware.Transfer(0, out flashID) != 0 || flashID != 1) return 215;
        firmware.Deselect();
        spi.Advance(368654);
        if (firmware.Transfer(0x05, out _) != 0 || firmware.Transfer(0, out flashID) != 0 || flashID != 0) return 216;
        firmware.Deselect();
        if (firmware.Transfer(0x06, out _) != 0) return 217;
        firmware.Deselect();
        foreach (byte data in new byte[] { 0x02, 0x03, 0xFE, 0x00, 0x0F })
            if (firmware.Transfer(data, out _) != 0) return 218;
        firmware.Deselect();
        if (firmware.Data[0x3FE00] != 0x0A) return 219;
        spi.Advance(40217);
        if (firmware.Transfer(0x06, out _) != 0) return 220;
        firmware.Deselect();
        foreach (byte data in new byte[] { 0xDB, 0x03, 0xFE, 0x00 })
            if (firmware.Transfer(data, out _) != 0) return 221;
        firmware.Deselect();
        if (firmware.Data[0x3FE00] != 0xFF || firmware.Data[0x3FE01] != 0xFF) return 222;
        spi.Advance(335140);
        // The first 64 KiB remains write-protected.
        if (firmware.Transfer(0x06, out _) != 0) return 223;
        firmware.Deselect();
        foreach (byte data in new byte[] { 0x0A, 0x00, 0x00, 0x00, 0xFF })
            if (firmware.Transfer(data, out _) != 0) return 224;
        firmware.Deselect();
        if (firmware.Data[0] != 0) return 225;
        // The exact conditional STMIA from the latest firmware register clear.
        *arm9.CPSR = 0x8000001F;
        arm9.cpuio.IME = false;
        arm9.Halted = false;
        if (arm9.tlb.TLB_Write(address, 32, 0xB8A101FD) != 0) return 226;
        arm9.GPr[1].u32 = 0x04000070;
        for (int register = 0; register <= 8; register++)
            if (register != 1) arm9.GPr[register].u32 = 0;
        arm9.Position = address;
        if (arm9.RunX(1) != 1 || arm9.GPr[1].u32 != 0x04000090) return 227;
        foreach ((uint first, uint last) in new (uint, uint)[]
        {
            (0x04000070, 0x040000AC), (0x040000F0, 0x040000FC),
            (0x04000110, 0x0400012C), (0x04001070, 0x040010AC)
        })
        {
            for (uint word = first; word <= last; word += 4)
            {
                if (arm9.tlb.TLB_Write(word, 32, uint.MaxValue) != 0 ||
                    arm9.tlb.TLB_Read(word, 32, out a) != 0 || a != 0) return 228;
            }
        }
        // Both screens have identical dimensions and exactly one output pixel between them.
        foreach ((int windowW, int windowH, int outputScale) in new (int, int, int)[]
        {
            (1280, 896, 0), (896, 1280, 0), (256, 384, 2), (512, 192, 2), (1023, 777, 3)
        })
        {
            for (int orientation = 0; orientation < 4; orientation++)
            {
                PPUVulkan.GetScreenBounds(windowW, windowH, orientation, outputScale, 0,
                    out int x1, out int y1, out int w1, out int h1);
                PPUVulkan.GetScreenBounds(windowW, windowH, orientation, outputScale, 1,
                    out int x2, out int y2, out int w2, out int h2);
                if (w1 != w2 || h1 != h2 || x1 < 0 || x2 < 0 || y1 < 0 || y2 < 0 ||
                    x1 + w1 > windowW || x2 + w2 > windowW || y1 + h1 > windowH || y2 + h2 > windowH) return 229;
                if (orientation is 1 or 2)
                {
                    if (y1 != y2 || x2 - x1 != (orientation == 1 ? w1 + 1 : -w1 - 1)) return 230;
                }
                else if (x1 != x2 || y2 - y1 != (orientation == 0 ? h1 + 1 : -h1 - 1)) return 231;
            }
        }
        // Valid redundant firmware settings, with the newer block providing the ADC calibration.
        firmware.Data = new byte[0x40000];
        fixed (byte* flash = firmware.Data)
        {
            *(ushort*)(flash + 0x20) = 0x7FC0;
            for (int block = 0; block < 2; block++)
            {
                byte* settings = flash + 0x3FE00 + block * 0x100;
                *(ushort*)(settings + 0x58) = (ushort)(100 + block * 100);
                *(ushort*)(settings + 0x5A) = (ushort)(100 + block * 100);
                settings[0x5C] = settings[0x5D] = 1;
                *(ushort*)(settings + 0x5E) = 3200;
                *(ushort*)(settings + 0x60) = 2450;
                settings[0x62] = 201;
                settings[0x63] = 151;
                *(ushort*)(settings + 0x70) = (ushort)(5 + block);
                int crc = 0xFFFF;
                for (int n = 0; n < 0x70; n++)
                {
                    crc ^= settings[n];
                    for (int bit = 0; bit < 8; bit++)
                        crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0);
                }
                *(ushort*)(settings + 0x72) = (ushort)crc;
            }
        }
        spi.Reset();
        spi.touchscreen.SetContact(100, 75);
        if (arm7.tlb.TLB_Read(0x04000136, 16, out a) != 0 || (a & 0x40) != 0) return 232;
        // Real SPI transaction, including busy timing and two data bytes per ADC result.
        foreach ((byte adcCommand, int expected) in new (byte, int)[] { (0xD0, 1700), (0x90, 1325) })
        {
            if (arm7.tlb.TLB_Write(0x040001C0, 16, 0x8A00) != 0 ||
                arm7.tlb.TLB_Write(0x040001C2, 8, adcCommand) != 0) return 233;
            spi.Advance(64);
            if (arm7.tlb.TLB_Write(0x040001C2, 8, 0) != 0) return 234;
            spi.Advance(64);
            if (arm7.tlb.TLB_Read(0x040001C2, 8, out uint high) != 0 ||
                arm7.tlb.TLB_Write(0x040001C2, 8, 0) != 0) return 235;
            spi.Advance(64);
            if (arm7.tlb.TLB_Read(0x040001C2, 8, out uint low) != 0 ||
                ((high << 5) | (low >> 3)) != (uint)expected) return 236;
        }
        spi.touchscreen.PenIRQEnabled = false;
        if (arm7.tlb.TLB_Read(0x04000136, 16, out a) != 0 || (a & 0x40) == 0) return 237;
        spi.touchscreen.PenIRQEnabled = true;
        spi.touchscreen.Release();
        if (arm7.tlb.TLB_Read(0x04000136, 16, out a) != 0 || (a & 0x40) == 0) return 238;
        // Audit the complete firmware register-clear operation, not just the last failed word.
        // The firmware uses eight-register STMIALT for full 32-byte groups and
        // single-register STMIALT for the tail (including the final partial word).
        arm9.Reset();
        *arm9.CPSR = 0x8000001F;
        if (arm9.tlb.TLB_Write(address, 32, 0xB8A101FD) != 0 ||
            arm9.tlb.TLB_Write(address + 4, 32, 0xB8A10001) != 0) return 239;
        foreach ((uint start, uint size) in new (uint, uint)[]
        {
            (0x04000008, 0x12C), (0x04000280, 0x40), (0x04001000, 0x6E)
        })
        {
            arm9.GPr[1].u32 = start;
            for (int register = 0; register <= 8; register++)
                if (register != 1) arm9.GPr[register].u32 = 0;
            uint bulkEnd = start + (size & ~31u);
            uint end = start + size;
            while (arm9.GPr[1].u32 < bulkEnd)
            {
                uint before = arm9.GPr[1].u32;
                arm9.Position = address;
                if (arm9.RunX(1) != 1 || arm9.GPr[1].u32 != before + 32)
                {
                    Console.Error.WriteLine($"Firmware bulk MMIO clear at {before:X8}: {arm9.LastError}");
                    return 240;
                }
            }
            while (arm9.GPr[1].u32 < end)
            {
                uint before = arm9.GPr[1].u32;
                arm9.Position = address + 4;
                if (arm9.RunX(1) != 1 || arm9.GPr[1].u32 != before + 4)
                {
                    Console.Error.WriteLine($"Firmware trailing MMIO clear at {before:X8}: {arm9.LastError}");
                    return 241;
                }
            }
        }
        // Immediately following the three fills, the firmware sets its division
        // denominator to 1 and initializes IPC and both display control words.
        if (arm9.tlb.TLB_Write(0x04000280, 16, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000290, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000298, 32, 1) != 0 ||
            arm9.tlb.TLB_Write(0x0400029C, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000184, 16, 0x4008) != 0 ||
            arm9.tlb.TLB_Write(0x04000000, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000004, 16, 0) != 0) return 242;
        arm9.division.Advance(64);
        if (arm9.tlb.TLB_Read(0x04000298, 32, out a) != 0 || a != 1 ||
            arm9.tlb.TLB_Read(0x040002A0, 32, out a) != 0 || a != 0 ||
            arm9.tlb.TLB_Read(0x040002A8, 32, out a) != 0 || a != 0 ||
            arm9.tlb.TLB_Read(0x04000280, 16, out a) != 0 || a != 0) return 243;
        // Reserved words must ignore writes of every width, not just a zero fill.
        foreach ((uint first, uint last) in new (uint, uint)[]
        {
            (0x134, 0x17C), (0x18C, 0x19C), (0x1BC, 0x200), (0x20C, 0x20C),
            (0x218, 0x23C), (0x24C, 0x27C), (0x284, 0x28C), (0x2C0, 0x2FC),
            (0x308, 0x31C), (0x6A4, 0xFFC), (0x1070, 0x1FFC)
        })
        {
            for (uint word = first; word <= last; word += 4)
            {
                foreach (int width in new int[] { 8, 16, 32 })
                {
                    for (uint lane = 0; lane < 4; lane += (uint)(width / 8))
                    {
                        uint port = 0x04000000 + word + lane;
                        if (arm9.tlb.TLB_Write(port, width, uint.MaxValue) != 0 ||
                            arm9.tlb.TLB_Read(port, width, out a) != 0 || a != 0) return 244;
                    }
                }
            }
        }
        // ARM7 BIOS CpuFastSet tail: STMIALT R1!, {R2}, PC 0x313C.
        // Exercise the complete low I/O initialization region up to the end
        // reported in LR (0x0400013C), not just the DMA fill gap at 0xE0.
        arm7.Reset();
        *arm7.CPSR = 0x8000001F;
        if (arm9.tlb.TLB_Write(address, 32, 0xB8A10004) != 0 ||
            arm9.tlb.TLB_Write(0x040000E0, 32, 0x12345678) != 0) return 245;
        arm7.GPr[1].u32 = 0x04000000;
        arm7.GPr[2].u32 = 0;
        while (arm7.GPr[1].u32 < 0x0400013C)
        {
            uint before = arm7.GPr[1].u32;
            arm7.Position = address;
            if (arm7.RunX(1) != 1 || arm7.GPr[1].u32 != before + 4)
            {
                Console.Error.WriteLine($"ARM7 BIOS MMIO clear at {before:X8}: {arm7.LastError}");
                return 246;
            }
        }
        // ARM7 writes cannot modify ARM9 DMA fill storage.
        if (arm9.tlb.TLB_Read(0x040000E0, 32, out a) != 0 || a != 0x12345678 ||
            arm7.tlb.TLB_Read(0x040000E0, 32, out a) != 0 || a != 0) return 247;
        // Every unpopulated word in ARM7's standard I/O pages, in all bus widths.
        foreach ((uint first, uint last) in new (uint, uint)[]
        {
            (0x000, 0x000), (0x008, 0x0AC), (0x0E0, 0x0FC), (0x110, 0x11C),
            (0x124, 0x124), (0x12C, 0x12C), (0x13C, 0x17C), (0x18C, 0x19C),
            (0x1BC, 0x1BC), (0x1C4, 0x200), (0x20C, 0x20C), (0x218, 0x23C),
            (0x244, 0x2FC), (0x30C, 0x3FC), (0x50C, 0x50C), (0x520, 0x107C),
            (0x1084, 0x1FFC)
        })
        {
            for (uint word = first; word <= last; word += 4)
            {
                foreach (int width in new int[] { 8, 16, 32 })
                {
                    for (uint lane = 0; lane < 4; lane += (uint)(width / 8))
                    {
                        uint port = 0x04000000 + word + lane;
                        if (arm7.tlb.TLB_Write(port, width, uint.MaxValue) != 0 ||
                            arm7.tlb.TLB_Read(port, width, out a) != 0 || a != 0)
                        {
                            Console.Error.WriteLine($"ARM7 reserved port {port:X8}, width {width}");
                            return 248;
                        }
                    }
                }
            }
        }
        // Real devices on either side of the reserved ranges must still dispatch.
        if (arm7.tlb.TLB_Write(0x040000B0, 32, 0x02001000) != 0 ||
            arm7.tlb.TLB_Read(0x040000B0, 32, out a) != 0 || a != 0x02001000 ||
            arm7.tlb.TLB_Write(0x04000100, 32, 0x00801234) != 0 ||
            arm7.tlb.TLB_Read(0x04000100, 32, out a) != 0 || a != 0x00801234 ||
            arm7.tlb.TLB_Write(0x04000504, 16, 0x200) != 0 ||
            arm7.tlb.TLB_Read(0x04000504, 16, out a) != 0 || a != 0x200) return 249;
        // CPU-specific interrupt enable masks, including byte and halfword writes.
        if (arm9.tlb.TLB_Write(0x04000210, 32, uint.MaxValue) != 0 ||
            arm7.tlb.TLB_Write(0x04000210, 32, uint.MaxValue) != 0 ||
            arm9.tlb.TLB_Read(0x04000210, 32, out a) != 0 || a != 0x003F3F7F ||
            arm7.tlb.TLB_Read(0x04000210, 32, out a) != 0 || a != 0x01DF3FFF ||
            arm7.tlb.TLB_Write(0x04000213, 8, 0) != 0 ||
            arm7.tlb.TLB_Read(0x04000210, 32, out a) != 0 || a != 0x00DF3FFF) return 250;
        // Write-only ports cannot expose command/seed data or consume receive data.
        foreach (TLB bus in new[] { arm9.tlb, arm7.tlb })
        {
            foreach (uint port in new uint[] { 0x04000188, 0x040001A8, 0x040001AC,
                0x040001B0, 0x040001B4, 0x040001B8 })
            {
                if (bus.TLB_Read(port, 32, out a) != 0 || a != 0) return 251;
            }
        }
        hw.ipc.Reset();
        hw.ipc.WriteControl(0, 0x8000, uint.MaxValue);
        hw.ipc.WriteControl(1, 0x8000, uint.MaxValue);
        hw.ipc.Send(0, 0xDEADBEEF);
        if (arm7.tlb.TLB_Write(0x04100000, 32, 0x12345678) != 0 ||
            arm7.tlb.TLB_Read(0x04100000, 32, out a) != 0 || a != 0xDEADBEEF) return 252;
        // Exercise a zero-address immediate DMA on every ARM9 channel, with
        // ITCM mapped for the CPU but not accessible to the external DMA bus.
        arm9.dmac.Reset();
        arm9.tlb.MapTCM(0x40000, 0, 0x06);
        if (arm9.tlb.TLB_Write(0, 32, 0xAABBCCDD) != 0) return 253;
        for (int channel = 0; channel < 4; channel++)
        {
            uint port = 0x040000B0u + (uint)(12 * channel);
            arm9.cpuio.IF = 0;
            if (arm9.tlb.TLB_Write(port, 32, 0) != 0 ||
                arm9.tlb.TLB_Write(port + 4, 32, 0) != 0 ||
                arm9.tlb.TLB_Write(port + 8, 32, 0xC4000002) != 0 ||
                arm9.dmac.Advance(1, false) != 0 ||
                (arm9.dmac.Control[channel] & 0x80000000) == 0 ||
                arm9.dmac.Advance(1, false) != 0 ||
                (arm9.dmac.Control[channel] & 0x80000000) != 0 ||
                (arm9.cpuio.IF & (1u << (8 + channel))) == 0 ||
                arm9.tlb.TLB_Read(0, 32, out a) != 0 || a != 0xAABBCCDD)
            {
                Console.Error.WriteLine($"ARM9 DMA{channel} disconnected bus: {arm9.dmac.LastError}");
                return 254;
            }
        }
        // DMA cannot observe an ITCM value when the destination is real RAM.
        if (arm9.tlb.TLB_Write(address + 0x200, 32, uint.MaxValue) != 0 ||
            arm9.tlb.TLB_Write(0x040000B0, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x040000B4, 32, address + 0x200) != 0 ||
            arm9.tlb.TLB_Write(0x040000B8, 32, 0x84000001) != 0 ||
            arm9.dmac.Advance(1, false) != 0 ||
            arm9.tlb.TLB_Read(address + 0x200, 32, out a) != 0 || a != 0) return 255;
        arm9.tlb.MapTCM(0, 0, 0);
        if (arm9.tlb.TLB_Read(0, 32, out _) != -2) return 256;
        // ARM7 disconnected external bus ranges, including the 16-bit path.
        arm7.dmac.Reset();
        for (int channel = 0; channel < 4; channel++)
        {
            uint port = 0x040000B0u + (uint)(12 * channel);
            arm7.cpuio.IF = 0;
            if (arm7.tlb.TLB_Write(port, 32, 0x01000000) != 0 ||
                arm7.tlb.TLB_Write(port + 4, 32, 0x01000000) != 0 ||
                arm7.tlb.TLB_Write(port + 8, 32, 0xC0000001) != 0 ||
                arm7.dmac.Advance(1, false) != 0 ||
                (arm7.dmac.Control[channel] & 0x80000000) != 0 ||
                (arm7.cpuio.IF & (1u << (8 + channel))) == 0) return 257;
        }
        // Unimplemented device operations remain visible with accurate access context.
        arm9.dmac.Reset();
        arm9.Position = 0xFFFF0120;
        if (arm9.tlb.TLB_Write(0x040000B0, 32, 0x04000320) != 0 ||
            arm9.tlb.TLB_Write(0x040000B4, 32, address + 0x200) != 0 ||
            arm9.tlb.TLB_Write(0x040000B8, 32, 0x84000001) != 0 ||
            arm9.dmac.Advance(1, false) != -2 ||
            !arm9.dmac.LastError.Contains("bus read failed at 04000320") ||
            !arm9.dmac.LastError.Contains("CNT=84000001") ||
            !arm9.dmac.LastError.Contains("enablePC=FFFF0120")) return 258;
        arm9.dmac.Reset();
        if (arm9.tlb.TLB_Write(0x040000B0, 32, address + 0x200) != 0 ||
            arm9.tlb.TLB_Write(0x040000B4, 32, 0x04000400) != 0 ||
            arm9.tlb.TLB_Write(0x040000B8, 32, 0x80000001) != 0 ||
            arm9.dmac.Advance(1, false) != -2 ||
            !arm9.dmac.LastError.Contains("bus write failed at 04000400") ||
            !arm9.dmac.LastError.Contains("width=16")) return 259;
        // DMA3 immediate, 32-bit, fixed GXFIFO destination: exact reported CNT.
        // Force saturation while SWAP_BUFFERS is waiting for VBlank.
        arm9.dmac.Reset();
        hw.ppu.geometry.Reset();
        Geometry gx = hw.ppu.geometry;
        if (gx.WriteCommand(0x500, 0) != 0 || gx.Advance(1, false) != 0) return 341;
        for (int n = 0; n < 251; n++)
            if (gx.WriteCommand(0x450, 0) != 0) return 342;
        // 0x450 is matrix restore: use valid, bounded parameters. Five slots remain.
        uint fifoSource = address + 0x1800;
        for (int n = 0; n < 118; n++)
        {
            // Five accepted IDENTITY commands, then one blocked IDENTITY,
            // followed by 56 COLOR/parameter pairs. The final value proves order.
            uint word = n < 6 ? 0x15u : (n & 1) == 0 ? 0x20u : (uint)n;
            if (arm9.tlb.TLB_Write(fifoSource + (uint)(n * 4), 32, word) != 0) return 343;
        }
        arm9.cpuio.IF = 0;
        if (arm9.tlb.TLB_Write(0x040000D4, 32, fifoSource) != 0 ||
            arm9.tlb.TLB_Write(0x040000D8, 32, 0x04000400) != 0 ||
            arm9.tlb.TLB_Write(0x040000DC, 32, 0x84400076) != 0 ||
            arm9.dmac.Advance(64, false) != 0 || !arm9.dmac.BusStalled ||
            (arm9.dmac.Control[3] & 0x80000000) == 0 || ((gx.Status >> 16) & 511) != 256) return 344;
        // No FIFO entry, IRQ, or DMA completion may be fabricated while blocked.
        if (arm9.dmac.Advance(64, false) != 0 || !arm9.dmac.BusStalled ||
            ((gx.Status >> 16) & 511) != 256 || (arm9.cpuio.IF & 0x800) != 0) return 345;
        if (gx.Advance(16384, true) != 0 || arm9.dmac.Advance(128, false) != 0 ||
            arm9.dmac.BusStalled || (arm9.dmac.Control[3] & 0x80000000) != 0 ||
            gx.Advance(16384, false) != 0 || gx.VertexColor != 117) return 346;

        // A mode-7 request grants 112 words, including across scheduler slices.
        arm9.dmac.Reset(); gx.Reset();
        for (int n = 0; n < 114; n++)
            if (arm9.tlb.TLB_Write(fifoSource + (uint)(n * 4), 32, 0x15) != 0) return 347;
        if (arm9.tlb.TLB_Write(0x040000B0, 32, fifoSource) != 0 ||
            arm9.tlb.TLB_Write(0x040000B4, 32, 0x04000400) != 0 ||
            arm9.tlb.TLB_Write(0x040000B8, 32, 0xBC400072) != 0) return 348;
        arm9.dmac.Trigger(7);
        if (arm9.dmac.Advance(64, false) != 0 || ((gx.Status >> 16) & 511) != 64 ||
            arm9.dmac.Advance(64, false) != 0 || ((gx.Status >> 16) & 511) != 112 ||
            (arm9.dmac.Control[0] & 0x80000000) == 0) return 349;
        arm9.dmac.Trigger(7);
        if (arm9.dmac.Advance(64, false) != 0 || ((gx.Status >> 16) & 511) != 114 ||
            (arm9.dmac.Control[0] & 0x80000000) != 0) return 350;

        // Packed commands require atomic reservation: no loss or partial enqueue.
        gx.Reset();
        for (int n = 0; n < 254; n++) if (gx.WriteCommand(0x454, 0) != 0) return 351;
        if (gx.WriteCommand(0x400, 0x15151515) != Geometry.BusWait ||
            ((gx.Status >> 16) & 511) != 254 || gx.Advance(128, false) != 0 ||
            gx.WriteCommand(0x400, 0x15151515) != 0 || gx.Advance(16384, false) != 0 ||
            ((gx.Status >> 16) & 511) != 0) return 352;
        // Deferred CPU MMIO stores must remain in order and stop ARM9 retirement.
        gx.Reset();
        for (int n = 0; n < 256; n++) if (gx.WriteCommand(0x454, 0) != 0) return 353;
        // A real STMIA r0!,{r1-r4} sends two commands through FIFO mirrors.
        uint fifoCode = address + 0x1A00;
        if (arm9.tlb.TLB_Write(fifoCode, 32, 0xE8A0001E) != 0 ||
            arm9.tlb.TLB_Write(fifoCode + 4, 32, 0xE3A05007) != 0) return 354;
        uint savedStatus = *arm9.CPSR;
        *arm9.CPSR = (savedStatus & ~ARM9Processor.T) | ARM9Processor.I;
        arm9.Position = fifoCode;
        arm9.GPr[0].u32 = 0x04000400;
        arm9.GPr[1].u32 = arm9.GPr[3].u32 = 0x20;
        arm9.GPr[2].u32 = 0x123;
        arm9.GPr[4].u32 = 0x456;
        arm9.GPr[5].u32 = 0;
        var beforeStall = arm9.runState->Count;
        if (arm9.RunX(128) != 128 || arm9.Position != fifoCode + 4 ||
            arm9.runState->Count != beforeStall + 1 || arm9.GPr[0].u32 != 0x04000410 ||
            arm9.GPr[5].u32 != 0 || !arm9.BusStalled || !gx.CPUWritePending ||
            arm9.RunX(128) != 128 || arm9.Position != fifoCode + 4 ||
            arm9.runState->Count != beforeStall + 1 || gx.Advance(16384, false) != 0 ||
            gx.DrainCPUWrites() != 0 || gx.CPUWritePending ||
            gx.Advance(128, false) != 0 || gx.VertexColor != 0x456) return 355;
        arm9.BusStalled = false;
        if (arm9.RunX(1) != 1 || arm9.GPr[5].u32 != 7) return 356;
        *arm9.CPSR = savedStatus;
        // A blocked device-source DMA must not consume its input word.
        gx.Reset();
        for (int n = 0; n < 256; n++) if (gx.WriteCommand(0x454, 0) != 0) return 357;
        hw.ipc.Reset();
        hw.ipc.WriteControl(0, 0x8000, uint.MaxValue);
        hw.ipc.WriteControl(1, 0x8000, uint.MaxValue);
        hw.ipc.Send(1, 0x15151515);
        if (arm9.tlb.DMA_Transfer(0x04100000, 0x04000400, 4, 0, 0, 1) != 0 ||
            arm9.tlb.TLB_Read(0x04100000, 32, out a) != 0 || a != 0x15151515) return 358;
        gx.Reset(); arm9.BusStalled = false; arm9.dmac.Reset();
        // Competing card DMA channels must not consume a single ready word twice.
        arm9.dmac.Reset();
        cartridge.Reset();
        cartridge.ROM = new byte[0x200];
        cartridge.ROMSize = 0x200;
        fixed (byte* rom = cartridge.ROM) *(uint*)rom = 0x76543210;
        cartridge.AuxControl = 0x8000;
        if (cartridge.WriteControl(0x87000000, arm9.cpuio) != 0) return 260;
        cartridge.Advance(1000);
        for (int channel = 0; channel < 2; channel++)
        {
            uint port = 0x040000B0u + (uint)(12 * channel);
            if (arm9.tlb.TLB_Write(address + 0x200u + (uint)(4 * channel), 32, uint.MaxValue) != 0 ||
                arm9.tlb.TLB_Write(port, 32, 0x04100010) != 0 ||
                arm9.tlb.TLB_Write(port + 4, 32, address + 0x200u + (uint)(4 * channel)) != 0 ||
                arm9.tlb.TLB_Write(port + 8, 32, 0xAD000001) != 0) return 261;
        }
        if ((cartridge.ROMControl & 0x00800000) == 0 ||
            arm9.dmac.Advance(64, true) != 0 || arm9.dmac.Advance(64, false) != 0 ||
            arm9.tlb.TLB_Read(address + 0x200, 32, out a) != 0 || a != 0x76543210 ||
            arm9.tlb.TLB_Read(address + 0x204, 32, out b) != 0 || b != uint.MaxValue ||
            (arm9.dmac.Control[1] & 0x80000000) == 0) return 262;
        arm9.dmac.Reset();
        cartridge.Reset();
        // Fixed-source fill through the actual ARM9 fill register, and repeated
        // VBlank DMA with destination reload on both processors.
        if (arm9.tlb.TLB_Write(0x040000E0, 32, 0xCDEF1234) != 0 ||
            arm9.tlb.TLB_Write(0x040000B0, 32, 0x040000E0) != 0 ||
            arm9.tlb.TLB_Write(0x040000B4, 32, address + 0x300) != 0 ||
            arm9.tlb.TLB_Write(0x040000B8, 32, 0x85000003) != 0 ||
            arm9.dmac.Advance(3, false) != 0) return 263;
        for (uint offset = 0; offset < 12; offset += 4)
            if (arm9.tlb.TLB_Read(address + 0x300 + offset, 32, out a) != 0 || a != 0xCDEF1234) return 264;
        for (int cpu = 0; cpu < 2; cpu++)
        {
            TLB bus = cpu == 0 ? arm9.tlb : arm7.tlb;
            DMAC dma = cpu == 0 ? arm9.dmac : arm7.dmac;
            uint control = cpu == 0 ? 0x8E600001u : 0x96600001u;
            if (bus.TLB_Write(address + 0x400, 32, 0x11223344) != 0 ||
                bus.TLB_Write(address + 0x404, 32, 0x55667788) != 0 ||
                bus.TLB_Write(address + 0x408, 32, 0) != 0 ||
                bus.TLB_Write(0x040000B0, 32, address + 0x400) != 0 ||
                bus.TLB_Write(0x040000B4, 32, address + 0x408) != 0 ||
                bus.TLB_Write(0x040000B8, 32, control) != 0 ||
                dma.Advance(1, false) != 0 || bus.TLB_Read(address + 0x408, 32, out a) != 0 || a != 0) return 265;
            dma.Trigger(1);
            if (dma.Advance(1, false) != 0 || bus.TLB_Read(address + 0x408, 32, out a) != 0 || a != 0x11223344) return 266;
            dma.Trigger(1);
            if (dma.Advance(1, false) != 0 || bus.TLB_Read(address + 0x408, 32, out a) != 0 || a != 0x55667788) return 267;
            if (bus.TLB_Write(0x040000B8, 32, 0) != 0) return 268;
        }
        // Other backup geometries and persistence, through ARM9's real MMIO.
        if (cartridge.backup.Configure("EEPROM 512 B") != 0 ||
            !AuxTransaction(arm9.tlb, cartridge, [5, 0], out a) || a != 0xF0 ||
            !AuxTransaction(arm9.tlb, cartridge, [6], out a) ||
            !AuxTransaction(arm9.tlb, cartridge, [0x0A, 0x23, 0xA7], out a)) return 276;
        cartridge.Advance(200000);
        if (!AuxTransaction(arm9.tlb, cartridge, [0x0B, 0x23, 0], out a) || a != 0xA7 ||
            cartridge.backup.Data[0x123] != 0xA7) return 277;
        if (cartridge.backup.Configure("FLASH 512 KiB") != 0 ||
            !AuxTransaction(arm9.tlb, cartridge, [0x9F, 0, 0, 0], out a) || a != 0x13 ||
            !AuxTransaction(arm9.tlb, cartridge, [6], out a) ||
            !AuxTransaction(arm9.tlb, cartridge, [2, 1, 2, 3, 0xA5], out a)) return 278;
        cartridge.Advance(1000000);
        if (!AuxTransaction(arm9.tlb, cartridge, [6], out a) ||
            !AuxTransaction(arm9.tlb, cartridge, [2, 1, 2, 3, 0x5A], out a)) return 279;
        cartridge.Advance(1000000);
        if (!AuxTransaction(arm9.tlb, cartridge, [3, 1, 2, 3, 0], out a) || a != 0) return 280;
        if (!AuxTransaction(arm9.tlb, cartridge, [6], out a) ||
            !AuxTransaction(arm9.tlb, cartridge, [0xDB, 1, 2, 3], out a)) return 281;
        cartridge.Advance(1000000);
        if (!AuxTransaction(arm9.tlb, cartridge, [3, 1, 2, 3, 0], out a) || a != 0xFF) return 282;
        if (cartridge.backup.Configure("FRAM 32 KiB") != 0 ||
            !AuxTransaction(arm9.tlb, cartridge, [6], out a) ||
            !AuxTransaction(arm9.tlb, cartridge, [2, 0, 0xFF, 0xAB, 0xCD], out a) ||
            !AuxTransaction(arm9.tlb, cartridge, [5, 0], out a) || a != 0 ||
            cartridge.backup.Data[0x100] != 0xCD) return 283;
        string save = Path.Combine(Path.GetTempPath(), "PX86-NDS-" + Guid.NewGuid() + ".bin");
        cartridge.backup.Path = Backup.StoragePath(save, "FRAM 32 KiB");
        if (cartridge.backup.Flush() != 0 || cartridge.backup.Load(save, "FRAM 32 KiB") != 0 ||
            cartridge.backup.Data.Length != 32768 || cartridge.backup.Data[0xFF] != 0xAB ||
            cartridge.backup.Data[0x100] != 0xCD) return 284;
        File.Delete(Backup.StoragePath(save, "FRAM 32 KiB"));
        if (cartridge.backup.Detach() != 0) return 894;
        int geometryTests = GeometryCoordinateTests(hw.ppu.geometry);
        if (geometryTests != 0) return geometryTests;
        int dmaOwnershipTests = DMAOwnershipTests(arm9, arm7, hw.ppu.geometry);
        if (dmaOwnershipTests != 0) return dmaOwnershipTests;
        int instructionTests = ARMInstructionTests(arm9, arm7);
        if (instructionTests != 0) return instructionTests;
        // Save/load actual device state and reject a state for another cartridge.
        arm9.Reset(); arm7.Reset(); hw.Reset();
        cartridge.ROM = new byte[0x200];
        cartridge.ROMSize = 0x200;
        if (cartridge.backup.Load(save, "EEPROM 64 KiB") != 0) return 401;
        if (arm9.tlb.TLB_Write(address, 32, 0xE3A00001) != 0) return 402;
        arm9.Position = address; arm7.Position = 0x03800100;
        arm9.GPr[3].u32 = 0x12345678;
        cartridge.backup.Data[7] = 0x5A;
        if (arm9.tlb.TLB_Write(0x04000247, 8, 1) != 0) return 403;
        string statePath = Path.Combine(Path.GetTempPath(), "PX86-NDS-" + Guid.NewGuid() + ".sav");
        if (!PX86.NDSEmulator.SaveStates.SaveState.Save(statePath, hw)) return 404;
        arm9.GPr[3].u32 = 0; arm9.Position = 0; arm7.Position = 0;
        // State loading must restore the recorded geometry and bind its own file.
        if (cartridge.backup.Load(save, "EEPROM 512 B") != 0) return 895;
        cartridge.backup.Data[7] = 0;
        if (arm9.tlb.TLB_Write(address, 32, 0xE3A00002) != 0 || arm9.tlb.TLB_Write(0x04000247, 8, 2) != 0) return 405;
        if (!PX86.NDSEmulator.SaveStates.SaveState.Load(statePath, hw)) return 406;
        if (arm9.Position != address || arm7.Position != 0x03800100 || arm9.GPr[3].u32 != 0x12345678 || cartridge.backup.Data[7] != 0x5A || !cartridge.backup.Dirty) return 407;
        if (cartridge.backup.DeviceType != "EEPROM 64 KiB" || cartridge.backup.Selection != "Save state" ||
            cartridge.backup.Path != Backup.StoragePath(save, "EEPROM 64 KiB") || cartridge.backup.Flush() != 0 ||
            File.ReadAllBytes(Backup.StoragePath(save, "EEPROM 64 KiB"))[7] != 0x5A ||
            File.ReadAllBytes(Backup.StoragePath(save, "EEPROM 512 B"))[7] != 0xFF) return 896;
        if (arm9.tlb.TLB_Read(address, 32, out a) != 0 || a != 0xE3A00001 || arm9.tlb.TLB_Read(0x04000247, 8, out a) != 0 || a != 1) return 408;
        // Repeat the same state load to exercise reusable staging and verify
        // logical lengths rather than the larger rented buffer capacities.
        for (int load = 0; load < 3; load++)
        {
            arm9.GPr[3].u32 = (uint)load;
            if (!PX86.NDSEmulator.SaveStates.SaveState.Load(statePath, hw) ||
                arm9.GPr[3].u32 != 0x12345678 || cartridge.backup.Data[7] != 0x5A) return 724;
        }
        // Quick Play starts without consulting automatic or manual backup selection.
        if (cartridge.backup.PrepareStateLoad(save) != 0 || cartridge.backup.Data.Length != 0 ||
            !PX86.NDSEmulator.SaveStates.SaveState.Load(statePath, hw) || cartridge.backup.Data[7] != 0x5A ||
            cartridge.backup.DeviceType != "EEPROM 64 KiB") return 897;
        // Same capacity but different technology is also restored from the state.
        if (cartridge.backup.Load(save, "EEPROM 8 KiB") != 0) return 898;
        cartridge.backup.Data[9] = 0xA5;
        string sameSizeState = statePath + ".same";
        if (!PX86.NDSEmulator.SaveStates.SaveState.Save(sameSizeState, hw) ||
            cartridge.backup.Load(save, "FRAM 8 KiB") != 0 ||
            !PX86.NDSEmulator.SaveStates.SaveState.Load(sameSizeState, hw) ||
            cartridge.backup.DeviceType != "EEPROM 8 KiB" || cartridge.backup.Data[9] != 0xA5 ||
            cartridge.backup.Path != Backup.StoragePath(save, "EEPROM 8 KiB") || cartridge.backup.Flush() != 0 ||
            File.ReadAllBytes(Backup.StoragePath(save, "FRAM 8 KiB"))[9] != 0xFF) return 899;
        cartridge.ROM[0] = 1;
        if (PX86.NDSEmulator.SaveStates.SaveState.Load(statePath, hw)) return 409;
        File.Delete(statePath);
        File.Delete(sameSizeState);
        if (cartridge.backup.Detach() != 0) return 900;
        foreach (string type in new[] { "EEPROM 64 KiB", "EEPROM 512 B", "EEPROM 8 KiB", "FRAM 8 KiB" })
            File.Delete(Backup.StoragePath(save, type));
        if (PX86.Menus.ConsoleSettings.NintendoDS.RenderLinesOf("Native (No Scaling)") != 192 ||
            PX86.Menus.ConsoleSettings.NintendoDS.RenderLinesOf("512x384 (2x)") != 384 ||
            PX86.Menus.ConsoleSettings.NintendoDS.RenderLinesOf("4x Pixels (4x the pixel count)") != 384 ||
            PX86.Menus.ConsoleSettings.NintendoDS.RenderLinesOf("UHD (2160p, aspect kept)") != 2160) return 410;
        hw.ppu.Reset();
        {
            byte* oam = RAM.OAM;
            for (int i = 0; i < 256; i++) *(ushort*)(oam + i * 8) = 0x0200;
            *(ushort*)oam = 250; *(ushort*)(oam + 2) = 0;
        }
        if (hw.ppu.Advance(1606, arm9.tlb) != 0) return 411;
        fixed (byte* frameData = hw.ppu.FrameState)
            if (*(uint*)(frameData + PPU.SpriteMaskOffset) != 1) return 412;
        int affineTests = AffineLineTests(arm9, hw.ppu);
        if (affineTests != 0) return affineTests;
        int startupTests = StartupDisplayTests(hw.ppu);
        if (startupTests != 0) return startupTests;
        int displayTests = DisplayLineTests(arm9, hw.ppu);
        if (displayTests != 0) return displayTests;
        int ioTests = AbsentIOTests(arm9, arm7);
        if (ioTests != 0) return ioTests;
        int fifoTests = DisplayDMATests(arm9, hw.ppu);
        if (fifoTests != 0) return fifoTests;
        int bankTests = BankMappingPerformanceTests(arm9, arm7);
        if (bankTests != 0) return bankTests;
        int bootTests = DirectBootTests(arm9, arm7, hw);
        if (bootTests != 0) return bootTests;
        int storageTests = ReusableStorageTests();
        if (storageTests != 0) return storageTests;
        int sortTests = PolygonSortTests(hw.ppu.geometry);
        if (sortTests != 0) return sortTests;
        int lifetimeTests = ResetStorageTests(arm9, arm7, hw);
        if (lifetimeTests != 0) return lifetimeTests;
        string metrics = PX86.NDSEmulator.SystemMetrics.Build(1, 60, 60, 0, 0, true,
            arm9, arm7, hw, 0, 0, 0, 0, 0, 0, 0, 0);
        string selection = hw.cartridge.backup.Selection;
        string selectionSuffix = selection.Length == 0 ? string.Empty : $" ({selection})";
        if (!metrics.Contains($"FRAME  {hw.ppu.Frames}{Environment.NewLine}{Environment.NewLine}EEPROM: {hw.cartridge.backup.DeviceType}{selectionSuffix}{Environment.NewLine}{Environment.NewLine}ARM9 ")) return 888;
        int identifierTests = BackupIdentifierTests();
        if (identifierTests != 0) return identifierTests;
        int nandTests = NANDCartridgeTests(arm9, arm7, hw);
        if (nandTests != 0) return nandTests;
        Console.WriteLine("NDS processor/cache/boot-device/save-state/graphics tests passed.");
        return 0;
    }

    private static int BackupIdentifierTests()
    {
        byte[] rom = new byte[0x800];
        (string Code, string Type)[] cases =
        [
            ("Y6ZD", "None"),
            ("CNJE", "EEPROM 512 B"),
            ("A2DC", "EEPROM 8 KiB"),
            ("YB9D", "EEPROM 64 KiB"),
            ("AAFA", "EEPROM 128 KiB"),
            ("YSRD", "FLASH 256 KiB"),
            ("ADAD", "FLASH 512 KiB"),
            ("YBND", "FLASH 1 MiB"),
            ("UAMA", "NAND 8 MiB"),
            ("UORE", "NAND 16 MiB"),
            ("USKV", "NAND 64 MiB"),
            ("CNJP", "EEPROM 512 B"),
            ("UZPI", "Unsupported"),
            ("CNJZ", ""),
            ("cnje", ""),
            ("0000", ""),
            ("ASMC", "EEPROM 8 KiB"),
            ("ASMK", "EEPROM 512 B")
        ];
        foreach (var item in cases)
        {
            System.Text.Encoding.ASCII.GetBytes(item.Code.AsSpan(), rom.AsSpan(0x0C, 4));
            if (Backup.Identify(rom) != item.Type) return 870;
        }
        if (Backup.Identify(rom.AsSpan(0, 0x1FF)).Length != 0) return 874;
        System.Text.Encoding.ASCII.GetBytes("CNJE".AsSpan(), rom.AsSpan(0x0C, 4));
        // Lookup depends only on the cartridge header, not ARM9 opcodes.
        Cartridge card = new();
        foreach (string type in Backup.Types)
        {
            if (type == Backup.Automatic) continue;
            if (card.backup.Configure(type) != 0 || card.backup.DeviceType != type) return 883;
        }
        if (card.backup.Configure(Backup.Automatic, new byte[2097152]) != -2) return 884;
        string folder = Path.Combine(Path.GetTempPath(), "PX86-NDS-Identify-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "hash.bin");
        Directory.CreateDirectory(folder);
        try
        {
            if (Backup.StoragePath(path, "EEPROM 512 B") != Path.Combine(folder, "hash_eeprom_512b.bin") ||
                Backup.StoragePath(path, "EEPROM 64 KiB") != Path.Combine(folder, "hash_eeprom_64kb.bin") ||
                Backup.StoragePath(path, "FLASH 2 MiB") != Path.Combine(folder, "hash_flash_2mb.bin")) return 901;
            // A legacy file is neither an identification source nor a migration target.
            byte[] previous = new byte[65536]; previous[0] = 0x5A; previous[^1] = 0xA5;
            File.WriteAllBytes(path, previous);
            using (MemoryStream stream = new(rom)) if (card.LoadROM(stream) != 0) return 875;
            if (card.LoadBackup(path, Backup.Automatic) != 0 || card.backup.Data.Length != 512 ||
                card.backup.Selection != "Automatic: ROM header CNJE" || !File.Exists(Backup.StoragePath(path, "EEPROM 512 B"))) return 876;
            card.backup.Transfer(6); card.backup.Deselect();
            card.backup.Transfer(2); card.backup.Transfer(0x34); card.backup.Transfer(0x7B); card.backup.Deselect();
            if (card.LoadBackup(path, "EEPROM 64 KiB") != 0 || card.backup.Selection != "Manual" ||
                card.backup.Data.Length != 65536 || card.backup.Data[0x34] != 0xFF) return 889;
            card.backup.Transfer(6); card.backup.Deselect();
            card.backup.Transfer(2); card.backup.Transfer(0); card.backup.Transfer(0x34); card.backup.Transfer(0xA5); card.backup.Deselect();
            if (card.LoadBackup(path, Backup.Automatic) != 0 || card.backup.Data[0x34] != 0x7B ||
                card.backup.DeviceType != "EEPROM 512 B") return 892;
            if (card.LoadBackup(path, "EEPROM 64 KiB") != 0 || card.backup.Data[0x34] != 0xA5) return 893;
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(previous)) return 891;
            System.Text.Encoding.ASCII.GetBytes("YBND".AsSpan(), rom.AsSpan(0x0C, 4));
            using (MemoryStream stream = new(rom)) if (card.LoadROM(stream) != 0) return 885;
            if (card.LoadBackup(path, Backup.Automatic) != 0 || card.backup.DeviceType != "FLASH 1 MiB") return 886;
            System.Text.Encoding.ASCII.GetBytes("UAMA".AsSpan(), rom.AsSpan(0x0C, 4));
            using (MemoryStream stream = new(rom)) if (card.LoadROM(stream) != 0) return 873;
            if (card.LoadBackup(path, Backup.Automatic) != -2 || !card.backup.Error.Contains("NAND 8 MiB")) return 871;
            System.Text.Encoding.ASCII.GetBytes("Y6ZD".AsSpan(), rom.AsSpan(0x0C, 4));
            using (MemoryStream stream = new(rom)) if (card.LoadROM(stream) != 0) return 872;
            if (card.LoadBackup(path, Backup.Automatic) != 0 || card.backup.DeviceType != "None") return 877;
            Array.Clear(rom);
            using (MemoryStream stream = new(rom)) if (card.LoadROM(stream) != 0) return 878;
            // Even with three device-specific files and a legacy file, an unknown ROM cannot select by file size.
            if (card.LoadBackup(path, Backup.Automatic) != -2) return 879;
            if (card.LoadBackup(path, "EEPROM 8 KiB") != 0 || card.backup.Data.Length != 8192) return 880;
            if (card.LoadBackup(path, Backup.Automatic) != -2) return 881;
            if (card.LoadBackup(path, "None") != 0 || card.backup.Path.Length != 0) return 902;
            return 0;
        }
        finally { Directory.Delete(folder, true); }
    }

    private static int NANDCartridgeTests(ARM9Processor arm9, ARM7Processor arm7, HWController hw)
    {
        // A trimmed synthetic NTR NAND ROM: the header describes the physical
        // 128 MiB chip, with a 16 MiB writable region beginning at 06A00000.
        Cartridge card = hw.cartridge;
        const uint saveBase = 0x06A00000;
        const uint romControl = 0x040001A4;
        const uint dataPort = 0x04100010;
        const uint commandBase = 0x040001A8;
        const uint encrypted = 0xA0402000;
        string folder = Path.Combine(Path.GetTempPath(), "PX86-NDS-NAND-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string backupPath = Path.Combine(folder, "backup.bin");
        string statePath = Path.Combine(folder, "slot.sav");
        try
        {
            card.backup.Detach();
            byte[] image = new byte[0x10000];
            image[0x0C] = (byte)'U'; image[0x0D] = (byte)'N'; image[0x0E] = (byte)'D'; image[0x0F] = (byte)'E';
            image[0x14] = 10;
            fixed (byte* rom = image)
            {
                *(ushort*)(rom + 0x94) = 0x350;
                *(ushort*)(rom + 0x96) = 0x350;
                *(uint*)(rom + 0x8000) = 0x12345678;
            }
            using (MemoryStream stream = new(image)) if (card.LoadROM(stream) != 0) return 800;
            if (card.NANDBase != saveBase || card.ChipID != 0x88007FEC || card.LoadBackup(backupPath, Backup.Automatic) != 0 ||
                card.backup.Data.Length != 0x1000000 || card.backup.DeviceType != "NAND 16 MiB") return 801;
            arm9.Reset(); arm7.Reset(); hw.Reset();
            RAM.ARM9_HW_REGS[0x205] &= 0xF7;
            RAM.ARM7_HW_REGS[0x205] &= 0xF7;
            card.BootComplete(0);

            int Command(TLB bus, byte command, uint target, uint control)
            {
                uint first = command | ((target >> 24) << 8) | (((target >> 16) & 255) << 16) | (((target >> 8) & 255) << 24);
                int result = bus.TLB_Write(commandBase, 32, first);
                if (result != 0) return result;
                result = bus.TLB_Write(commandBase + 4, 32, target & 255);
                return result == 0 ? bus.TLB_Write(romControl, 32, control) : result;
            }
            bool NoData(byte command, uint target = 0)
            {
                if (Command(arm9.tlb, command, target, encrypted) != 0) return false;
                card.Advance(100);
                return (card.ROMControl & 0x80000000) == 0;
            }
            bool Status(uint expected)
            {
                if (Command(arm9.tlb, 0xD6, 0, encrypted | 0x07000000) != 0) return false;
                card.Advance(100);
                return arm9.tlb.TLB_Read(dataPort, 32, out uint v) == 0 && v == expected;
            }
            // Exact reported transfer control: command 94 with a 512-byte block.
            if (Command(arm9.tlb, 0x94, 0, 0xA1416657) != 0) return 802;
            card.Advance(100000);
            for (int i = 0; i < 128; i++)
            {
                if ((card.ROMControl & 0x00800000) == 0 || arm9.tlb.TLB_Read(dataPort, 32, out uint word) != 0) return 803;
                if (i == 0 && word != 0x9500F1EC || i == 1 && word != 0x40) return 804;
                if (i >= 6 && i < 10)
                    fixed (byte* bytes = card.backup.Data)
                        if (word != *(uint*)(bytes + card.backup.Data.Length - 0x800 + (i - 6) * 4)) return 805;
                card.Advance(100);
            }
            if ((card.ROMControl & 0x80000000) != 0 || (arm9.cpuio.IF & (1u << 19)) == 0 || !Status(0x20202020)) return 806;
            if (!NoData(0xB2, saveBase) || !NoData(0x85) || !Status(0x30303030)) return 807;

            // Four 512-byte transfers form one NAND page. The third transfer
            // exercises the cartridge DMA write request rather than CPU stores.
            for (int chunk = 0; chunk < 4; chunk++)
            {
                if (Command(arm9.tlb, 0x81, saveBase, encrypted | 0x41000000) != 0) return 808;
                card.Advance(100);
                const uint source = 0x02004000;
                if (chunk == 2)
                {
                    arm9.dmac.Reset();
                    for (uint i = 0; i < 128; i++)
                        if (arm9.tlb.TLB_Write(source + i * 4, 32, 0xCAFE0000u | (uint)(chunk * 128) | i) != 0) return 809;
                    if (arm9.tlb.TLB_Write(0x040000B0, 32, source) != 0 ||
                        arm9.tlb.TLB_Write(0x040000B4, 32, dataPort) != 0 ||
                        arm9.tlb.TLB_Write(0x040000B8, 32, 0xAC400080) != 0) return 810;
                }
                for (int i = 0; i < 128; i++)
                {
                    if ((card.ROMControl & 0x00800000) == 0) return 811;
                    uint value = 0xCAFE0000u | (uint)(chunk * 128 + i);
                    int result = chunk == 2 ? arm9.dmac.Advance(1, true, cardWrite: true) : arm9.tlb.TLB_Write(dataPort, 32, value);
                    if (result != 0) return 812;
                    card.Advance(100);
                }
                if ((card.ROMControl & 0x80000000) != 0 || card.backup.Data[0] != 0xFF) return 813;
                if (chunk == 0)
                {
                    // Restore both the 16 MiB backup section and the partly
                    // populated NAND command state without losing the first page segment.
                    if (!PX86.NDSEmulator.SaveStates.SaveState.Save(statePath, hw)) return 814;
                    if (!NoData(0x84) || !PX86.NDSEmulator.SaveStates.SaveState.Load(statePath, hw)) return 815;
                }
            }
            if (!NoData(0x82) || !Status(0) || card.backup.Data[0] != 0) return 816;
            card.Advance(40000);
            if (!Status(0x20202020) || !NoData(0x84)) return 817;
            // Verify all 512 words through the actual cartridge data port.
            for (int chunk = 0; chunk < 4; chunk++)
            {
                if (Command(arm9.tlb, 0xB7, saveBase + (uint)(chunk * 0x200), encrypted | 0x01000000) != 0) return 818;
                card.Advance(100);
                for (int i = 0; i < 128; i++)
                {
                    if (arm9.tlb.TLB_Read(dataPort, 32, out uint word) != 0 || word != (0xCAFE0000u | (uint)(chunk * 128 + i))) return 819;
                    card.Advance(100);
                }
            }
            // A NAND address must not expose writable storage while in ROM mode.
            if (!NoData(0x8B) || Command(arm9.tlb, 0xB7, saveBase, encrypted | 0x01000000) != 0) return 820;
            card.Advance(100);
            for (int i = 0; i < 128; i++)
            {
                if (arm9.tlb.TLB_Read(dataPort, 32, out uint word) != 0 || word != uint.MaxValue) return 821;
                card.Advance(100);
            }
            // Ordinary ROM data is still readable after leaving NAND write mode.
            if (Command(arm9.tlb, 0xB7, 0x8000, encrypted | 0x01000000) != 0) return 825;
            card.Advance(100);
            for (int i = 0; i < 128; i++)
            {
                if (arm9.tlb.TLB_Read(dataPort, 32, out uint word) != 0 || (i == 0 && word != 0x12345678)) return 826;
                card.Advance(100);
            }
            if (card.backup.Flush() != 0 || !File.Exists(Backup.StoragePath(backupPath, "NAND 16 MiB"))) return 822;
            fixed (byte* storage = card.backup.Data)
            {
                card.Reset();
                if (card.LoadBackup(backupPath, Backup.Automatic) != 0) return 823;
                fixed (byte* reused = card.backup.Data)
                    if (storage != reused || *(uint*)reused != 0xCAFE0000) return 824;
            }
            return 0;
        }
        finally
        {
            card.backup.Detach();
            card.ROMSize = 0; card.Reset();
            Directory.Delete(folder, true);
        }
    }

    private static int ResetStorageTests(ARM9Processor arm9, ARM7Processor arm7, HWController hw)
    {
        var mappings9 = arm9.tlb.table;
        var writes9 = arm9.tlb.writeTable;
        var fetches9 = arm9.tlb.fetchTable;
        var mappings7 = arm7.tlb.table;
        var decoded9 = arm9.RegionCaches;
        var decoded7 = arm7.RegionCaches;
        var execution9 = arm9.RegionXCaches;
        var execution7 = arm7.RegionXCaches;
        var frame = hw.ppu.FrameState;
        var rom = hw.cartridge.ROM;
        var firmware = hw.firmware.Data;
        var runtime9 = arm9.runState;
        var runtime7 = arm7.runState;
        for (int i = 0; i < 8; i++)
        {
            arm9.Reset();
            arm7.Reset();
            hw.Reset();
            if (!ReferenceEquals(mappings9, arm9.tlb.table) || !ReferenceEquals(writes9, arm9.tlb.writeTable) ||
                !ReferenceEquals(fetches9, arm9.tlb.fetchTable) || !ReferenceEquals(mappings7, arm7.tlb.table)) return 720;
            if (!ReferenceEquals(decoded9, arm9.RegionCaches) || !ReferenceEquals(decoded7, arm7.RegionCaches) ||
                !ReferenceEquals(execution9, arm9.RegionXCaches) || !ReferenceEquals(execution7, arm7.RegionXCaches)) return 721;
            if (!ReferenceEquals(frame, hw.ppu.FrameState) || !ReferenceEquals(rom, hw.cartridge.ROM) ||
                !ReferenceEquals(firmware, hw.firmware.Data)) return 722;
            if (runtime9 != arm9.runState || runtime7 != arm7.runState) return 723;
        }
        return 0;
    }

    private static int ReusableStorageTests()
    {
        Cartridge card = new();
        byte[] large = new byte[0x1000], small = new byte[0x200];
        large[^1] = 0xA5; small[0] = 0x5A;
        using (MemoryStream stream = new(large)) if (card.LoadROM(stream) != 0) return 700;
        byte[] backing = card.ROM;
        card.ROMSize = 0;
        using (MemoryStream stream = new(small)) if (card.LoadROM(stream) != 0) return 701;
        if (!ReferenceEquals(card.ROM, backing) || card.ROMSize != small.Length || card.ROM[0] != 0x5A) return 702;
        using (MemoryStream stream = new(large)) if (card.LoadROM(stream) != 0) return 703;
        if (!ReferenceEquals(card.ROM, backing) || card.ROMSize != large.Length || card.ROM[^1] != 0xA5) return 704;
        Firmware firmware = new();
        using (MemoryStream stream = new(new byte[0x40000])) firmware.Load(stream);
        byte[] first = firmware.Data;
        using (MemoryStream stream = new(new byte[0x80000])) firmware.Load(stream);
        byte[] second = firmware.Data;
        using (MemoryStream stream = new(new byte[0x40000])) firmware.Load(stream);
        if (!ReferenceEquals(first, firmware.Data)) return 705;
        using (MemoryStream stream = new(new byte[0x80000])) firmware.Load(stream);
        if (!ReferenceEquals(second, firmware.Data)) return 706;
        Backup backup = new();
        if (backup.Configure("EEPROM 64 KiB") != 0) return 707;
        fixed (byte* memory = backup.Data)
        {
            backup.Data[0] = 0xA5;
            if (backup.Configure("None") != 0 || backup.Data.Length != 0 ||
                backup.Configure("EEPROM 8 KiB") != 0 || backup.Data[0] != 0xFF) return 708;
            fixed (byte* reused = backup.Data) if (memory != reused) return 709;
            if (backup.Configure("EEPROM 64 KiB") != 0) return 710;
            fixed (byte* reused = backup.Data) if (memory != reused) return 711;
        }
        return 0;
    }

    private static int PolygonSortTests(Geometry gx)
    {
        for (uint manual = 0; manual <= 1; manual++)
        {
            gx.Reset();
            // Latch sorting mode for the next bank, then submit deliberately
            // interleaved opaque/translucent polygons at different Y bounds.
            if (gx.WriteCommand(0x540, manual) != 0 || gx.Advance(1024, false) != 0 || gx.Advance(512, true) != 0 ||
                gx.WriteCommand(0x580, 0xBFFF0000) != 0) return 712;
            int[] bottom = [-2048, 2048, -1024, 2048, 0, 1024];
            uint[] alpha = [31, 31, 16, 31, 16, 31];
            for (int i = 0; i < bottom.Length; i++)
            {
                int y = bottom[i];
                if (gx.WriteCommand(0x4A4, ((uint)i << 24) | (alpha[i] << 16) | 0xC0u) != 0 || gx.WriteCommand(0x500, 0) != 0) return 713;
                // 3 vertices; screen-space Y is reversed from the input.
                uint a = (uint)unchecked((ushort)-512) | ((uint)(ushort)(short)y << 16);
                uint b = 512u | ((uint)(ushort)(short)y << 16);
                uint c = ((uint)(ushort)(short)(y+512) << 16);
                foreach (uint v in new uint[] { a,b,c })
                    if (gx.WriteCommand(0x48C, v) != 0 || gx.WriteCommand(0x48C, 0) != 0) return 714;
            }
            if (gx.WriteCommand(0x540, 0) != 0 || gx.Advance(4096, false) != 0 || gx.Advance(512, true) != 0) return 715;
            uint[] records = new uint[Geometry.RenderWords];
            fixed (uint* data = records) gx.CopyRenderList(data);
            if (records[0] != 6) return 716;
            int[] expected = manual == 0 ? [1,3,5,0,4,2] : [1,3,5,0,2,4];
            for (int i = 0; i < expected.Length; i++)
                if ((records[4 + Geometry.TileCount * Geometry.TileWords + i * Geometry.PolygonWords + 1] >> 24) != (uint)expected[i]) return 717;
        }
        gx.Reset();
        return 0;
    }

    private static int AbsentIOTests(ARM9Processor arm9, ARM7Processor arm7)
    {
        arm9.dmac.Reset();
        arm9.Halted = arm9.BusStalled = false;
        *arm9.CPSR = 0xDF;
        arm9.tlb.MapTCM(0, 0, 0);
        const uint code = 0x02063E30, probe = 0x04004000;
        if (arm9.tlb.TLB_Write(code, 32, 0xE5D33000) != 0) return 640;
        arm9.GPr[3].u32 = probe;
        arm9.Position = code;
        if (arm9.RunX(1) != 1 || arm9.GPr[3].u32 != 0) return 641;
        foreach (uint p in new uint[] { 0x04002000, probe, probe + 8, 0x04808000, 0x04FFFFFC })
            foreach (int width in new int[] { 8, 16, 32 })
                if (arm9.tlb.TLB_Write(p, width, uint.MaxValue) != 0 ||
                    arm9.tlb.TLB_Read(p, width, out uint value) != 0 || value != 0) return 642;
        if (arm7.tlb.TLB_Read(probe + 8, 32, out uint scfg) != 0 || scfg != 0 ||
            arm7.tlb.TLB_Write(probe, 16, 0xFFFF) != 0 ||
            arm7.tlb.TLB_Read(probe, 16, out scfg) != 0 || scfg != 0) return 643;
        // Device handlers and unsupported mappings still signal their own errors.
        if (arm9.tlb.TLB_Read(0x04000320, 32, out _) != -2 ||
            arm9.tlb.TLB_Read(0x01000000, 32, out _) != -2 ||
            arm9.tlb.TLB_Write(code + 4, 32, uint.MaxValue) != 0) return 644;
        if (arm9.tlb.DMA_Transfer(probe, code + 4, 4, 0, 0, 1) != 1 ||
            arm9.tlb.TLB_Read(code + 4, 32, out scfg) != 0 || scfg != 0) return 645;
        return 0;
    }

    private static int DisplayDMATests(ARM9Processor arm9, PPU ppu)
    {
        const uint source = 0x02020000, fifo = 0x04000068;
        arm9.dmac.Reset();
        ppu.Reset();
        arm9.cpuio.IF &= ~(1u << 8);
        // A unique value per pixel exposes stale FIFO contents or skipped bursts.
        for (int i = 0; i < PPU.ScreenWidth * PPU.ScreenHeight; i += 2)
        {
            uint data = (uint)(i + 1) | ((uint)(i + 2) << 16);
            if (arm9.tlb.TLB_Write(source + (uint)i * 2, 32, data) != 0) return 646;
        }
        if (arm9.tlb.TLB_Write(0x04000064, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000000, 32, 0x00030000) != 0 ||
            arm9.tlb.TLB_Write(0x040000B0, 32, source) != 0 ||
            arm9.tlb.TLB_Write(0x040000B4, 32, fifo) != 0 ||
            arm9.tlb.TLB_Write(0x040000B8, 32, 0xE4400004) != 0) return 647;
        // 64-clock slices cross the 48-clock refill boundaries; do not assume
        // that the caller runs exactly one DMA burst per advance.
        for (int cycles = 0; cycles < PPU.ScreenHeight * PPU.ScanlineCycles; cycles += 64)
            if (ppu.Advance(64, arm9.tlb) != 0) return 648;
        fixed (byte* frame = ppu.FrameState)
        {
            ushort* pixels = (ushort*)(frame + PPU.DisplayFIFOOffset);
            for (int i = 0; i < PPU.ScreenWidth * PPU.ScreenHeight; i++)
                if (pixels[i] != (ushort)(i + 1)) return 649;
        }
        if ((arm9.dmac.Control[0] & 0x80000000u) != 0 || (arm9.cpuio.IF & (1u << 8)) == 0 || arm9.dmac.CPUBlocked) return 650;
        arm9.dmac.Reset();
        arm9.tlb.TLB_Write(0x04000000, 32, 0);
        ppu.Reset();
        return 0;
    }

    private static int AffineLineTests(ARM9Processor arm9, PPU ppu)
    {
        ppu.Reset();
        if (arm9.tlb.TLB_Write(0x04000064, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000000, 32, 0x00010000) != 0 ||
            arm9.tlb.TLB_Write(0x0400000C, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x0400100C, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000020, 32, 0x01000100) != 0 ||
            arm9.tlb.TLB_Write(0x04000024, 32, 0xFF000000) != 0 ||
            arm9.tlb.TLB_Write(0x04000028, 32, 0x00000300) != 0 ||
            arm9.tlb.TLB_Write(0x0400002C, 32, 0x00000500) != 0 ||
            arm9.tlb.TLB_Write(0x04001030, 32, 0x02000100) != 0 ||
            arm9.tlb.TLB_Write(0x04001034, 32, 0x01000000) != 0 ||
            arm9.tlb.TLB_Write(0x04001038, 32, 0x0FFFFF00) != 0 ||
            arm9.tlb.TLB_Write(0x0400103C, 32, 0x00000200) != 0 ||
            ppu.Advance(1606, arm9.tlb) != 0) return 680;
        if (ppu.Advance(PPU.ScanlineCycles - 1606, arm9.tlb) != 0 ||
            ppu.Advance(1606, arm9.tlb) != 0) return 681;
        fixed (byte* frame = ppu.FrameState)
        {
            byte* a = frame + PPU.ScanlineOffset;
            byte* b = a + PPU.ScanlineStride;
            if (*(int*)(a + 0x28) != 0x300 || *(int*)(a + 0x2C) != 0x500 ||
                *(int*)(b + 0x28) != 0x400 || *(int*)(b + 0x2C) != 0x400 ||
                *(int*)(a + 0xB8) != -256 || *(int*)(b + 0xB8) != 256 ||
                *(int*)(b + 0xBC) != 0x300) return 682;
        }
        // Round-trip a partially displayed frame, not just the reset state.
        using (var lcdState = new MemoryStream())
        {
            using var writer = new BinaryWriter(lcdState, System.Text.Encoding.UTF8, true);
            ppu.WriteState(writer);
            writer.Flush();
            ppu.Reset();
            lcdState.Position = 0;
            using var reader = new BinaryReader(lcdState, System.Text.Encoding.UTF8, true);
            ppu.ReadState(reader);
            if (lcdState.Position != lcdState.Length) return 685;
        }
        if (ppu.Advance(PPU.ScanlineCycles - 1606, arm9.tlb) != 0 ||
            arm9.tlb.TLB_Write(0x04000028, 32, 0x300) != 0 ||
            arm9.tlb.TLB_Write(0x04000024, 32, 0x02000000) != 0 ||
            ppu.Advance(1606, arm9.tlb) != 0 ||
            ppu.Advance(PPU.ScanlineCycles - 1606, arm9.tlb) != 0 ||
            ppu.Advance(1606, arm9.tlb) != 0) return 683;
        fixed (byte* frame = ppu.FrameState)
        {
            byte* a = frame + PPU.ScanlineOffset + 2 * PPU.ScanlineStride;
            if (*(int*)(a + 0x28) != 0x300 || *(int*)(a + 0x2C) != 0x300 ||
                *(int*)(a + PPU.ScanlineStride + 0x2C) != 0x500) return 684;
        }
        ppu.Reset();
        return 0;
    }

    private static int StartupDisplayTests(PPU ppu)
    {
        ppu.Reset();
        fixed (byte* frame = ppu.FrameState)
        {
            byte* row = frame + PPU.ScanlineOffset;
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 3) return 800;
            *(ushort*)(row + 0x100) = 0x820F;
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 3) return 801;
            *(uint*)row = 0x00010080; // forced blank does not release startup
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 3) return 802;
            *(uint*)row = 0x00010000; // Engine A on upper LCD
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 2) return 803;
            *(ushort*)(row + 0x100) = 0x020F; // swap physical LCD routing
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 1) return 804;
            *(uint*)row = 0x00020080; // direct VRAM display bypasses forced blank
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 1) return 805;
            *(uint*)(row + 0x80) = 0x00010000;
            *(ushort*)(row + 0x100) = 0x000F; // Engine B powered down
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 1) return 806;
            *(ushort*)(row + 0x100) = 0x020F;
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 0) return 807;
            *(uint*)row = *(uint*)(row + 0x80) = 0;
            if (PPUVulkan.PendingStartupScreens(frame, 0) != 0) return 808;
            // A valid late scanline independently releases its physical LCD.
            row += (PPU.ScreenHeight - 1) * PPU.ScanlineStride;
            *(ushort*)(row + 0x100) = 0x820F;
            *(uint*)(row + 0x80) = 0x00010000;
            if (PPUVulkan.PendingStartupScreens(frame, 3) != 1) return 809;
        }
        ppu.Reset();
        return 0;
    }

    private static int DisplayLineTests(ARM9Processor arm9, PPU ppu)
    {
        // A previously displayed LCDC bank may be cleared or remapped before
        // the Vulkan frame is queued. The first line must retain its data.
        arm9.tlb.MapTCM(0, 0, 0);
        ppu.Reset();
        if (arm9.tlb.TLB_Write(0x04000064, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000240, 32, 0x00008080) != 0 ||
            arm9.tlb.TLB_Write(0x04000000, 32, 0x00020000) != 0 ||
            arm9.tlb.TLB_Write(0x06800000, 32, 0x03E0001F) != 0 ||
            ppu.Advance(1606, arm9.tlb) != 0) return 620;
        if (arm9.tlb.TLB_Write(0x06800000, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000000, 32, 0x00060000) != 0 ||
            arm9.tlb.TLB_Write(0x06820200, 32, 0x7C001234) != 0 ||
            ppu.Advance(PPU.ScanlineCycles - 1606, arm9.tlb) != 0 ||
            ppu.Advance(1606, arm9.tlb) != 0) return 621;
        if (arm9.tlb.TLB_Write(0x06820200, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000240, 32, 0x00008181) != 0) return 622;
        ppu.CaptureVRAM(arm9.tlb);
        fixed (byte* frame = ppu.FrameState)
        {
            if (*(uint*)(frame + PPU.DisplayFIFOOffset) != 0x03E0001F ||
                *(uint*)(frame + PPU.DisplayFIFOOffset + 512) != 0x7C001234) return 623;
            if (*(uint*)(frame + PPU.ScanlineOffset + 0x104) != 0x00008080 ||
                *(uint*)(frame + PPU.FrameMappingKeyOffset) != 0x00008181 ||
                *(int*)(frame + PPU.MappingOffset) != 0 ||
                *(int*)(frame + PPU.MappingOffset + 4) != 0x20000) return 624;
        }
        // Disabled/unmapped LCDC source must not reuse the previous frame's data.
        ppu.Reset();
        if (arm9.tlb.TLB_Write(0x04000240, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000000, 32, 0x00020000) != 0) return 625;
        fixed (byte* frame = ppu.FrameState) *(uint*)(frame + PPU.DisplayFIFOOffset) = 0xFFFFFFFF;
        if (ppu.Advance(1606, arm9.tlb) != 0) return 626;
        fixed (byte* frame = ppu.FrameState)
            if (*(uint*)(frame + PPU.DisplayFIFOOffset) != 0) return 627;

        // Capture's frame-start latch must survive a write clearing the live
        // enable bit. Distinct source words on successive rows detect early aborts.
        ppu.Reset();
        if (arm9.tlb.TLB_Write(0x04000000, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000240, 32, 0x00008080) != 0 ||
            arm9.tlb.TLB_Write(0x06800000, 32, 0x03E0801F) != 0 ||
            arm9.tlb.TLB_Write(0x06800200, 32, 0xFC000123) != 0 ||
            arm9.tlb.TLB_Write(0x06820000, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x06820200, 32, 0) != 0 ||
            arm9.tlb.TLB_Write(0x04000064, 32, 0xA0310000) != 0) return 628;
        for (int n = 0; n < PPU.Scanlines; n++)
            if (ppu.Advance(PPU.ScanlineCycles) != 0) return 629;
        if (ppu.Advance(1606) != 0 ||
            arm9.tlb.TLB_Read(0x06820000, 32, out uint pixel) != 0 || pixel != 0x03E0801F ||
            arm9.tlb.TLB_Write(0x04000064, 32, 0x20310000) != 0 ||
            ppu.Advance(PPU.ScanlineCycles - 1606) != 0 || ppu.Advance(1606) != 0 ||
            arm9.tlb.TLB_Read(0x06820200, 32, out pixel) != 0 || pixel != 0xFC000123) return 630;

        // A FIFO capture retains the actual RGB555/alpha words; the latch is
        // also used for FIFO sampling after bit 31 is cleared. VBlank, not
        // the following line zero, resets the read/write pointers.
        ppu.Reset();
        if (arm9.tlb.TLB_Write(0x04000064, 32, 0xA2310000) != 0 ||
            arm9.tlb.TLB_Write(0x06820000, 32, 0) != 0) return 631;
        // Offset the write pointer before VBlank so the reset is observable.
        ppu.WriteDisplayFIFO(0xFFFFFFFF, uint.MaxValue);
        for (int n = 0; n < PPU.ScreenHeight; n++)
            if (ppu.Advance(PPU.ScanlineCycles) != 0) return 632;
        ppu.WriteDisplayFIFO(0x83E0001F, uint.MaxValue);
        for (int n = PPU.ScreenHeight; n < PPU.Scanlines; n++)
            if (ppu.Advance(PPU.ScanlineCycles) != 0) return 633;
        if (arm9.tlb.TLB_Write(0x04000064, 32, 0x22310000) != 0 ||
            ppu.Advance(1606) != 0 ||
            arm9.tlb.TLB_Read(0x06820000, 32, out pixel) != 0 || pixel != 0x83E0001F) return 634;
        if (arm9.tlb.TLB_Write(0x04000064, 32, 0) != 0) return 635;
        ppu.Reset();
        return 0;
    }

    private static int DirectBootTests(ARM9Processor arm9, ARM7Processor arm7, HWController hw)
    {
        new Span<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM).Clear();
        new Span<byte>(RAM.SharedWRAM, RAM.SIZE_SHARED_WRAM).Clear();
        new Span<byte>(RAM.ARM7_WRAM, RAM.SIZE_ARM7_WRAM).Clear();
        new Span<byte>(RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS).Clear();
        new Span<byte>(RAM.ARM7_HW_REGS, RAM.SIZE_ARM7_HW_REGS).Clear();
        new Span<byte>(RAM.ITCM, RAM.SIZE_ITCM).Clear();
        new Span<byte>(RAM.DTCM, RAM.SIZE_DTCM).Clear();
        hw.cartridge.ROM = new byte[0x10000];
        hw.cartridge.ROMSize = 0x10000;
        hw.firmware.Data = new byte[0x40000];
        if (hw.cartridge.backup.Configure("None") != 0) return 600;
        fixed (byte* rom = hw.cartridge.ROM, firmware = hw.firmware.Data)
        {
            rom[0x14] = 9;
            *(uint*)(rom + 0x20) = 0x4000;
            *(uint*)(rom + 0x24) = 0x02000008;
            *(uint*)(rom + 0x28) = 0x02000000;
            *(uint*)(rom + 0x2C) = 0x804;
            *(uint*)(rom + 0x30) = 0x9000;
            *(uint*)(rom + 0x34) = 0x03800000;
            *(uint*)(rom + 0x38) = 0x03800000;
            *(uint*)(rom + 0x3C) = 4;
            *(uint*)(rom + 0x60) = 0x00416017;
            *(ushort*)(rom + 0x6C) = 0x1234;
            *(ushort*)(rom + 0x15E) = 0x5678;
            *(uint*)(rom + 0x4000) = *(uint*)(rom + 0x4004) = 0xE7FFDEFF;
            *(uint*)(rom + 0x4008) = 0xE3A00042; // MOV r0,#0x42
            *(uint*)(rom + 0x4800) = 0x12345678;
            *(uint*)(rom + 0x9000) = 0xE3A00037; // MOV r0,#0x37
            *(ushort*)(firmware + 0x20) = 0x7FC0;
            for (int copy = 0; copy < 2; copy++)
            {
                byte* settings = firmware + 0x3FE00 + copy * 0x100;
                *(ushort*)settings = 5;
                settings[2] = (byte)(copy + 1);
                *(ushort*)(settings + 0x70) = (ushort)copy;
                uint crc = 0xFFFF;
                for (int i = 0; i < 0x70; i++)
                {
                    crc ^= settings[i];
                    for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xA001u : 0);
                }
                *(ushort*)(settings + 0x72) = (ushort)crc;
            }
        }
        arm9.Reset(); arm7.Reset(); hw.Reset();
        if (arm9.Position != 0xFFFF0000 || arm7.Position != 0) return 601;
        if (hw.BootCartridge() != 0) { Console.Error.WriteLine(hw.LastError); return 602; }
        if (arm9.Position != 0x02000008 || arm7.Position != 0x03800000 ||
            *arm9.CPSR != 0x1F || *arm7.CPSR != 0x1F) return 603;
        if (arm9.GPr[13].u32 != 0x03002F7C || arm7.GPr[13].u32 != 0x0380FD80 ||
            arm9.CP15Control != 0x52078 || arm9.CP15DTCM != 0x0300000A || arm9.CP15ITCM != 0x20) return 604;
        if (arm9.tlb.table[0x03002F7C >> 12].region != TLB.DTCM ||
            arm7.tlb.table[0x037F8000 >> 12].region != TLB.SHARED_WRAM) return 605;
        if (arm9.tlb.TLB_Read(0x02000800, 32, out uint value) != 0 || value != 0x12345678 ||
            arm9.tlb.TLB_Read(0x027FF800, 32, out value) != 0 || value != 0x3FC2 ||
            arm9.tlb.TLB_Read(0x027FF808, 32, out value) != 0 || value != 0x12345678 ||
            arm9.tlb.TLB_Read(0x027FFC82, 8, out value) != 0 || value != 2) return 606;
        if (RAM.ARM9_HW_REGS[0x300] != 1 || RAM.ARM7_HW_REGS[0x300] != 1 ||
            RAM.ARM9_HW_REGS[0x247] != 3 || RAM.ARM7_HW_REGS[0x241] != 3 ||
            RAM.ARM9_HW_REGS[0x205] != 0xE8 || RAM.ARM7_HW_REGS[0x205] != 0xE8) return 607;
        if (arm9.RunX(1) != 1 || arm7.RunX(1) != 1 || arm9.GPr[0].u32 != 0x42 || arm7.GPr[0].u32 != 0x37) return 608;
        // Main-data command after the direct boot handoff, with both KEY2 directions active.
        hw.cartridge.Command[0] = 0xB8;
        if (hw.cartridge.WriteControl(0xA7402000, arm7.cpuio) != 0) return 609;
        hw.cartridge.Advance(1000000);
        if ((hw.cartridge.ROMControl & 0x00800000) == 0 || hw.cartridge.ReadData() != 0x3FC2 ||
            (hw.cartridge.ROMControl & 0x80000000) != 0) return 610;
        // Invalid image must be rejected before executing either CPU.
        fixed (byte* rom = hw.cartridge.ROM) *(uint*)(rom + 0x2C) = uint.MaxValue;
        if (hw.BootCartridge() != -2) return 611;
        // BIOS-only startup: clear the old cartridge, reset, and probe the empty bus.
        hw.cartridge.ROMSize = 0;
        new Span<byte>(RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS).Clear(); new Span<byte>(RAM.ARM7_HW_REGS, RAM.SIZE_ARM7_HW_REGS).Clear();
        arm9.Reset(); arm7.Reset(); hw.Reset();
        if (arm9.Position != 0xFFFF0000 || arm7.Position != 0 || RAM.ARM9_HW_REGS[0x300] != 0 || RAM.ARM7_HW_REGS[0x300] != 0) return 612;
        hw.cartridge.AuxControl = 0xC000;
        hw.cartridge.Command[0] = 0x90;
        if (hw.cartridge.WriteControl(0xA7000000, arm9.cpuio) != 0) return 613;
        hw.cartridge.Advance(1000000);
        if ((hw.cartridge.ROMControl & 0x00800000) == 0 || hw.cartridge.ReadData() != uint.MaxValue ||
            (hw.cartridge.ROMControl & 0x80000000) != 0 || (arm9.cpuio.IF & (1u << 19)) == 0) return 614;
        return 0;
    }

    private static int BankMappingPerformanceTests(ARM9Processor arm9, ARM7Processor arm7)
    {
        // A VRAM bank switch must preserve unrelated mappings and private TCM,
        // including TCM deliberately placed over a physical video aperture.
        const uint vram = 0x06000000, ram = 0x02000000;
        arm9.tlb.MapTCM(0x10000, 0x0600000A, 0);
        if (arm9.tlb.TLB_Write(vram, 32, 0x12345678) != 0) return 420;
        if (arm9.tlb.TLB_Write(0x04000240, 32, 0x00000081) != 0) return 421;
        if (arm9.tlb.TLB_Read(vram, 32, out uint value) != 0 || value != 0x12345678 ||
            arm9.tlb.table[vram >> 12].region != TLB.DTCM ||
            arm9.tlb.fetchTable[vram >> 12].ramType != TLB.RAM_TYPE_VIDEO) return 422;
        if (arm9.tlb.TLB_Write(ram, 32, 0xAABBCCDD) != 0 ||
            arm9.tlb.DMA_Transfer(ram, vram, 4, 4, 4, 1) != 1 ||
            arm9.tlb.TLB_Read(vram, 32, out value) != 0 || value != 0x12345678) return 423;
        // Full table initialization is the reference for the incremental bank mapping.
        arm9.tlb.MapTCM(0, 0, 0);
        if (arm9.tlb.TLB_Read(vram, 32, out value) != 0 || value != 0xAABBCCDD) return 424;
        uint[] settings = [0x82828181, 0x84048280, 0x00008383, 0x81818181, 0];
        foreach (uint banks in settings)
        {
            if (arm9.tlb.TLB_Write(0x04000240, 32, banks) != 0) return 425;
            TLB.MapEntry[] before = arm9.tlb.table.AsSpan(0x6000, 0x1000).ToArray();
            TLB.MapEntry[] before7 = arm7.tlb.table.AsSpan(0x6000, 0x1000).ToArray();
            arm9.tlb.ResetMappings(); arm7.tlb.ResetMappings();
            for (int i = 0; i < 0x1000; i++)
            {
                TLB.MapEntry expected = arm9.tlb.table[0x6000 + i], actual = before[i];
                if (actual.ramType != expected.ramType || actual.region != expected.region || actual.vBase != expected.vBase || actual.mem8 != expected.mem8) return 426;
                expected = arm7.tlb.table[0x6000 + i]; actual = before7[i];
                if (actual.ramType != expected.ramType || actual.region != expected.region || actual.vBase != expected.vBase || actual.mem8 != expected.mem8) return 427;
            }
        }
        // WRAM mode 3 disconnects only the physical bus; an overlapping DTCM survives.
        arm9.tlb.MapTCM(0x10000, 0x0300000A, 0);
        if (arm9.tlb.TLB_Write(0x03000000, 32, 0x11223344) != 0 ||
            arm9.tlb.TLB_Write(0x04000247, 8, 3) != 0 ||
            arm9.tlb.TLB_Read(0x03000000, 32, out value) != 0 || value != 0x11223344 ||
            arm9.tlb.DMA_Transfer(0x03000000, ram, 4, 4, 4, 1) != 1 ||
            arm9.tlb.TLB_Read(ram, 32, out value) != 0 || value != 0) return 428;
        arm9.tlb.MapTCM(0, 0, 0);
        if (arm9.tlb.TLB_Read(0x03000000, 32, out _) != -2 || arm9.tlb.TLB_Write(0x04000247, 8, 0) != 0) return 429;
        // Never-executed RAM writes do not dirty the decoded cache. The same
        // page must immediately participate in invalidation once it is fetched.
        const uint code = 0x023F0000;
        int page = 0x3F0000 >> 12, index = 0x3F0000 >> 1;
        if (arm9.DecodedPages[TLB.MAIN_RAM][page] || arm7.DecodedPages[TLB.MAIN_RAM][page]) return 430;
        if (arm9.tlb.TLB_Write(code, 32, 0xE3A00007) != 0) return 431;
        arm9.Position = arm7.Position = code;
        *arm9.CPSR &= ~ARM9Processor.T; *arm7.CPSR &= ~ARM7Processor.T;
        if (arm9.RunX(1) != 1 || arm7.RunX(1) != 1 ||
            !arm9.DecodedPages[TLB.MAIN_RAM][page] || !arm7.DecodedPages[TLB.MAIN_RAM][page] ||
            arm9.GPr[0].u32 != 7 || arm7.GPr[0].u32 != 7) return 432;
        if (arm9.tlb.TLB_Write(code, 32, 0xE3A00008) != 0 ||
            ARM9Processor.ARM9_RAM_Cache[index].Width != 0 || ARM7Processor.ARM7_RAM_Cache[index].Width != 0) return 433;
        arm9.Position = arm7.Position = code;
        if (arm9.RunX(1) != 1 || arm7.RunX(1) != 1 || arm9.GPr[0].u32 != 8 || arm7.GPr[0].u32 != 8) return 434;
        return 0;
    }

    private static int GeometryCoordinateTests(Geometry gx)
    {
        gx.Reset();
        // Non-identity affine modelview: scale then translate. Each vertex is
        // checked against the actual serialized Vulkan input, not RAM_COUNT alone.
        uint[] model = [2048, 0, 0, 0, 2048, 0, 0, 0, 4096, 1024, unchecked((uint)-1024), 0];
        if (gx.WriteCommand(0x440, 1) != 0) return 360;
        foreach (uint value in model) if (gx.WriteCommand(0x45C, value) != 0) return 360;
        if (gx.WriteCommand(0x44C, 7) != 0 || gx.WriteCommand(0x454, 0) != 0 ||
            gx.WriteCommand(0x450, 7) != 0 || gx.WriteCommand(0x440, 3) != 0) return 360;
        // Texture matrix scale 256. Mode 3 generates signed 12.4 UV from the
        // untransformed vertex. A -0.5 input produces -128 raw coordinate units.
        uint[] tex = [0x100000, 0, 0, 0, 0x100000, 0, 0, 0, 4096, 0, 0, 0];
        foreach (uint value in tex) if (gx.WriteCommand(0x45C, value) != 0) return 361;
        if (gx.WriteCommand(0x580, 0xBFFF0000) != 0 || gx.WriteCommand(0x4A4, 0x001F00C0) != 0 ||
            gx.WriteCommand(0x4A8, 0xC0000000) != 0 || gx.WriteCommand(0x488, 0x00200040) != 0 ||
            gx.WriteCommand(0x500, 0) != 0 || gx.WriteCommand(0x400, 0x41242523) != 0 ||
            gx.WriteCommand(0x400, 0xF800F800) != 0 || gx.WriteCommand(0x400, 0) != 0 ||
            gx.WriteCommand(0x400, 0xF8000800) != 0 || gx.WriteCommand(0x400, 0x00008000) != 0 ||
            gx.WriteCommand(0x540, 0) != 0 || gx.Advance(2048, false) != 0 || gx.Advance(512, true) != 0) return 362;
        uint[] records = new uint[Geometry.RenderWords];
        fixed (uint* data = records) gx.CopyRenderList(data);
        const int record = 4 + Geometry.TileCount * Geometry.TileWords;
        if (records[0] != 1 || records[record] != 3) return 363;
        float[] xyuv = [128, 144, -4, -6, 192, 144, 12, -6, 160, 96, 4, 10];
        for (int i = 0; i < 3; i++)
        {
            int v = record + 4 + i * 8;
            if (BitConverter.UInt32BitsToSingle(records[v]) != xyuv[i * 4] ||
                BitConverter.UInt32BitsToSingle(records[v + 1]) != xyuv[i * 4 + 1] ||
                BitConverter.UInt32BitsToSingle(records[v + 4]) != xyuv[i * 4 + 2] ||
                BitConverter.UInt32BitsToSingle(records[v + 5]) != xyuv[i * 4 + 3]) return 364;
        }
        // A vertex exactly on the left clip plane must not be duplicated when
        // the following vertex lies outside. END is a hardware no-op.
        gx.Reset();
        if (gx.WriteCommand(0x580, 0xBFFF0000) != 0 || gx.WriteCommand(0x4A4, 0x001F00C0) != 0 ||
            gx.WriteCommand(0x500, 0) != 0 || gx.WriteCommand(0x48C, 0x0000F000) != 0 || gx.WriteCommand(0x48C, 0) != 0 ||
            gx.WriteCommand(0x504, 0) != 0 || gx.WriteCommand(0x494, 0xF800E800) != 0 ||
            gx.WriteCommand(0x494, 0x08000800) != 0 || gx.WriteCommand(0x540, 0) != 0 ||
            gx.Advance(1024, false) != 0 || gx.Advance(512, true) != 0) return 365;
        fixed (uint* data = records) gx.CopyRenderList(data);
        if (records[0] != 1 || records[record] != 3) return 366;
        int left = 0;
        for (int i = 0; i < 3; i++)
        {
            int v = record + 4 + i * 8;
            float x = BitConverter.UInt32BitsToSingle(records[v]), y = BitConverter.UInt32BitsToSingle(records[v + 1]);
            if (x == 0) { if (y != 96 && y != 120) return 367; left++; }
        }
        if (left != 2) return 368;
        gx.Reset();
        return 0;
    }

    private static int DMAOwnershipTests(ARM9Processor arm9, ARM7Processor arm7, Geometry gx)
    {
        arm9.Reset(); arm7.Reset(); gx.Reset();
        const uint code = 0x02010000, source = 0x02011000, dest = 0x02012000;
        // STR r2,[r1] enables immediate DMA. STR r4,[r3] would corrupt the
        // source of its last word if allowed to retire before DMA completes.
        if (arm9.tlb.TLB_Write(code, 32, 0xE5812000) != 0 ||
            arm9.tlb.TLB_Write(code + 4, 32, 0xE5834000) != 0) return 369;
        for (int cpu = 0; cpu < 2; cpu++)
        {
            TLB tlb = cpu == 0 ? arm9.tlb : arm7.tlb;
            DMAC dma = cpu == 0 ? arm9.dmac : arm7.dmac;
            if (tlb.TLB_Write(source, 32, 0x12345678) != 0 ||
                tlb.TLB_Write(source + 4, 32, 0x89ABCDEF) != 0 ||
                tlb.TLB_Write(dest, 32, 0) != 0 || tlb.TLB_Write(dest + 4, 32, 0) != 0 ||
                tlb.TLB_Write(0x040000B0, 32, source) != 0 || tlb.TLB_Write(0x040000B4, 32, dest) != 0) return 370;
            if (cpu == 0)
            {
                arm9.Position = code; arm9.GPr[1].u32 = 0x040000B8; arm9.GPr[2].u32 = 0x84000002;
                arm9.GPr[3].u32 = source + 4; arm9.GPr[4].u32 = 0;
            }
            else
            {
                arm7.Position = code; arm7.GPr[1].u32 = 0x040000B8; arm7.GPr[2].u32 = 0x84000002;
                arm7.GPr[3].u32 = source + 4; arm7.GPr[4].u32 = 0;
            }
            if ((cpu == 0 ? arm9.RunX(128) : arm7.RunX(64)) != (cpu == 0 ? 128 : 64) ||
                (cpu == 0 ? arm9.Position : arm7.Position) != code + 4 || !dma.CPUBlocked ||
                tlb.TLB_Read(source + 4, 32, out uint value) != 0 || value != 0x89ABCDEF) return 371;
            if (dma.Advance(1, false) != 0 || !dma.CPUBlocked ||
                (cpu == 0 ? arm9.RunX(128) : arm7.RunX(64)) != (cpu == 0 ? 128 : 64) ||
                (cpu == 0 ? arm9.Position : arm7.Position) != code + 4) return 372;
            if (dma.Advance(1, false) != 0 || dma.CPUBlocked ||
                (cpu == 0 ? arm9.RunX(1) : arm7.RunX(1)) != 1 ||
                tlb.TLB_Read(source + 4, 32, out value) != 0 || value != 0 ||
                tlb.TLB_Read(dest + 4, 32, out value) != 0 || value != 0x89ABCDEF) return 373;
            // An armed VBlank DMA must not block its CPU while waiting.
            if (tlb.TLB_Write(0x040000B8, 32, cpu == 0 ? 0x8C000001u : 0x94000001u) != 0 || dma.CPUBlocked) return 374;
            dma.Trigger(1);
            if (!dma.CPUBlocked || dma.Advance(1, false) != 0 || dma.CPUBlocked) return 375;
        }
        return 0;
    }

    private static int ARMInstructionTests(ARM9Processor arm9, ARM7Processor arm7)
    {
        arm9.Reset();
        arm7.Reset();
        const uint code = 0x02010000, data = 0x02011000;
        const uint status = 0x600000D3, q = ARM9Processor.Q;
        *arm9.CPSR = status;
        *arm7.CPSR = status;
        bool Run9(uint opcode)
        {
            if (arm9.tlb.TLB_Write(code, 32, opcode) != 0) return false;
            arm9.Position = code;
            if (arm9.RunX(1) == 1) return true;
            Console.Error.WriteLine(arm9.LastError);
            return false;
        }
        // The exact failing instruction, including LR as the destination.
        arm9.GPr[2].u32 = 0x0003FFFE; // top +3, bottom -2
        arm9.GPr[3].u32 = 0x0005FFFC; // top +5, bottom -4
        if (!Run9(0xE16E0382) || arm9.GPr[14].s32 != 8 || *arm9.CPSR != status) return 285;
        int cached = arm9.CacheCounter, recached = arm9.RecacheCounter;
        arm9.GPr[2].u32 = 7;
        arm9.Position = code;
        if (arm9.RunX(1) != 1 || arm9.GPr[14].s32 != -28 || arm9.CacheCounter != cached || arm9.RecacheCounter != recached) return 286;
        arm9.GPr[2].u32 = 0x0003FFFE;
        int[] products = [8, -12, -10, 15];
        for (int xy = 0; xy < 4; xy++)
        {
            uint selector = (uint)xy << 5;
            *arm9.CPSR = status | q;
            if (!Run9(0xE1600382 | selector) || arm9.GPr[0].s32 != products[xy] || *arm9.CPSR != (status | q)) return 287;
            arm9.GPr[1].s32 = 100;
            *arm9.CPSR = status;
            if (!Run9(0xE1001382 | selector) || arm9.GPr[0].s32 != 100 + products[xy] || *arm9.CPSR != status) return 288;
            arm9.GPr[0].u32 = 0;
            arm9.GPr[1].u32 = 1;
            if (!Run9(0xE1410382 | selector) || (((ulong)arm9.GPr[1].u32 << 32) | arm9.GPr[0].u32) != (ulong)((1L << 32) + products[xy]) || *arm9.CPSR != status) return 289;
        }
        // Signed 64-bit accumulation across the low/high word boundary.
        arm9.GPr[0].u32 = uint.MaxValue;
        arm9.GPr[1].u32 = uint.MaxValue;
        if (!Run9(0xE1410382) || arm9.GPr[0].u32 != 7 || arm9.GPr[1].u32 != 0 || *arm9.CPSR != status) return 290;
        arm9.GPr[1].s32 = int.MaxValue;
        if (!Run9(0xE1001382) || arm9.GPr[0].u32 != 0x80000007 || *arm9.CPSR != (status | q)) return 291;
        arm9.GPr[2].s32 = -65537;
        *arm9.CPSR = status;
        if (!Run9(0xE12003A2) || arm9.GPr[0].s32 != 4 || *arm9.CPSR != status) return 292;
        if (!Run9(0xE12003E2) || arm9.GPr[0].s32 != -6 || *arm9.CPSR != status) return 293;
        arm9.GPr[1].s32 = 20;
        if (!Run9(0xE1201382) || arm9.GPr[0].s32 != 24 || *arm9.CPSR != status) return 294;
        if (!Run9(0xE12013C2) || arm9.GPr[0].s32 != 14 || *arm9.CPSR != status) return 295;
        arm9.GPr[2].u32 = 0x40000000;
        arm9.GPr[3].u32 = 2;
        arm9.GPr[1].s32 = int.MaxValue;
        if (!Run9(0xE1201382) || arm9.GPr[0].u32 != 0x80007FFF || *arm9.CPSR != (status | q)) return 296;
        // Ordinary SMLAL must still multiply full signed words.
        arm9.GPr[2].s32 = -65536;
        arm9.GPr[3].s32 = 65536;
        arm9.GPr[0].u32 = 1;
        arm9.GPr[1].u32 = 0;
        *arm9.CPSR = status;
        if (!Run9(0xE0E10392) || arm9.GPr[0].u32 != 1 || arm9.GPr[1].u32 != uint.MaxValue || *arm9.CPSR != status) return 297;
        // Saturating operations preserve NZCV and set the sticky Q flag.
        arm9.GPr[2].s32 = int.MaxValue;
        arm9.GPr[3].s32 = 1;
        if (!Run9(0xE1030052) || arm9.GPr[0].s32 != int.MaxValue || *arm9.CPSR != (status | q)) return 298;
        arm9.GPr[2].s32 = int.MinValue;
        *arm9.CPSR = status;
        if (!Run9(0xE1230052) || arm9.GPr[0].s32 != int.MinValue || *arm9.CPSR != (status | q)) return 299;
        arm9.GPr[2].s32 = -10;
        arm9.GPr[3].s32 = 0x40000000;
        *arm9.CPSR = status;
        if (!Run9(0xE1430052) || arm9.GPr[0].s32 != int.MaxValue - 10 || *arm9.CPSR != (status | q)) return 300;
        arm9.GPr[2].s32 = 10;
        *arm9.CPSR = status;
        if (!Run9(0xE1630052) || arm9.GPr[0].s32 != 10 - int.MaxValue || *arm9.CPSR != (status | q)) return 301;
        arm9.GPr[2].s32 = 10;
        arm9.GPr[3].s32 = 2;
        if (!Run9(0xE1030052) || arm9.GPr[0].s32 != 12 || *arm9.CPSR != (status | q)) return 302;
        *arm9.CPSR = status;
        // A false condition must skip the instruction without changing the destination.
        arm9.GPr[0].u32 = 0xDEADBEEF;
        if (!Run9(0x11600382) || arm9.GPr[0].u32 != 0xDEADBEEF || *arm9.CPSR != status) return 303;
        // Doubleword transfers: immediate pre-index, register post-index, and writeback.
        arm9.GPr[4].u32 = data;
        arm9.GPr[0].u32 = 0x11223344;
        arm9.GPr[1].u32 = 0x55667788;
        if (!Run9(0xE1C400F8) || arm9.GPr[4].u32 != data ||
            arm9.tlb.TLB_Read(data + 8, 32, out uint lo) != 0 || lo != 0x11223344 ||
            arm9.tlb.TLB_Read(data + 12, 32, out uint hi) != 0 || hi != 0x55667788) return 304;
        if (!Run9(0xE1E420D8) || arm9.GPr[2].u32 != lo || arm9.GPr[3].u32 != hi || arm9.GPr[4].u32 != data + 8) return 305;
        arm9.GPr[5].u32 = 8;
        if (!Run9(0xE00460D5) || arm9.GPr[6].u32 != lo || arm9.GPr[7].u32 != hi || arm9.GPr[4].u32 != data) return 306;
        arm9.GPr[4].u32 = data + 0x80;
        if (!Run9(0xE16400F8) || arm9.GPr[4].u32 != data + 0x78 ||
            arm9.tlb.TLB_Read(data + 0x78, 32, out lo) != 0 || lo != 0x11223344) return 307;
        if (!Run9(0xE1200070) || arm9.Position != arm9.VectorBase + 0xC ||
            arm9.GPr[14].u32 != code + 4 || *arm9.CPSR != ((status & ~31u) | 0x17)) return 308;
        *arm9.CPSR |= ARM9Processor.T;
        if (arm9.tlb.TLB_Write(code, 16, 0xBE00) != 0) return 309;
        arm9.Position = code;
        if (arm9.RunX(1) != 1 || arm9.Position != arm9.VectorBase + 0xC ||
            arm9.GPr[14].u32 != code + 4 || (*arm9.CPSR & 0x3F) != 0x17) return 310;
        // A coprocessor absent from the hardware triggers the actual guest exception.
        if (!Run9(0xEE100010) || arm9.Position != arm9.VectorBase + 4 ||
            arm9.GPr[14].u32 != code + 4 || (*arm9.CPSR & 0x3F) != 0x1B) return 311;
        if (arm7.tlb.TLB_Write(code, 32, 0xEE100F10) != 0) return 312;
        arm7.Position = code;
        if (arm7.RunX(1) != 1 || arm7.Position != 4 || arm7.GPr[14].u32 != code + 4 || (*arm7.CPSR & 0x3F) != 0x1B) return 313;
        return 0;
    }

    private static bool AuxTransaction(TLB bus, Cartridge cartridge, byte[] bytes, out uint result)
    {
        result = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bus.TLB_Write(0x040001A0, 16, i + 1 == bytes.Length ? 0xA000u : 0xA040u) != 0 ||
                bus.TLB_Write(0x040001A2, 16, bytes[i]) != 0 || (cartridge.AuxControl & 0x80) == 0) return false;
            cartridge.Advance(64);
            if ((cartridge.AuxControl & 0x80) != 0 || bus.TLB_Read(0x040001A2, 16, out result) != 0) return false;
        }
        return true;
    }

    private static int Boot(string[] args, ARM9Processor arm9, ARM7Processor arm7, HWController hw)
    {
        if (args.Length != 4 && args.Length != 5)
        {
            Console.Error.WriteLine("Usage: NDS bios9.bin bios7.bin firmware.bin game.nds [fast]");
            return 2;
        }
        byte[] bios9 = File.ReadAllBytes(args[0]);
        byte[] bios7 = File.ReadAllBytes(args[1]);
        byte[] firmware = File.ReadAllBytes(args[2]);
        byte[] rom = File.ReadAllBytes(args[3]);
        if (bios9.Length != RAM.SIZE_ARM9_BIOS || bios7.Length != RAM.SIZE_ARM7_BIOS ||
            (firmware.Length != 0x40000 && firmware.Length != 0x80000) || rom.Length < 0x200)
        {
            Console.Error.WriteLine("Invalid NDS BIOS, firmware or cartridge size.");
            return 2;
        }
        bios9.CopyTo(new Span<byte>(RAM.ARM9_BIOS, RAM.SIZE_ARM9_BIOS));
        bios7.CopyTo(new Span<byte>(RAM.ARM7_BIOS, RAM.SIZE_ARM7_BIOS));
        hw.firmware.Data = firmware;
        using (MemoryStream stream = new(rom)) if (hw.cartridge.LoadROM(stream) < 0) return 2;
        string backupPath = Path.Combine(Path.GetTempPath(), "PX86-NDS-Boot-" + Guid.NewGuid().ToString("N") + ".bin");
        if (hw.cartridge.LoadBackup(backupPath, Backup.Automatic) < 0)
        {
            Console.Error.WriteLine(hw.cartridge.backup.Error);
            return 2;
        }
        {
            byte* r9 = RAM.ARM9_HW_REGS, r7 = RAM.ARM7_HW_REGS;
            *(ushort*)(r9 + 0x130) = *(ushort*)(r7 + 0x130) = 0x03FF;
            *(ushort*)(r7 + 0x136) = 0x007F;
        }
        arm9.Reset();
        arm7.Reset();
        hw.Reset();
        if (args.Length == 5)
        {
            if (args[4] != "fast") return 2;
            if (hw.BootCartridge() != 0) { Console.Error.WriteLine(hw.LastError); return 1; }
        }
        uint previousPC = uint.MaxValue;
        int unchangedFrames = 0;
        while (hw.ppu.Frames < 300)
        {
            long result = arm9.RunX(128);
            if (result < 0)
            {
                Console.Error.WriteLine(arm9.LastError);
                return 1;
            }
            result = arm7.RunX(64);
            if (result < 0)
            {
                Console.Error.WriteLine(arm7.LastError);
                return 1;
            }
            ulong frame = hw.ppu.Frames;
            if (hw.SystemAdvance(64) < 0)
            {
                Console.Error.WriteLine(hw.LastError);
                return 1;
            }
            if (frame == hw.ppu.Frames) continue;
            // Detect a persistent Thumb branch-to-self without depending on a firmware version.
            uint pc = arm7.Position;
            bool selfBranch = (*arm7.CPSR & ARM7Processor.T) != 0 && arm7.runState->Opcode == 0xE7FE;
            unchangedFrames = selfBranch && pc == previousPC ? unchangedFrames + 1 : 0;
            previousPC = pc;
            if (unchangedFrames >= 4) break;
        }
        Console.WriteLine($"ARM9={arm9.Position:X8} ARM7={arm7.Position:X8} VBlanks={hw.ppu.Frames}");
        for (int register = 0; register < 16; register++)
            Console.WriteLine($"ARM7 R{register}={arm7.GPr[register].u32:X8}");
        Console.WriteLine($"CPSR={*arm7.CPSR:X8} SPI={hw.spi.Control:X4}/{hw.spi.Data:X2}");
        uint descriptor = arm7.GPr[4].u32;
        // Inspect only mapped RAM, with no MMIO side effects.
        if ((descriptor & 3) == 0 && descriptor <= uint.MaxValue - 16)
        {
            for (uint offset = 0; offset <= 16; offset += 4)
            {
                uint address = descriptor + offset;
                if (arm7.tlb.table[address >> 12].ramType != TLB.RAM_TYPE_CACHED) break;
                if (arm7.tlb.TLB_Read(address, 32, out uint value) < 0) break;
                Console.WriteLine($"RAM[{address:X8}]={value:X8}");
            }
        }
        Console.WriteLine($"DISPCNT A={*(uint*)RAM.ARM9_HW_REGS:X8} B={*(uint*)(RAM.ARM9_HW_REGS + 0x1000):X8}");
        // This test observes firmware execution only, not Vulkan presentation or game compatibility.
        return unchangedFrames >= 4 ? 1 : 0;
    }
}
