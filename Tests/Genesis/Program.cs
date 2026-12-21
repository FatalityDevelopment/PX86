using PX86.SEGAGenesisEmulator.Memory;
using PX86.SEGAGenesisEmulator.HWController;
using M68000Processor = PX86.SEGAGenesisEmulator.M68000.M68000;
using Z80Processor = PX86.SEGAGenesisEmulator.Z80.Z80;

internal static unsafe class Program
{
    private static int Main()
    {
        string directory = Path.Combine(Path.GetTempPath(), "PX86-Genesis-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            int result = Run(directory);
            if (result != 0)
                Console.Error.WriteLine("Genesis hardware test failed: " + result);
            else
                Console.WriteLine("Genesis hardware tests passed.");
            return result;
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static int Run(string directory)
    {
        PX86.UnifiedMemory.Require(MemoryLayout.TOTAL);
        PX86.UnifiedMemory.Allocate();
        using M68000Processor m68000 = new();
        using Z80Processor z80 = new();
        m68000.Init();
        z80.Init();
        using HWController hw = new(m68000, z80);

        byte[] rom = new byte[0x400];
        rom[1] = 0xFF;
        rom[2] = 0xFF;
        rom[3] = 0xFC;
        rom[6] = 2;
        "SEGA GENESIS"u8.CopyTo(rom.AsSpan(0x100));
        rom[0x1B0] = (byte)'R';
        rom[0x1B1] = (byte)'A';
        rom[0x1B2] = 0xF8;
        rom[0x1B3] = 0x20;
        rom[0x1B5] = 0x20;
        rom[0x1B7] = 1;
        rom[0x1B9] = 0x20;
        rom[0x1BA] = 0x3F;
        rom[0x1BB] = 0xFF;
        using MemoryStream stream = new(rom, false);
        if (hw.LoadROM(stream, directory) != 0 || hw.Reset() != 0)
            return 1;
        if (m68000.GPr[M68000Processor.A7].u32 != 0x00FFFFFC ||
            m68000.GPr[M68000Processor.PC].u32 != 0x200 || *m68000.SR != 0x2700)
            return 2;
        if (hw.cartridge.SRAMSize != 0x2000 || hw.cartridge.SRAMStride != 2)
            return 3;

        TLB main = m68000.tlb;
        TLB sound = z80.tlb;
        if (main.TLB_Write(0xE01234, 32, 0x12345678) != 0 ||
            main.TLB_Read(0xFF1234, 32, out uint value) != 0 || value != 0x12345678)
            return 4;
        if (RAM.MainRAM[0x1234] != 0x12 || RAM.MainRAM[0x1235] != 0x34 ||
            RAM.MainRAM[0x1236] != 0x56 || RAM.MainRAM[0x1237] != 0x78)
            return 5;
        if (main.TLB_Write(0xE0FFFE, 32, 0xAABBCCDD) != 0 ||
            main.TLB_Read(0xFFFFFE, 16, out value) != 0 || value != 0xAABB ||
            main.TLB_Read(0xE00000, 16, out value) != 0 || value != 0xCCDD)
            return 6;

        if (main.TLB_Write(0xA00010, 8, 0x76) != 0 ||
            sound.TLB_Read(0x2010, 8, out value) != 0 || value != 0x76)
            return 7;
        if (main.TLB_Write(0xA11100, 16, 0) != 0 || hw.cpuio.BusRequest)
            return 8;
        if (main.TLB_Read(0xA11100, 16, out value) != 0 || value != 0x100 ||
            main.TLB_Read(0xA00010, 8, out _) != -2)
            return 9;
        const uint bank = 0xFF0000;
        for (int bit = 15; bit <= 23; bit++)
        {
            if (sound.TLB_Write(0x6000, 8, (bank >> bit) & 1) != 0)
                return 10;
        }
        if (hw.cpuio.Z80Bank != bank || sound.TLB_Read(0x9234, 8, out value) != 0 || value != 0x12)
            return 11;

        hw.controller.SetButtons(0, Controller.Up | Controller.A | Controller.C);
        if (main.TLB_Write(0xA10009, 8, 0x40) != 0 ||
            main.TLB_Write(0xA10003, 8, 0x40) != 0 ||
            main.TLB_Read(0xA10003, 8, out value) != 0 || (value & 0x7F) != 0x5E)
            return 12;
        if (main.TLB_Write(0xA10003, 8, 0) != 0 ||
            main.TLB_Read(0xA10003, 8, out value) != 0 || (value & 0x7F) != 0x22)
            return 13;

        if (main.TLB_Write(0xC00004, 16, 0x8F02) != 0 ||
            main.TLB_Write(0xC00004, 32, 0x40000000) != 0 ||
            main.TLB_Write(0xC00000, 16, 0x1234) != 0 ||
            main.TLB_Write(0xC00000, 16, 0x5678) != 0 ||
            RAM.VRAM[0] != 0x12 || RAM.VRAM[3] != 0x78)
            return 14;
        if (main.TLB_Write(0xC00004, 32, 0) != 0 ||
            main.TLB_Read(0xC00000, 16, out value) != 0 || value != 0x1234 ||
            main.TLB_Read(0xC00000, 16, out value) != 0 || value != 0x5678)
            return 15;
        if (main.TLB_Write(0xC00004, 32, 0xC0000000) != 0 ||
            main.TLB_Write(0xC00000, 16, 0xFFFF) != 0 || RAM.CRAM[0] != 0x0E || RAM.CRAM[1] != 0xEE)
            return 16;

        if (main.TLB_Write(0x200001, 8, 0x42) != 0 ||
            main.TLB_Read(0x200001, 8, out value) != 0 || value != 0x42 ||
            main.TLB_Read(0x200000, 8, out value) != 0 || value != 0xFF)
            return 17;
        if (main.TLB_Write(0xA130F1, 8, 3) != 0 ||
            main.TLB_Write(0x200001, 8, 0x77) != 0 ||
            main.TLB_Read(0x200001, 8, out value) != 0 || value != 0x42)
            return 18;
        if (hw.cartridge.Flush() != 0)
            return 19;
        string savePath = Path.Combine(directory, hw.cartridge.Hash + "_sram_8192b.bin");
        if (!File.Exists(savePath) || new FileInfo(savePath).Length != 8192 || File.ReadAllBytes(savePath)[0] != 0x42)
            return 20;

        using MemoryStream state = new();
        using BinaryWriter writer = new(state, System.Text.Encoding.UTF8, true);
        hw.WriteState(writer);
        writer.Flush();
        if (main.TLB_Write(0xA130F1, 8, 1) != 0 || main.TLB_Write(0x200001, 8, 0x55) != 0 ||
            main.TLB_Write(0xFF1234, 32, 0) != 0)
            return 21;
        m68000.GPr[M68000Processor.PC].u32 = 0;
        state.Position = 0;
        using BinaryReader reader = new(state, System.Text.Encoding.UTF8, true);
        hw.ReadState(reader);
        if (m68000.GPr[M68000Processor.PC].u32 != 0x200 ||
            main.TLB_Read(0xFF1234, 32, out value) != 0 || value != 0x12345678 ||
            main.TLB_Read(0x200001, 8, out value) != 0 || value != 0x42 || hw.cartridge.SRAMControl != 3)
            return 22;
        if (sound.TLB_Write(0x4000, 8, 0x22) != 0 ||
            main.TLB_Write(0xC00004, 16, 0x8110) != 0 ||
            main.TLB_Write(0xC00004, 32, 0x40000080) != 0 || !hw.vdp.BusBlocked)
            return 23;
        if (main.TLB_Write(0xC80104, 16, 0x8F04) != 0 ||
            hw.vdp.Registers[15] != 4 ||
            main.TLB_Read(0xD8FF04, 16, out _) != 0 ||
            main.TLB_Write(0xC10004, 16, 0x8F02) != -2 ||
            main.TLB_Write(0xC00024, 16, 0x8F02) != -2 ||
            hw.vdp.Registers[15] != 4)
            return 24;
        if (main.TLB_Write(0xE00FFE, 32, 0x1234ABCD) != 0 ||
            main.TLB_Read(0xFF0FFE, 32, out value) != 0 || value != 0x1234ABCD)
            return 25;
        if (main.TLB_Write(0xFFFFFE, 32, 0x789A1234) != 0 ||
            main.TLB_Read(0xFFFFFE, 32, out value) != 0 || value != 0x789A00FF ||
            main.TLB_Read(0, 32, out value) != 0 || value != 0x00FFFFFC)
            return 26;
        if (main.TLB_Write(0xA130F1, 8, 1) != 0 ||
            main.TLB_Write(0x1FFFFE, 32, 0x12345678) != 0 ||
            main.TLB_Read(0x1FFFFE, 32, out value) != 0 || value != 0xFFFFFF78)
            return 27;
        // Run a RAM program through the M68000 interpreter and verify write invalidation.
        if (hw.Reset() != 0)
            return 28;
        if (main.TLB_Write(0xFF0000, 16, 0x7005) != 0 ||
            main.TLB_Write(0xFF0002, 16, 0x5280) != 0 ||
            main.TLB_Write(0xFF0004, 16, 0x23C0) != 0 ||
            main.TLB_Write(0xFF0006, 32, 0x00FF1234) != 0 ||
            main.TLB_Write(0xFF000A, 32, 0x4E722700) != 0)
            return 29;
        m68000.Position = 0xFF0000;
        if (m68000.RunX(128) < 0 || !m68000.Stopped ||
            m68000.GPr[M68000Processor.D0].u32 != 6 ||
            main.TLB_Read(0xFF1234, 32, out value) != 0 || value != 6)
            return 30;
        if (main.TLB_Write(0xE00000, 16, 0x7009) != 0)
            return 31;
        m68000.Position = 0xFF0000;
        m68000.Stopped = false;
        if (m68000.RunX(128) < 0 || m68000.GPr[M68000Processor.D0].u32 != 10)
            return 32;

        // Execute actual Z80 opcodes and change a cached instruction through its RAM mirror.
        byte[] soundCode = [0x3E, 5, 0x3C, 0x32, 0, 1, 0x76];
        for (int i = 0; i < soundCode.Length; i++)
            if (main.TLB_Write(0xA00000u + (uint)i, 8, soundCode[i]) != 0)
                return 33;
        if (main.TLB_Write(0xA11200, 16, 0x100) != 0 || main.TLB_Write(0xA11100, 16, 0) != 0 ||
            hw.SystemAdvance(896) < 0)
            return 34;
        if (z80.RunX(128) < 0 || !z80.Halted || sound.TLB_Read(0x100, 8, out value) != 0 || value != 6)
            return 35;
        if (sound.TLB_Write(0x2001, 8, 9) != 0)
            return 36;
        z80.Position = 0;
        z80.Halted = false;
        if (z80.RunX(128) < 0 || sound.TLB_Read(0x100, 8, out value) != 0 || value != 10)
            return 37;
        // Request the Z80 bus and copy a byte in the same 68000 slice.
        // 33FC 0100 00A1 1100: MOVE.W #$0100,$A11100.L
        // 12D8: MOVE.B (A0)+,(A1)+
        if (hw.Reset() != 0 ||
            main.TLB_Write(0xA11200, 16, 0x0100) != 0 ||
            main.TLB_Write(0xA11100, 16, 0) != 0 || hw.cpuio.BusGranted ||
            main.TLB_Write(0xFF0000, 16, 0x33FC) != 0 ||
            main.TLB_Write(0xFF0002, 16, 0x0100) != 0 ||
            main.TLB_Write(0xFF0004, 32, 0x00A11100) != 0 ||
            main.TLB_Write(0xFF0008, 16, 0x12D8) != 0 ||
            main.TLB_Write(0xFF0200, 8, 0x5A) != 0)
            return 39;
        m68000.GPr[M68000Processor.A0].u32 = 0xFF0200;
        m68000.GPr[M68000Processor.A1].u32 = 0xA00010;
        m68000.Position = 0xFF0000;
        // MOVE.W #,abs.L (20 clocks) followed by MOVE.B (An)+,(An)+ (12 clocks).
        if (m68000.RunX(32) != 32 || !hw.cpuio.BusGranted ||
            RAM.Z80_RAM[0x10] != 0x5A ||
            m68000.GPr[M68000Processor.A0].u32 != 0xFF0201 ||
            m68000.GPr[M68000Processor.A1].u32 != 0xA00011)
            return 40;
        // The upper half of the 68000 aperture mirrors local Z80 addresses.
        if (main.TLB_Write(0xA08010, 8, 0xB6) != 0 ||
            sound.TLB_Read(0x0010, 8, out value) != 0 || value != 0xB6 ||
            main.TLB_Read(0xA0A010, 8, out value) != 0 || value != 0xB6)
            return 41;
        // Mirrored YM2612 register addresses must reach the same chip.
        if (main.TLB_Write(0xA05FFC, 8, 0x22) != 0 ||
            main.TLB_Write(0xA05FFD, 8, 0) != 0 ||
            sound.TLB_Read(0x4000, 8, out value) != 0 || (value & 0x80) == 0)
            return 42;
        // Reset assertion and release can occur without a hardware slice in between.
        z80.Position = 0x1234;
        if (main.TLB_Write(0xA11200, 16, 0) != 0 ||
            main.TLB_Write(0xA11200, 16, 0x0100) != 0 ||
            z80.Position != 0 || hw.cpuio.ResetPending)
            return 43;

        // A short bus-release window must reach the Z80 even when the main CPU
        // executes a repeating handshake whose instruction count divides 120.
        if (hw.Reset() != 0 || main.TLB_Write(0xA11200, 16, 0x0100) != 0)
            return 44;
        ushort[] handshake =
        [
            0x33FC, 0x0100, 0x00A1, 0x1100, 0x4E71, 0x4E71,
            0x4E71, 0x0839, 0x0000, 0x00A1, 0x1100, 0x66F6,
            0x0839, 0x0007, 0x00A0, 0x0010, 0x6714, 0x33FC,
            0x0000, 0x00A1, 0x1100, 0x4E71, 0x4E71, 0x4E71,
            0x4E71, 0x4E71, 0x60CA, 0x4E72, 0x2700,
        ];
        for (int i = 0; i < handshake.Length; i++)
            if (main.TLB_Write(0xFF0000u + (uint)(i * 2), 16, handshake[i]) != 0)
                return 45;
        byte[] handshakeSound = [0x3E, 0, 0x32, 0x10, 0, 0x76];
        for (int i = 0; i < handshakeSound.Length; i++)
            if (main.TLB_Write(0xA00000u + (uint)i, 8, handshakeSound[i]) != 0)
                return 46;
        if (main.TLB_Write(0xA00010, 8, 0xFD) != 0)
            return 47;
        m68000.Position = 0xFF000A;
        for (int tick = 0; tick < 8 && !m68000.Stopped; tick++)
        {
            z80.synchronizedCount = 0;
            if (m68000.RunX(120) != 120 || z80.Synchronize(56) < 0 ||
                z80.synchronizedCount != 56)
                return 49;
            if (hw.SystemAdvance(120 * 7) < 0)
                return 50;
        }
        if (!m68000.Stopped || RAM.Z80_RAM[0x10] != 0 || z80.runState->Count < 2)
            return 51;

        // VDP status reads must report both transitions of horizontal blanking.
        foreach (byte mode in new byte[] { 0, 0x81 })
        {
            hw.vdp.Reset(false);
            if (hw.vdp.WriteControl((ushort)(0x8C00 | mode)) != 0 ||
                hw.vdp.WriteControl(0x8144) != 0 ||
                hw.vdp.ReadControl(out ushort status) != 0 || (status & 4) == 0 ||
                hw.vdp.Advance(120) != 0 ||
                hw.vdp.ReadControl(out status) != 0 || (status & 4) != 0 ||
                hw.vdp.Advance(3000) != 0 ||
                hw.vdp.ReadControl(out status) != 0 || (status & 4) == 0 ||
                hw.vdp.Advance(420) != 0 ||
                hw.vdp.ReadControl(out status) != 0 || (status & 4) != 0)
                return 52;
        }

        // FM channel 5 must retain its envelope and route exclusively to the selected speaker.
        hw.ym2612.Reset();
        foreach (int slot in new int[] { 0, 8, 4, 12 })
        {
            foreach (var (register, data) in new (int, byte)[]
            {
                (0x30, 1), (0x40, 0), (0x50, 31), (0x60, 7),
                (0x70, 11), (0x80, 0x1F)
            })
            {
                hw.ym2612.Write(2, (byte)(register + 1 + slot));
                hw.ym2612.Write(3, data);
            }
        }
        hw.ym2612.Write(2, 0xB1);
        hw.ym2612.Write(3, 4);
        hw.ym2612.Write(2, 0xB5);
        hw.ym2612.Write(3, 0x40);
        hw.ym2612.Write(2, 0xA5);
        hw.ym2612.Write(3, 0x2A);
        hw.ym2612.Write(2, 0xA1);
        hw.ym2612.Write(3, 0x80);
        hw.ym2612.Write(0, 0x28);
        hw.ym2612.Write(1, 0xF5);
        int peak = 0;
        for (int i = 0; i < 8000; i++)
        {
            hw.ym2612.Advance(1008);
            if (hw.ym2612.Left != 0 || Math.Abs(hw.ym2612.Right) > 3072)
                return 53;
            if (i >= 4000)
                peak = Math.Max(peak, Math.Abs(hw.ym2612.Right));
        }
        if (peak < 100)
            return 54;
        hw.ym2612.Write(2, 0xB5);
        hw.ym2612.Write(3, 0x80);
        peak = 0;
        for (int i = 0; i < 64; i++)
        {
            hw.ym2612.Advance(1008);
            if (hw.ym2612.Right != 0)
                return 55;
            peak = Math.Max(peak, Math.Abs(hw.ym2612.Left));
        }
        if (peak < 100)
            return 56;
        hw.ym2612.Write(0, 0x28);
        hw.ym2612.Write(1, 0x05);
        peak = 0;
        for (int i = 0; i < 32; i++)
        {
            hw.ym2612.Advance(1008);
            peak = Math.Max(peak, Math.Abs(hw.ym2612.Left));
        }
        if (peak < 100)
            return 57;
        hw.ym2612.Advance(1008 * 500);
        if (hw.ym2612.Left != 0 || hw.ym2612.Right != 0)
            return 58;

        // Banked execution must fetch current bytes through all RAM mirrors,
        // including instructions with operands wrapping into local RAM.
        if (hw.Reset() != 0 || main.TLB_Write(0xA11200, 16, 0x0100) != 0)
            return 59;
        for (int bit = 15; bit <= 23; bit++)
        {
            if (sound.TLB_Write(0x6000, 8, (0xFF0000u >> bit) & 1) != 0)
                return 60;
        }
        if (main.TLB_Write(0xFF0010, 16, 0x3E12) != 0 ||
            main.TLB_Write(0xFF0012, 8, 0x76) != 0 ||
            main.TLB_Write(0xA11100, 16, 0) != 0)
            return 61;
        z80.Position = 0x8010;
        if (z80.RunX(11) < 0 || z80.GPr[Z80Processor.AF].u8H != 0x12 || !z80.Halted)
            return 62;
        if (main.TLB_Write(0xE00011, 8, 0x34) != 0)
            return 63;
        z80.Position = 0x8010;
        z80.runState->ClocksRemaining = 0;
        z80.Halted = false;
        if (z80.RunX(11) < 0 || z80.GPr[Z80Processor.AF].u8H != 0x34 || !z80.Halted)
            return 64;
        if (main.TLB_Write(0xFF7FFF, 8, 0x3E) != 0 || sound.TLB_Write(0, 8, 0x56) != 0)
            return 65;
        z80.Position = 0xFFFF;
        z80.runState->ClocksRemaining = 0;
        z80.Halted = false;
        if (z80.RunX(7) < 0 || z80.GPr[Z80Processor.AF].u8H != 0x56 || z80.Position != 1)
            return 66;
        if (sound.TLB_Write(0x2000, 8, 0x78) != 0)
            return 67;
        z80.Position = 0xFFFF;
        z80.runState->ClocksRemaining = 0;
        if (z80.RunX(7) < 0 || z80.GPr[Z80Processor.AF].u8H != 0x78)
            return 68;

        // Each FM operator in channel 3 special mode uses its own frequency.
        hw.ym2612.Reset();
        foreach (var (register, high) in new (byte, byte)[] { (0xA9, 1), (0xAA, 2), (0xA8, 3), (0xA2, 4) })
        {
            hw.ym2612.Write(0, (byte)(register + 4));
            hw.ym2612.Write(1, high);
            hw.ym2612.Write(0, register);
            hw.ym2612.Write(1, 0);
        }
        hw.ym2612.Write(0, 0x27);
        hw.ym2612.Write(1, 0x40);
        hw.ym2612.Advance(1008);
        using (MemoryStream fmState = new())
        {
            using BinaryWriter fmWriter = new(fmState, System.Text.Encoding.UTF8, true);
            hw.ym2612.WriteState(fmWriter);
            fmWriter.Flush();
            using BinaryReader fmReader = new(fmState, System.Text.Encoding.UTF8, true);
            for (int slot = 0; slot < 4; slot++)
            {
                fmState.Position = 514 + (8 + slot) * 14;
                if (fmReader.ReadUInt32() != (uint)((slot + 1) * 0x100 << 10))
                    return 69;
            }
        }

        foreach (var (region, pal, overseas) in new (string, bool, bool)[]
        {
            ("J", false, false), ("U", false, true), ("E", true, true),
            ("JUE", false, true), ("JE", false, false), ("EUROPE", true, true),
            ("JAPAN", false, false), ("USA", false, true),
            ("1", false, false), ("2", true, false), ("4", false, true),
            ("8", true, true), ("C", false, true), ("F", false, true)
        })
        {
            rom.AsSpan(0x1F0, 16).Fill(0x20);
            System.Text.Encoding.ASCII.GetBytes(region).CopyTo(rom, 0x1F0);
            stream.Position = 0;
            if (hw.LoadROM(stream, directory) != 0 || hw.Reset() != 0 ||
                hw.cartridge.PAL != pal || hw.cartridge.Overseas != overseas ||
                ((hw.cpuio.Version & 0x40) != 0) != pal ||
                ((hw.cpuio.Version & 0x80) != 0) != overseas ||
                hw.cpuio.MasterClock != (pal ? CPUIO.PALClock : CPUIO.NTSCClock))
                return 38;
        }
        // RESET must use its own indexed execution entry and preserve the CPU registers.
        if (PX86.M68000.Fetch(0x4E70, out var resetLayout) != PX86.M68000.OpIndexes.ASM_RESET || resetLayout.Width != 2)
            return 70;
        if (main.TLB_Write(0xFF0000, 16, 0x4E70) != 0)
            return 71;
        m68000.Position = 0xFF0000;
        if (m68000.RunX(132) < 0 || m68000.Position != 0xFF0002 || *m68000.SR != 0x2700)
            return 72;

        // The standard banked cartridge exposes a fixed first page and seven selectable pages.
        byte[] mappedROM = new byte[0x500000];
        rom.AsSpan(0, 0x200).CopyTo(mappedROM);
        mappedROM.AsSpan(0x1B0, 12).Clear();
        mappedROM.AsSpan(0x100, 16).Clear();
        "SEGA SSF"u8.CopyTo(mappedROM.AsSpan(0x100));
        mappedROM[0x380000] = 0x37;
        mappedROM[0x480000] = 0x49;
        using MemoryStream mappedStream = new(mappedROM, false);
        if (hw.LoadROM(mappedStream, directory) != 0 || hw.Reset() != 0 || !hw.cartridge.BankedROM)
            return 73;
        if (main.TLB_Read(0x380000, 8, out value) != 0 || value != 0x37 ||
            main.TLB_Write(0xA130FF, 8, 9) != 0 ||
            main.TLB_Read(0x380000, 8, out value) != 0 || value != 0x49)
            return 74;
        if (hw.Reset() != 0 || main.TLB_Read(0x380000, 8, out value) != 0 || value != 0x37)
            return 75;

        // H32 sprite attributes are cached by writes to the selected SAT.
        hw.vdp.WriteControl(0x8144);
        hw.vdp.WriteControl(0x8568);
        hw.vdp.WriteControl(0x8F02);
        hw.vdp.WriteControl(0x4020);
        hw.vdp.WriteControl(0);
        hw.vdp.WriteData(0x1111);
        hw.vdp.WriteData(0x1111);
        hw.vdp.WriteControl(0x5000);
        hw.vdp.WriteControl(3);
        foreach (ushort word in new ushort[] { 128, 1, 1, 128, 128, 0, 1, 128 })
            hw.vdp.WriteData(word);
        if (hw.vdp.Advance(VDP.ScanlineCycles) != 0 || hw.vdp.ReadControl(out ushort spriteStatus) != 0 ||
            (spriteStatus & 0x20) == 0 || hw.vdp.ReadControl(out spriteStatus) != 0 || (spriteStatus & 0x20) != 0)
            return 76;
        hw.vdp.Advance(200);
        hw.vdp.ReadHV(out ushort hv);
        hw.vdp.WriteControl(0x8002);
        hw.vdp.Advance(VDP.ScanlineCycles);
        if (hw.vdp.ReadHV(out ushort latched) != 0 || latched != hv)
            return 77;
        hw.vdp.WriteControl(0x8000);
        if (hw.vdp.ReadHV(out latched) != 0 || latched == hv)
            return 78;
        // DAC playback starts with both stereo outputs enabled after reset.
        // Exercise the indexed Z80 writes used by memory-mapped PCM drivers.
        if (hw.Reset() != 0)
            return 79;
        byte[] dacCode =
        [
            0xDD, 0x21, 0x00, 0x40, // LD IX,$4000
            0xDD, 0x36, 0x00, 0x2B, // LD (IX+0),$2B
            0xDD, 0x36, 0x01, 0x80, // LD (IX+1),$80
            0x0E, 0x2A,             // LD C,$2A
            0x3E, 0xC0,             // LD A,$C0
            0xDD, 0x71, 0x00,       // LD (IX+0),C
            0xDD, 0x77, 0x01,       // LD (IX+1),A
            0x76                    // HALT
        ];
        for (int i = 0; i < dacCode.Length; i++)
            if (main.TLB_Write(0xA00000u + (uint)i, 8, dacCode[i]) != 0)
                return 80;
        if (main.TLB_Write(0xA11200, 16, 0x0100) != 0 ||
            main.TLB_Write(0xA11100, 16, 0) != 0 ||
            z80.RunX(128) != 128 || !z80.Halted)
            return 81;
        hw.ym2612.Advance(1008);
        if (hw.ym2612.Left != 1536 || hw.ym2612.Right != 1536)
            return 82;

        // Explicit pan changes must still apply to DAC output.
        if (sound.TLB_Write(0x4002, 8, 0xB6) != 0 ||
            sound.TLB_Write(0x4003, 8, 0x40) != 0)
            return 83;
        hw.ym2612.Advance(1008);
        if (hw.ym2612.Left != 0 || hw.ym2612.Right != 1536)
            return 84;
        if (sound.TLB_Write(0x4000, 8, 0x2A) != 0 ||
            sound.TLB_Write(0x4001, 8, 0x40) != 0)
            return 85;
        hw.ym2612.Advance(1008);
        if (hw.ym2612.Left != 0 || hw.ym2612.Right != -1536)
            return 86;
        if (sound.TLB_Write(0x4000, 8, 0x2B) != 0 ||
            sound.TLB_Write(0x4001, 8, 0) != 0)
            return 87;
        hw.ym2612.Advance(1008);
        if (hw.ym2612.Left != 0 || hw.ym2612.Right != 0)
            return 88;
        // A mid-slice DAC write must not replace a sample already due earlier in that slice.
        if (hw.Reset() != 0)
            return 89;
        byte[] pcm = new byte[13];
        pcm[7] = 0x3E; // LD A,$40, after seven NOPs
        pcm[8] = 0x40;
        pcm[9] = 0x32; // LD ($4001),A
        pcm[10] = 0x01;
        pcm[11] = 0x40;
        pcm[12] = 0x76;
        for (int i = 0; i < pcm.Length; i++)
            if (main.TLB_Write(0xA00000u + (uint)i, 8, pcm[i]) != 0)
                return 90;
        if (main.TLB_Write(0xA04000, 8, 0x2B) != 0 ||
            main.TLB_Write(0xA04001, 8, 0x80) != 0 ||
            main.TLB_Write(0xA04000, 8, 0x2A) != 0 ||
            main.TLB_Write(0xA04001, 8, 0xC0) != 0)
            return 91;
        List<(short Left, short Right)> samples = new();
        hw.AudioOutput = (left, right) => samples.Add((left, right));
        if (hw.SystemAdvance(840) != 0 || samples.Count != 0 ||
            main.TLB_Write(0xA11200, 16, 0x0100) != 0 ||
            main.TLB_Write(0xA11100, 16, 0) != 0)
            return 92;
        z80.synchronizedCount = 0;
        if (z80.Synchronize(56) < 0 || hw.SystemAdvance(840) != 0 ||
            samples.Count != 1 || samples[0] != ((short)1536, (short)1536))
            return 93;
        z80.synchronizedCount = 0;
        if (z80.Synchronize(56) < 0 || hw.SystemAdvance(840) != 0 ||
            samples.Count != 2 || samples[1] != ((short)-1536, (short)-1536))
            return 94;
        hw.AudioOutput = null;

        // LD B,12; DJNZ -2; HALT: 7 + 11*13 + 8 = 158 clocks.
        if (hw.Reset() != 0)
            return 120;
        byte[] delay = [0x06, 12, 0x10, 0xFE, 0x76];
        for (int i = 0; i < delay.Length; i++)
            if (main.TLB_Write(0xA00000u + (uint)i, 8, delay[i]) != 0)
                return 121;
        if (main.TLB_Write(0xA11200, 16, 0x0100) != 0 || main.TLB_Write(0xA11100, 16, 0) != 0)
            return 122;
        if (z80.RunX(56) != 56 || z80.RunX(56) != 56 || z80.RunX(46) != 46 ||
            z80.Halted || z80.runState->Count != 13 || z80.runState->ClocksRemaining != 0)
            return 123;
        if (z80.RunX(4) != 4 || !z80.Halted || z80.runState->Count != 14)
            return 124;

        // Both fields carry the VDP's odd/even flag through the existing GPU command stream.
        hw.vdp.Reset(false);
        hw.vdp.WriteControl(0x8C87);
        VDP.GPUCommand[] fieldCommands = new VDP.GPUCommand[VDP.CommandCapacity];
        int fieldCommandsCount = 0;
        hw.vdp.FrameReady = () => fieldCommandsCount = hw.vdp.TakeFrame(fieldCommands, 0);
        if (hw.vdp.Advance(262 * VDP.ScanlineCycles) != 0 || fieldCommandsCount == 0 ||
            hw.vdp.ReadControl(out ushort firstFieldStatus) != 0 || (firstFieldStatus & 0x10) == 0)
            return 95;
        if (hw.vdp.Advance(224 * VDP.ScanlineCycles) != 0 ||
            !fieldCommands.AsSpan(0, fieldCommandsCount).Contains(new VDP.GPUCommand(0x100F0, 0x100)))
            return 96;
        if (hw.vdp.Advance((262 - 224) * VDP.ScanlineCycles) != 0 ||
            hw.vdp.Advance(224 * VDP.ScanlineCycles) != 0 ||
            !fieldCommands.AsSpan(0, fieldCommandsCount).Contains(new VDP.GPUCommand(0x100F0, 0)))
            return 97;
        hw.vdp.FrameReady = null;

        // HINT precedes HBlank. A plane-base write in HBlank must be recorded
        // after the completed line and before the following line, not retroactively.
        hw.vdp.Reset(false);
        hw.vdp.WriteControl(0x8C81);
        hw.vdp.WriteControl(0x8014);
        hw.vdp.WriteControl(0x8144);
        hw.vdp.WriteControl(0x8230);
        hw.vdp.WriteControl(0x8A00);
        if (hw.vdp.Advance(2639) != 0 || hw.vdp.InterruptLevel != 0 ||
            hw.vdp.Advance(1) != 0 || hw.vdp.InterruptLevel != 4 ||
            hw.vdp.ReadControl(out ushort rasterStatus) != 0 || (rasterStatus & 4) != 0)
            return 98;
        hw.vdp.AcknowledgeInterrupt(4);
        if (hw.vdp.WriteControl(0x8228) != 0 ||
            hw.vdp.Advance(224) != 0 || hw.vdp.ReadControl(out rasterStatus) != 0 ||
            (rasterStatus & 4) == 0 || hw.vdp.Advance(VDP.ScanlineCycles) != 0)
            return 99;
        int rasterCount = hw.vdp.TakeFrame(fieldCommands, 0);
        int firstLine = -1;
        int nextPlane = -1;
        int secondLine = -1;
        for (int i = 0; i < rasterCount; i++)
        {
            VDP.GPUCommand command = fieldCommands[i];
            if (command.Address == 0x80000000 && (command.Value & 0xFFFF) == 0)
                firstLine = i;
            if (command.Address == 0x100D0 && ((command.Value >> 16) & 0xFF) == 0x28)
                nextPlane = i;
            if (command.Address == 0x80000000 && (command.Value & 0xFFFF) == 1)
                secondLine = i;
        }
        if (firstLine < 0 || nextPlane <= firstLine || secondLine <= nextPlane)
            return 100;

        // A 640-byte SAT transfer must consume 640 VRAM access slots, not 320.
        hw.vdp.Reset(false);
        hw.vdp.WriteControl(0x8C81);
        hw.vdp.WriteControl(0x8114);
        hw.vdp.WriteControl(0x8F02);
        for (int i = 0; i < 320; i++)
            if (main.TLB_Write(0xFF0000u + (uint)(i * 2), 16, 0xABCD) != 0)
                return 101;
        hw.vdp.WriteControl(0x9340);
        hw.vdp.WriteControl(0x9401);
        hw.vdp.WriteControl(0x9500);
        hw.vdp.WriteControl(0x9680);
        hw.vdp.WriteControl(0x977F);
        hw.vdp.WriteControl(0x4000);
        hw.vdp.WriteControl(0x0080);
        if (!hw.vdp.BusBlocked || hw.vdp.Advance(VDP.ScanlineCycles * 3) != 0 ||
            !hw.vdp.BusBlocked || hw.vdp.Registers[19] != 13 || RAM.VRAM[613] != 0xCD ||
            RAM.VRAM[614] != 0)
            return 102;
        if (hw.vdp.Advance(VDP.ScanlineCycles) != 0 || hw.vdp.BusBlocked || RAM.VRAM[639] != 0xCD)
            return 103;

        // The CPU observes a horizontal interrupt during RunX, without waiting
        // for SystemAdvance to end the fixed processor slice.
        if (hw.Reset() != 0 || main.TLB_Write(0xFF1000, 16, 0x60FE) != 0)
            return 104;
        m68000.Position = 0xFF1000;
        hw.vdp.WriteControl(0x8C81);
        hw.vdp.WriteControl(0x8014);
        hw.vdp.WriteControl(0x8144);
        hw.vdp.WriteControl(0x8A00);
        if (hw.vdp.Advance(2500) != 0 || hw.vdp.InterruptLevel != 0 ||
            m68000.RunX(120) != 120 || hw.vdp.InterruptLevel != 4 ||
            hw.SystemAdvance(840) != 0 || hw.vdp.ReadHV(out ushort hvAfterSlice) != 0 ||
            (hvAfterSlice >> 8) != 1)
            return 105;

        // A short DMA bus hold ends inside the fixed slice; the CPU resumes
        // on the next clock, without charging the held clocks as instructions.
        // The remaining clocks run twelve 10-clock BRA.S instructions.
        if (hw.Reset() != 0 || main.TLB_Write(0xFF1000, 16, 0x60FE) != 0 ||
            main.TLB_Write(0xFF0000, 16, 0xABCD) != 0)
            return 106;
        m68000.Position = 0xFF1000;
        hw.vdp.WriteControl(0x8C81);
        hw.vdp.WriteControl(0x8114);
        hw.vdp.WriteControl(0x8F02);
        hw.vdp.WriteControl(0x9301);
        hw.vdp.WriteControl(0x9400);
        hw.vdp.WriteControl(0x9500);
        hw.vdp.WriteControl(0x9680);
        hw.vdp.WriteControl(0x977F);
        hw.vdp.WriteControl(0x4000);
        hw.vdp.WriteControl(0x0080);
        long beforeDMA = m68000.runState->Count;
        if (m68000.RunX(120) != 120 || hw.vdp.BusBlocked ||
            m68000.runState->Count - beforeDMA != 12 ||
            RAM.VRAM[0] != 0xAB || RAM.VRAM[1] != 0xCD || hw.SystemAdvance(840) != 0)
            return 107;
        // A non-DMA control command replaces the old DMA command.
        // Exercise VRAM fill followed by the ordinary VSRAM clear sequence.
        hw.vdp.Reset(false);
        if (hw.vdp.WriteControl(0x8114) != 0 ||
            hw.vdp.WriteControl(0x8F01) != 0 ||
            hw.vdp.WriteControl(0x93FF) != 0 ||
            hw.vdp.WriteControl(0x94FF) != 0 ||
            hw.vdp.WriteControl(0x9780) != 0 ||
            hw.vdp.WriteControl(0x4000) != 0 ||
            hw.vdp.WriteControl(0x0080) != 0 ||
            hw.vdp.WriteData(0xABCD) != 0 ||
            hw.vdp.Advance(VDP.ScanlineCycles) != 0 ||
            hw.vdp.ReadControl(out ushort fillStatus) != 0 || (fillStatus & 2) == 0)
            return 108;
        if (hw.vdp.WriteControl(0x8104) != 0 ||
            hw.vdp.WriteControl(0x8F02) != 0 ||
            hw.vdp.WriteControl(0x4000) != 0 ||
            hw.vdp.WriteControl(0x0010) != 0)
            return 109;
        new Span<byte>(RAM.VSRAM, RAM.SIZE_VSRAM).Fill(0xFF);
        byte[] filledVRAM = new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).ToArray();
        for (int i = 0; i < 20; i++)
        {
            if (main.TLB_Write(0xC00000, 32, 0) != 0 || hw.vdp.Advance(14) != 0)
                return 110;
        }
        if (!new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).SequenceEqual(filledVRAM) ||
            hw.vdp.ReadControl(out fillStatus) != 0 || (fillStatus & 2) != 0)
            return 111;
        foreach (byte entry in new Span<byte>(RAM.VSRAM, RAM.SIZE_VSRAM))
            if (entry != 0)
                return 112;

        // VSRAM holes do not write storage, but still advance the address.
        // The 24 unpopulated word positions wrap to VSRAM address zero.
        for (int i = 0; i < 24; i++)
            if (main.TLB_Write(0xC00000, 16, 0xFFFF) != 0)
                return 113;
        foreach (byte entry in new Span<byte>(RAM.VSRAM, RAM.SIZE_VSRAM))
            if (entry != 0)
                return 114;
        if (main.TLB_Write(0xC00000, 16, 0x0123) != 0 ||
            RAM.VSRAM[0] != 0x01 || RAM.VSRAM[1] != 0x23)
            return 115;

        // Replacing an active fill with a direct command must also clear
        // the transfer when no intervening VDP register write is performed.
        hw.vdp.Reset(false);
        if (hw.vdp.WriteControl(0x8114) != 0 ||
            hw.vdp.WriteControl(0x8F01) != 0 ||
            hw.vdp.WriteControl(0x9308) != 0 ||
            hw.vdp.WriteControl(0x9780) != 0 ||
            hw.vdp.WriteControl(0x4000) != 0 ||
            hw.vdp.WriteControl(0x0080) != 0 ||
            hw.vdp.WriteData(0xABCD) != 0 ||
            hw.vdp.WriteControl(0x4000) != 0 ||
            hw.vdp.WriteControl(0x0010) != 0 ||
            hw.vdp.Advance(VDP.ScanlineCycles) != 0 ||
            hw.vdp.ReadControl(out fillStatus) != 0 || (fillStatus & 2) != 0)
            return 116;
        // Repeated launches at the same mapped size must reuse the ROM and SRAM backing.
        // A smaller replacement ROM must not expose bytes from the previous cartridge.
        stream.Position = 0;
        if (hw.LoadROM(stream, directory) != 0)
            return 117;
        byte[] romBacking = hw.cartridge.ROM;
        byte[] sramBacking = hw.cartridge.SRAM;
        byte[] largerROM = new byte[0x800];
        rom.CopyTo(largerROM, 0);
        largerROM[0x700] = 0x5A;
        using MemoryStream largerStream = new(largerROM, false);
        if (hw.LoadROM(largerStream, directory) != 0 ||
            !ReferenceEquals(romBacking, hw.cartridge.ROM) ||
            !ReferenceEquals(sramBacking, hw.cartridge.SRAM) ||
            main.TLB_Read(0x700, 8, out value) != 0 || value != 0x5A)
            return 118;
        for (int launch = 0; launch < 8; launch++)
        {
            stream.Position = 0;
            if (hw.LoadROM(stream, directory) != 0 ||
                !ReferenceEquals(romBacking, hw.cartridge.ROM) ||
                !ReferenceEquals(sramBacking, hw.cartridge.SRAM) ||
                hw.cartridge.Hash != Convert.ToHexString(System.Security.Cryptography.MD5.HashData(rom)) ||
                main.TLB_Read(0x700, 8, out value) != 0 || value != 0xFF)
                return 119;
        }

        // The Z80 ignores superseded DD/FD prefixes and DD/FD before ED.
        if (hw.Reset() != 0 ||
            main.TLB_Write(0xA11200, 16, 0x0100) != 0 ||
            main.TLB_Write(0xA11100, 16, 0) != 0)
            return 120;
        byte[] prefixes = [0xDD, 0xFD, 0x21, 0x34, 0x12, 0xFD, 0xDD, 0x21, 0x78, 0x56,
            0x3E, 0x01, 0xDD, 0xED, 0x44, 0xED, 0x00, 0x76];
        for (int i = 0; i < prefixes.Length; i++)
            if (sound.TLB_Write((uint)i, 8, prefixes[i]) != 0)
                return 121;
        if (z80.RunX(67) != 67 || !z80.Halted || z80.Position != 18 ||
            z80.GPr[Z80Processor.IX].u16 != 0x5678 || z80.GPr[Z80Processor.IY].u16 != 0x1234 ||
            z80.GPr[Z80Processor.AF].u8H != 0xFF || z80.runState->Count != 6)
            return 122;

        // Unpopulated VSRAM read addresses return the first word, not a host error.
        hw.vdp.Reset(false);
        if (hw.vdp.WriteControl(0x8F02) != 0 || hw.vdp.WriteControl(0x4000) != 0 ||
            hw.vdp.WriteControl(0x0010) != 0 || hw.vdp.WriteData(0x0123) != 0 ||
            hw.vdp.WriteControl(0x0050) != 0 || hw.vdp.WriteControl(0x0010) != 0 ||
            hw.vdp.ReadData(out ushort vsramHole) != 0 || vsramHole != 0x0123)
            return 123;

        // A data-port write after selecting VRAM read mode is accepted by
        // the VDP but must not write RAM. Execute the reported MOVE sequence.
        if (hw.Reset() != 0 || main.TLB_Write(0xC00004, 16, 0x8F02) != 0 ||
            main.TLB_Write(0xC00004, 32, 0x6C000002) != 0 ||
            main.TLB_Write(0xC00000, 32, 0x12345678) != 0 ||
            main.TLB_Write(0xC00000, 32, 0x9ABCDEF0) != 0 ||
            main.TLB_Write(0xFF0000, 16, 0x43F9) != 0 ||
            main.TLB_Write(0xFF0002, 32, 0x00C00004) != 0 ||
            main.TLB_Write(0xFF0006, 16, 0x7000) != 0 ||
            main.TLB_Write(0xFF0008, 16, 0x22BC) != 0 ||
            main.TLB_Write(0xFF000A, 32, 0x2C000002) != 0 ||
            main.TLB_Write(0xFF000E, 32, 0x2340FFFC) != 0)
            return 124;
        byte[] vramBeforeReadWrite = new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).ToArray();
        byte[] cramBeforeReadWrite = new Span<byte>(RAM.CRAM, RAM.SIZE_CRAM).ToArray();
        byte[] vsramBeforeReadWrite = new Span<byte>(RAM.VSRAM, RAM.SIZE_VSRAM).ToArray();
        m68000.Position = 0xFF0000;
        // LEA abs.L (12), MOVEQ (4), MOVE.L #,(An) (20), MOVE.L Dn,d16(An) (16).
        if (m68000.RunX(52) != 52 || m68000.Position != 0xFF0012 ||
            m68000.GPr[M68000Processor.A1].u32 != 0x00C00004 ||
            !new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).SequenceEqual(vramBeforeReadWrite) ||
            !new Span<byte>(RAM.CRAM, RAM.SIZE_CRAM).SequenceEqual(cramBeforeReadWrite) ||
            !new Span<byte>(RAM.VSRAM, RAM.SIZE_VSRAM).SequenceEqual(vsramBeforeReadWrite))
            return 125;
        // The initial read command prefetches AC00. The two ignored word
        // writes advance from AC02 to AC06 without modifying the read buffer.
        if (main.TLB_Read(0xC00000, 16, out value) != 0 || value != 0x1234 ||
            main.TLB_Read(0xC00000, 16, out value) != 0 || value != 0xDEF0)
            return 126;

        // Other read-mode commands must not modify the VDP RAM either.
        uint[] readCommands = [0x00000010, 0x00000020, 0x00000030];
        foreach (uint readCommand in readCommands)
        {
            if (main.TLB_Write(0xC00004, 32, readCommand) != 0 ||
                main.TLB_Write(0xC00000, 32, 0xFFFFFFFF) != 0 ||
                !new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).SequenceEqual(vramBeforeReadWrite) ||
                !new Span<byte>(RAM.CRAM, RAM.SIZE_CRAM).SequenceEqual(cramBeforeReadWrite) ||
                !new Span<byte>(RAM.VSRAM, RAM.SIZE_VSRAM).SequenceEqual(vsramBeforeReadWrite))
                return 127;
        }

        // The FM busy flag is timed in internal clocks, not input clocks.
        hw.ym2612.Reset();
        hw.ym2612.Write(0, 0x22);
        hw.ym2612.Write(1, 0x00);
        if ((hw.ym2612.ReadStatus() & 0x80) == 0)
            return 128;
        hw.ym2612.Advance(32 * 6 * 7 - 1);
        if ((hw.ym2612.ReadStatus() & 0x80) == 0)
            return 129;
        hw.ym2612.Advance(1);
        if ((hw.ym2612.ReadStatus() & 0x80) != 0)
            return 130;

        // Timer A and B count at the YM2612 sample clock and its /16 prescaler.
        hw.ym2612.Reset();
        hw.ym2612.Write(0, 0x24); hw.ym2612.Write(1, 0xFF);
        hw.ym2612.Write(0, 0x25); hw.ym2612.Write(1, 3);
        hw.ym2612.Write(0, 0x26); hw.ym2612.Write(1, 0xFF);
        hw.ym2612.Write(0, 0x27); hw.ym2612.Write(1, 0x0F);
        hw.ym2612.Advance(1007);
        if ((hw.ym2612.ReadStatus() & 3) != 0) return 131;
        hw.ym2612.Advance(1);
        if ((hw.ym2612.ReadStatus() & 3) != 1) return 132;
        hw.ym2612.Advance(15119);
        if ((hw.ym2612.ReadStatus() & 3) != 1) return 133;
        hw.ym2612.Advance(1);
        if ((hw.ym2612.ReadStatus() & 3) != 3) return 134;
        hw.ym2612.Write(0, 0x27); hw.ym2612.Write(1, 0x3F);
        if ((hw.ym2612.ReadStatus() & 3) != 0) return 135;

        // SSG-EG hold at minimum versus maximum attenuation, using one carrier.
        foreach (byte shape in new byte[] { 0x09, 0x0B })
        {
            hw.ym2612.Reset();
            foreach (var (register, data) in new (byte, byte)[]
            {
                (0x30, 1), (0x40, 0), (0x50, 31), (0x60, 31),
                (0x70, 31), (0x80, 15), (0x90, shape), (0xB0, 7),
                (0xA4, 0x22), (0xA0, 0x80), (0x28, 0x10)
            })
            {
                hw.ym2612.Write(0, register);
                hw.ym2612.Write(1, data);
            }
            hw.ym2612.Advance(1008 * 64);
            int ssgPeak = 0;
            for (int i = 0; i < 256; i++)
            {
                hw.ym2612.Advance(1008);
                ssgPeak = Math.Max(ssgPeak, Math.Abs(hw.ym2612.Left));
            }
            if (shape == 0x09 ? ssgPeak != 0 : ssgPeak < 100) return 136;
            using MemoryStream ssgState = new();
            using BinaryWriter ssgWriter = new(ssgState, System.Text.Encoding.UTF8, true);
            hw.ym2612.WriteState(ssgWriter);
            ssgWriter.Flush();
            ssgState.Position = 0;
            YM2612 restored = new();
            using BinaryReader ssgReader = new(ssgState, System.Text.Encoding.UTF8, true);
            restored.ReadState(ssgReader, PX86.SEGAGenesisEmulator.SaveStates.SaveState.FormatVersion);
            for (int i = 0; i < 64; i++)
            {
                restored.Advance(1008);
                hw.ym2612.Advance(1008);
                if (restored.Left != hw.ym2612.Left || restored.Right != hw.ym2612.Right) return 137;
            }
        }
        // Two-operator FM: signed 14-bit modulation, shifted by one into phase.
        hw.ym2612.Reset();
        foreach (var (register, data) in new (byte, byte)[]
        {
            (0x30, 1), (0x38, 1), (0x50, 31), (0x58, 31),
            (0xB0, 4), (0xA4, 0x22), (0xA0, 0x80), (0x28, 0x30)
        })
        {
            hw.ym2612.Write(0, register);
            hw.ym2612.Write(1, data);
        }
        for (int i = 1; i <= 64; i++)
        {
            int phase = i * 5 & 1023;
            int a = (int)(Math.Sin((phase + 0.5) * (Math.PI * 2 / 1024)) * 8192);
            int carrier = (phase + (a >> 1)) & 1023;
            int b = (int)(Math.Sin((carrier + 0.5) * (Math.PI * 2 / 1024)) * 8192);
            int expected = b * 3072 / 8192;
            hw.ym2612.Advance(1008);
            if (hw.ym2612.Left != expected || hw.ym2612.Right != expected) return 138;
        }
        return 0;
    }
}
