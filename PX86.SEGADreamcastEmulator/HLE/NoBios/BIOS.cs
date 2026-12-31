using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HLE.NoBios
{
    // The replacement for the boot ROM: the system calls a game reaches through the vectors at
    // 8C0000B0, and the state it finds the console in. A disc's program is loaded directly
    // (BootLoader.IP), so there is no boot program, and no menu.
    internal static unsafe class BIOS
    {
        // The program and its memory lie below the disc's boot sectors (8C008000). The drive server's
        // stack, which a game's interrupts also use while the server runs, grows down from there.
        private const int Program = 0x0800, ProgramSize = 0x3600;
        private const uint MainRAM = 0x8C000000, Stack = MainRAM + 0x7F00;
        private const string Memory = """
        .word 0
        request:
        .space 220
        lowcontents:
        .space 408
        highcontents:
        .space 408
        """;

        // The system calls' entries. Windows CE calls the drive's by address, not through its vector,
        // so all of them are where programs have always found them.
        private const uint SystemCall = 0x8C003C00, FontCall = 0x8C003B80, FlashCall = 0x8C003D00, DiscCall = 0x8C001000,
            DriveCall = 0x8C0010F0, MenuCall = 0x8C000800;
        private const uint Routines = 0x8C001100;

        private static string Entry(uint address, string routine) => $"""
        .org 0x{address:X8}
            mov.l ={routine},r0
            jmp @r0
            nop
        .pool

        """;

        private const string Source = """
        system:                     ; vector 8C0000B0
            mov r7,r0
            tst r0,r0
            bt sys1
            cmp/eq #3,r0
            bt sys3
            cmp/eq #2,r0
            bt sys4
            rts
            mov #-1,r0
        ; Reads the console's number and its region from the flash ROM.
        sys1:
            mov.l =0x8C000068,r1
            mov.l =0xA021A056,r2
            mov #8,r3
        sys2:
            mov.b @r2+,r0
            mov.b r0,@r1
            dt r3
            bf/s sys2
            add #1,r1
            mov.l =0xA021A000,r2
            mov.b @r2+,r0
            mov.b r0,@r1
            mov.b @r2+,r0
            mov.b r0,@(1,r1)
            mov.b @r2+,r0
            mov.b r0,@(2,r1)
            mov.b @r2+,r0
            mov.b r0,@(3,r1)
            mov.b @r2+,r0
            mov.b r0,@(4,r1)
            mov #0,r0
            mov.b r0,@(5,r1)
            mov.b r0,@(6,r1)
            rts
            mov.b r0,@(7,r1)
        sys3:
            mov.l =0x8C000068,r0
            rts
            nop
        ; r5: an icon, which this BIOS has none of.
        sys4:
            mov.l =176,r1
            mov #0,r0
        sys5:
            mov.l r0,@r5
            dt r1
            bf/s sys5
            add #4,r5
            rts
            nop

        font:                       ; vector 8C0000B4
            tst r1,r1
            bf fon1
            mov.l =0xA0100020,r0
            rts
            nop
        fon1:                       ; 1 takes the font ROM, 2 gives it back
            rts
            mov #0,r0
        .pool

        flash:                      ; vector 8C0000B8
            mov r7,r0
            tst r0,r0
            bt fla1
            cmp/eq #1,r0
            bt fla2
            cmp/eq #2,r0
            bt fla4
            cmp/eq #3,r0
            bt fla7
        fla0:
            rts
            mov #-1,r0
        ; r4 partition, r5 where its start and size go.
        fla1:
            mov #5,r0
            cmp/hs r0,r4
            bt fla0
            mov.l =partitions,r1
            shll2 r4
            shll r4
            add r4,r1
            mov.l @r1+,r0
            mov.l r0,@r5
            mov.l @r1,r0
            mov.l r0,@(4,r5)
            rts
            mov #0,r0
        ; r4 offset, r5 memory, r6 bytes.
        fla2:
            mov.l =0x20000,r1
            cmp/hs r1,r4
            bt fla0
            sub r4,r1
            cmp/hi r1,r6
            bt fla0
            tst r6,r6
            bt fla3
            mov.l =0xA0200000,r1
            add r1,r4
        fla2a:
            mov.b @r4+,r0
            mov.b r0,@r5
            dt r6
            bf/s fla2a
            add #1,r5
        fla3:
            rts
            mov #0,r0
        ; The same, to the flash ROM. Returns the bytes written: only 1 bits can change.
        fla4:
            mov.l =0x20000,r1
            cmp/hs r1,r4
            bt fla0
            sub r4,r1
            cmp/hi r1,r6
            bt fla0
            mov.l =0xA0200000,r1
            add r1,r4
            mov.l =0xA0205555,r2
            mov.l =0xA0202AAA,r3
            stc sr,r1
            mov.l r1,@-r15
            mov r1,r0
            or #0xF0,r0
            ldc r0,sr
            mov.l r6,@-r15
            bra fla6
            nop
        fla5:
            mov.b @r5+,r7
            mov.b @r4,r0
            and r7,r0
            cmp/eq r7,r0
            bf fla6a
            mov #-0x56,r0
            mov.b r0,@r2
            mov #0x55,r0
            mov.b r0,@r3
            mov #-0x60,r0
            mov.b r0,@r2
            mov.b r7,@r4
        fla5a:
            mov.b @r4,r0
            cmp/eq r7,r0
            bf fla5a
            add #1,r4
            add #-1,r6
        fla6:
            tst r6,r6
            bf fla5
        fla6a:
            mov.l @r15+,r0
            mov.l @r15+,r1
            ldc r1,sr
            rts
            sub r6,r0
        ; r4: an offset, whose partition is erased.
        fla7:
            mov.l =0x20000,r1
            cmp/hs r1,r4
            bt fla0
            stc sr,r6
            mov r6,r0
            or #0xF0,r0
            ldc r0,sr
            mov.l =0xA0200000,r1
            add r1,r4
            mov.l =0xA0205555,r2
            mov.l =0xA0202AAA,r3
            mov #-0x56,r1
            mov #0x55,r5
            mov.b r1,@r2
            mov.b r5,@r3
            mov #-0x80,r0
            mov.b r0,@r2
            mov.b r1,@r2
            mov.b r5,@r3
            mov #0x30,r0
            mov.b r0,@r4
        fla7c:
            mov.b @r4,r0
            cmp/eq #-1,r0
            bf fla7c
            ldc r6,sr
            rts
            mov #0,r0
        .pool
        partitions:
            .word 0x1A000
            .word 0x2000
            .word 0x18000
            .word 0x2000
            .word 0x1C000
            .word 0x4000
            .word 0x10000
            .word 0x8000
            .word 0x00000
            .word 0x10000

        disc:                       ; vector 8C0000BC
            tst r6,r6
            bf dis1
            mov.l =gd,r1
            jmp @r1
            nop
        dis1:
            mov r6,r0
            cmp/eq #-1,r0
            bt dis3
            mov #8,r1
            cmp/hs r1,r6
            bt dis2
            mov.l =functionsets,r1
            shll2 r0
            mov.l @(r0,r1),r1
            tst r1,r1
            bt dis2
            jmp @r1
            nop
        dis2:
            rts
            mov #-1,r0
        ; r7 0 clears the programs' own function sets, 1 installs one: r4 its number, r5 its code.
        dis3:
            mov.l =functionsets,r1
            tst r7,r7
            bt dis4
            mov r7,r0
            cmp/eq #1,r0
            bf dis2
            mov #8,r0
            cmp/hs r0,r4
            bt dis2
            tst r4,r4
            bt dis2
            shll2 r4
            add r4,r1
            mov.l r5,@r1
            rts
            mov #0,r0
        dis4:
            mov #8,r2
            mov #0,r0
        dis5:
            mov.l r0,@r1
            dt r2
            bf/s dis5
            add #4,r1
            rts
            nop
        .pool
        functionsets:
            .space 32

        menu:                       ; vector 8C0000E0
            mov r4,r0
            cmp/eq #1,r0
            bt men1
            cmp/eq #4,r0
            bt men1
            rts
            mov #0,r0
        ; There is no menu to go to: the console starts again.
        men1:
            mov.l =0xA05F6890,r1
            mov.l =0x7611,r0
            mov.l r0,@r1
        men2:
            bra men2
            nop
        .pool
        """;

        // The state the boot ROM leaves the devices in, where it differs from their reset state.
        private static readonly (uint Address, int Bits, uint Value)[] Devices =
        [
            // SH4: exception and bus controllers, refresh, clock, the running timer 0.
            (0xFF00001C, 32, 0x00000929), (0xFF800000, 32, 0xA3020008), (0xFF800004, 16, 0x0001),
            (0xFF800008, 32, 0x01110111), (0xFF80000C, 32, 0x618066D8), (0xFF800014, 32, 0xC00A0E24),
            (0xFF800024, 16, 0xA55E), (0xFF80001C, 16, 0xA510),
            (0xFF80002C, 32, 0x000A03F0), (0xFFC00004, 8, 0x03),
            (0xFFD80010, 16, 0x0002), (0xFFD80004, 8, 0x01),
            (0xFFA0001C, 32, 0x00005440), (0xFFA0002C, 32, 0x000052C0), (0xFFA0003C, 32, 0x00005440), (0xFFA00040, 32, 0x00008201),
            // System bus, serial peripherals.
            (0xA05F6800, 32, 0x11FF0000), (0xA05F6804, 32, 0x00000020), (0xA05F6810, 32, 0x0CFF0000), (0xA05F6814, 32, 0x0CFF0000),
            (0xA05F68A0, 32, 0x80000000), (0xA05F6C04, 32, 0x0CFF0000), (0xA05F6C80, 32, 0xC3500000), (0xA05F6C8C, 32, 0x61557F00),
            (0xA05F6CE8, 32, 0x00000001),
            // Drive and expansion buses: timing and the memory their DMA may reach.
            (0xA05F7404, 32, 0x0CFF0000), (0xA05F7408, 32, 0x00000020), (0xA05F7480, 32, 0x00000400), (0xA05F7484, 32, 0x00000400),
            (0xA05F7488, 32, 0x00000200), (0xA05F748C, 32, 0x00000200), (0xA05F7490, 32, 0x00000222), (0xA05F7494, 32, 0x00000222),
            (0xA05F74A0, 32, 0x00002001), (0xA05F74A4, 32, 0x00002001), (0xA05F74B4, 32, 0x00000001), (0xA05F74B8, 32, 0x88437F00),
            (0xA05F74E4, 32, 0x001FFFFF),
            (0xA05F7800, 32, 0x009F0000), (0xA05F7804, 32, 0x0CFF0000), (0xA05F7808, 32, 0x00000020), (0xA05F7810, 32, 0x00000005),
            (0xA05F7820, 32, 0x009F0000), (0xA05F7824, 32, 0x0CFF0000), (0xA05F7828, 32, 0x00000020), (0xA05F7830, 32, 0x00000005),
            (0xA05F7840, 32, 0x009F0000), (0xA05F7844, 32, 0x0CFF0000), (0xA05F7848, 32, 0x00000020), (0xA05F7850, 32, 0x00000005),
            (0xA05F7860, 32, 0x009F0000), (0xA05F7864, 32, 0x0CFF0000), (0xA05F7868, 32, 0x00000020), (0xA05F7870, 32, 0x00000005),
            (0xA05F7890, 32, 0x0000001B), (0xA05F7894, 32, 0x00000271), (0xA05F789C, 32, 0x00000001), (0xA05F78BC, 32, 0x46597F00),
            (0xA05F7C00, 32, 0x04FF0000), (0xA05F7C04, 32, 0x0CFF0000), (0xA05F7C08, 32, 0x00000020), (0xA05F7C80, 32, 0x67027F00),
            // Video: memory timing and a 640x480 picture, blanked.
            (0xA05F80A0, 32, 0x00000020), (0xA05F80A8, 32, 0x15D1C951), (0xA05F80E8, 32, 0x00160008),
            (0xA05F80C8, 32, 0x034B0000), (0xA05F80CC, 32, 0x00150136), (0xA05F80D0, 32, 0x00000190), (0xA05F80D4, 32, 0x008D034B),
            (0xA05F80D8, 32, 0x0270035F), (0xA05F80DC, 32, 0x002C026C), (0xA05F80E0, 32, 0x07D6A53F), (0xA05F80EC, 32, 0x000000AE),
            (0xA05F80F0, 32, 0x002E002D),
            // Sound: its CPU runs an endless loop.
            (0xA0702890, 32, 0x000000E6), (0xA0702894, 32, 0x000000E6), (0xA0702898, 32, 0x000000E6),
            (0xA07028A0, 32, 0x000005C0), (0xA07028B8, 32, 0x000005C0), (0xA0702C00, 32, 0x00000300)
        ];

        private static byte[]? image;

        // The ROM: an endless loop at the reset address (the console starts a program itself), the
        // system calls as Start copies them, and the font.
        internal static byte[] Image
        {
            get
            {
                if (image != null) return image;
                GuestCode code = new(MainRAM + Program, ProgramSize);
                code.Code(Entry(MenuCall, "menu") + Entry(DiscCall, "disc") + Entry(DriveCall, "gd"));
                code.Code($".org 0x{Routines:X8}");
                code.Code(Source);
                code.Code(Drive.Source);
                code.Data("versiontext", "GDC Version 1.10 1999-03-31\x02"u8);
                code.Code(Memory);
                code.Code(Entry(FontCall, "font") + Entry(SystemCall, "system") + Entry(FlashCall, "flash"));
                code.Define("stack", Stack);
                byte[] rom = new byte[RAM.SIZE_BIOS];
                BitConverter.TryWriteBytes(rom, 0x0009AFFEu);
                code.Build().CopyTo(rom, Program);
                Font.Load(rom);
                return image = rom;
            }
        }

        // The console as a disc's program finds it: after a reset, before BootLoader.IP loads it.
        internal static void Start(HWController.HWController hw)
        {
            Span<byte> ram = RAM.Bytes(RAM.MAIN_RAM);
            Image.AsSpan(Program, ProgramSize).CopyTo(ram[Program..]);
            void Word(int offset, uint value) => BitConverter.TryWriteBytes(RAM.Bytes(RAM.MAIN_RAM)[offset..], value);
            Word(0xB0, SystemCall);
            Word(0xB4, FontCall);
            Word(0xB8, FlashCall);
            Word(0xBC, DiscCall);
            Word(0xC0, DriveCall);
            Word(0xE0, MenuCall);
            // Where the font, the flash ROM and the drive are; the console's number and its region.
            Word(0xA4, 0xA0100000);
            Word(0xA8, 0xA0200000);
            Word(0xAC, 0xA05F7000);
            Span<byte> flash = RAM.Bytes(RAM.FLASH);
            flash.Slice(0x1A056, 8).CopyTo(ram[0x68..]);
            flash.Slice(0x1A000, 5).CopyTo(ram[0x70..]);

            for (uint vector = 0; vector < 0x20; vector += 4)
                hw.sh4.tlb.TLB_Write(0xA0800000 + vector, 32, 0xEAFFFFFE);     // sound CPU: branch to itself
            foreach ((uint address, int bits, uint value) in Devices)
                hw.sh4.tlb.TLB_Write(address, bits, value);
        }
    }
}
