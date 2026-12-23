using System.Buffers.Binary;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HLE.NoBios
{
    // The replacement for the boot ROM: the services a game reaches through the pointers at
    // 06000200, the interrupt vectors, the backup RAM library (BackupLibrary), and the state a
    // game finds the console in. A disc's program is loaded directly (BootLoader.IP), so there
    // is no boot program, and no menu.
    internal static unsafe class BIOS
    {
        private const uint HighRAM = 0x06000000;
        // The work RAM the BIOS owns. The ROM keeps a copy, which a vector's default comes from.
        private const int KernelSize = 0x0C00;
        private const uint KernelCopy = 0x8000;
        private const uint Priorities = 0x0A80;

        // The services' entries. Programs also call some by address, not through the pointer, so
        // all of them are where programs have always found them.
        private const uint SlaveIdle = 0x06000646, NoHandler = 0x0600083C, IgnoredVector = 0x0600094A, FatalVector = 0x0600094E;
        private const uint InterruptEntries = 0x06000840, HBlankEntry = 0x060008F0, NmiReturn = 0x0420;

        // Parts of the boot program that programs have pointers to. There is no such part here:
        // each does nothing and returns zero.
        private static readonly (int Pointer, uint Routine)[] BootRoutines =
        [
            (0x268, 0x1A18), (0x270, 0x30DC), (0x274, 0x3174), (0x284, 0x1C90), (0x288, 0x18A8), (0x28C, 0x1874),
            (0x298, 0x31F4), (0x29C, 0x1904), (0x2C8, 0x1A3C), (0x2CC, 0x1912), (0x2D0, 0x2F48), (0x2D4, 0x18FE),
            (0x2D8, 0x3126), (0x2DC, 0x2650)
        ];

        // The vectors before a program sets its own: both resets, then exceptions, which return.
        // Programs also read them through null pointers and expect no zeros.
        private static readonly string Vectors = string.Concat(Enumerable.Range(0, 0x80).Select(vector =>
            $".word 0x{(vector is 0 or 2 ? 0x20000200 : vector is 1 or 3 ? 0x06002000 : 0x20000420):X8}\n"));

        private const string Rom = """
        ; Both processors start here. The bus controller says which one this is.
        .org 0x00000200
            mov.l =0x000000F0,r0
            ldc r0,sr
            mov #-32,r0
            mov.l @r0,r0
            exts.w r0,r0
            cmp/pz r0
            bf slave
        halt:                       ; the master's program is loaded for it
            sleep
            bra halt
            nop
        slave:
            mov.l =0x06000400,r0
            ldc r0,vbr
            mov.l =0xFFFFFE60,r1    ; its devices' vectors
            mov.l =0x6061,r0
            mov.w r0,@(2,r1)
            mov.l =0x6263,r0
            mov.w r0,@(4,r1)
            mov.l =0x6465,r0
            mov.w r0,@(6,r1)
            mov.l =0x6600,r0
            mov.w r0,@(8,r1)
            mov.l =0xFFFFFEE4,r1
            mov.l =0x6869,r0
            mov.w r0,@r1
            mov.l =0xFFFFFF00,r1
            mov #110,r0
            mov.l r0,@(12,r1)
            mov #-96,r1             ; DMA
            mov #109,r0
            mov.l r0,@r1
            mov #108,r0
            mov.l r0,@(8,r1)
            mov #-32,r1             ; the bus: as the master's
            mov.l =0xA55A03F1,r0
            mov.l r0,@r1
            mov.l =0xA55A5555,r0
            mov.l r0,@(8,r1)
            mov.l =0xA55A0070,r0
            mov.l r0,@(12,r1)
            mov.l =0xFFFFFE92,r1    ; its cache on
            mov #1,r0
            mov.b r0,@r1
            mov.l =0x060002AC,r1    ; the disc header's slave stack
            mov.l @r1,r1
            mov.l =0x06001000,r15
            tst r1,r1
            bt ownstack
            mov r1,r15
        ownstack:
            mov.l =0x06000250,r1
            mov.l @r1,r1
            mov #0,r0
            ldc r0,gbr
            lds r0,pr
            jmp @r1
            ldc r0,sr
        .pool
        .org 0x00000420
            rte
            nop
        nothing:
            rts
            mov #0,r0
        ; What a disc's own header calls for the licence screen, through this table.
        .org 0x000005E4
        .word nothing
        .word nothing
        .word nothing
        ; r4: 1 for the 352 dot clock, 0 for the 320 one. The change stops the slave and resets the
        ; devices; the peripheral controller reports its end.
        clock:
            sts.l pr,@-r15
            stc.l sr,@-r15
            mov.l r8,@-r15
            mov.l =0x000000F0,r0
            ldc r0,sr
            mov r4,r8
            bsr command             ; the reset button is off until the devices are back
            mov #26,r0
            tst r8,r8
            bt/s clock1
            mov #15,r0
            mov #14,r0
        clock1:
            bsr command
            nop
            mov.l =0x06000324,r1
            mov.l r8,@r1
            mov.l =0x25FE0000,r1    ; the system controller
            mov #7,r0
            mov.l r0,@(20,r1)
            mov.l r0,@(52,r1)
            add #64,r1
            mov.l r0,@(20,r1)
            add #80,r1
            mov.l =0x000003FF,r0
            mov.l r0,@r1
            shlr r0
            mov.l r0,@(4,r1)
            mov #0,r0
            mov.l r0,@(8,r1)
            mov.l =0x06000348,r2
            mov.l @r2,r0
            mov.l r0,@(16,r1)
            mov #1,r0
            mov.l r0,@(24,r1)
            mov.l r0,@(52,r1)
            mov.l =0x1FF01FF0,r0
            mov.l r0,@(32,r1)
            mov.l r0,@(36,r1)
            mov #31,r0
            mov.l r0,@(40,r1)
            bsr command
            mov #25,r0
            mov.l @r15+,r8
            ldc.l @r15+,sr
            lds.l @r15+,pr
            rts
            mov #0,r0
        ; r0: a command for the peripheral controller. Returns when it is done.
        command:
            mov.l =0x20100063,r2
            mov.l =0x2010001F,r3
        command1:
            mov.b @r2,r1
            shlr r1
            bt command1
            mov #1,r1
            mov.b r1,@r2
            mov.b r0,@r3
        command2:
            mov.b @r2,r1
            shlr r1
            bt command2
            rts
            nop
        .pool

        """;

        // Leaving the game restarts the console, and with it the disc.
        private const string Leave = """
        .org 0x0000186C
            bra quit
            nop
        """;
        private const string LeaveRoutine = """
        .org 0x00001B00
        quit:
            mov.l =0x000000F0,r0
            ldc r0,sr
            mov.l =0x2010001F,r1
            mov #13,r0
            mov.b r0,@r1
        quit1:
            sleep
            bra quit1
            nop
        .pool
        """;

        private const string Kernel = """
        .org 0x06000646
        idle:
            sleep
            bra idle
            nop
        .org 0x06000664
            rts
            mov #0,r0
        .org 0x06000678
            rts
            mov #0,r0
        .org 0x060006B0
            mov.l =clock,r0
            jmp @r0
            nop
        .pool
        .org 0x06000774             ; r4: a vector. Returns what it runs.
            stc vbr,r0
            shll2 r4
            rts
            mov.l @(r0,r4),r0
        .org 0x0600077C             ; r4: a system controller interrupt. Returns its handler.
            bra gethandler
            shll2 r4
        .org 0x06000784             ; r4: a vector, r5: what it runs (0 = its default)
            tst r5,r5
            bf setvector
            bra defaultvector
            shll2 r4
        setvector:
            stc vbr,r0
            shll2 r4
            rts
            mov.l r5,@(r0,r4)
        .org 0x06000794             ; r4: a system controller interrupt, r5: its handler (0 = none)
            tst r5,r5
            bf/s sethandler
            shll2 r4
            mov.l =0x0600083C,r5
        sethandler:
            mov.l =0x06000900,r0
            rts
            mov.l r5,@(r0,r4)
        .pool
        .org 0x060007B0             ; r4: the system controller's interrupt mask
            mov r4,r5
            bra changemask
            mov #0,r4
        .org 0x060007C0             ; r4: the mask bits to keep, r5: those to set
        changemask:
            stc sr,r3
            mov #-16,r0
            extu.b r0,r0
            ldc r0,sr
            mov.l =0x06000348,r1
            mov.l @r1,r2
            and r4,r2
            or r5,r2
            mov.l r2,@r1
            mov.l =0x25FE00A0,r0
            mov.l r2,@r0
            ldc r3,sr
            rts
            nop
        .pool
        .org 0x060007F0             ; r4: a semaphore. Returns 1 for taken, 0 for in use.
            bra take
            nop
        .org 0x060007FE             ; r4: a semaphore to give back
            mov.l =0x06000B00,r0
            mov #0,r1
            rts
            mov.b r1,@(r0,r4)
        .pool
        .org 0x06000810             ; r4: 32 priorities (status register, mask) for the interrupts
            mov.l =0x06000A80,r1
            mov #32,r2
        priority1:
            mov.l @r4+,r0
            mov.l r0,@r1
            dt r2
            bf/s priority1
            add #4,r1
            rts
            mov r1,r0
        .pool
        .org 0x0600083C
            rts
            nop
        """ + "\n{0}" + """
        .org 0x060008F8
        gethandler:
            mov.l =0x06000900,r0
            rts
            mov.l @(r0,r4),r0
        ; r4: a vector's offset. The ROM has the table as it was.
        defaultvector:
            stc vbr,r0
            add r0,r4
            mov.l =0xFA008000,r1
            add r4,r1
            mov.l @r1,r1
            rts
            mov.l r1,@r4
        take:
            mov.l =0x06000B00,r0
            add r4,r0
            tas.b @r0
            rts
            movt r0
        .pool
        .org 0x0600094A
            rte
            nop
        .org 0x0600094E
        stop:
            bra stop
            nop
        ; r0 (saved): a system controller interrupt. Runs its handler with that interrupt's priority,
        ; and everything up to it masked. The handler finds the new mask, the mask register and its
        ; own address in r4 to r6.
        interrupt:
            mov.l r1,@-r15
            mov.l r2,@-r15
            mov.l r3,@-r15
            mov.l r4,@-r15
            mov.l r5,@-r15
            mov.l r6,@-r15
            mov.l r7,@-r15
            sts.l pr,@-r15
            stc.l gbr,@-r15
            shll2 r0
            mov.l =0x06000A80,r1
            mov.l @(r0,r1),r2
            mov.l =0x06000348,r3
            mov.l @r3,r1
            mov.l r1,@-r15
            exts.w r2,r4
            or r1,r4
            mov.l r4,@r3
            mov.l =0x25FE00A0,r5
            mov.l r4,@r5
            mov.l =0x06000A00,r1
            mov.l @(r0,r1),r6
            shlr16 r2
            jsr @r6
            ldc r2,sr
            mov #-16,r0
            extu.b r0,r0
            ldc r0,sr
            mov.l @r15+,r2
            mov.l =0x06000348,r1
            mov.l r2,@r1
            mov.l =0x25FE00A0,r1
            mov.l r2,@r1
            ldc.l @r15+,gbr
            lds.l @r15+,pr
            mov.l @r15+,r7
            mov.l @r15+,r6
            mov.l @r15+,r5
            mov.l @r15+,r4
            mov.l @r15+,r3
            mov.l @r15+,r2
            mov.l @r15+,r1
            mov.l @r15+,r0
            rte
            nop
        .pool
        """;

        // System controller interrupts 40-4D and 50-5F; 4E and 4F do not exist.
        private static uint InterruptEntry(int interrupt) => interrupt switch
        {
            2 => HBlankEntry,
            14 or 15 or > 31 => IgnoredVector,
            _ => InterruptEntries + 6u * (uint)(interrupt - (interrupt > 15 ? 3 : interrupt > 2 ? 1 : 0))
        };

        internal static readonly byte[] Image = Build();

        private static byte[] Build()
        {
            GuestCode rom = new(0, RAM.SIZE_BIOS);
            rom.Code(Vectors + Rom);
            string[] routines = [Leave, LeaveRoutine, .. BootRoutines.Select(entry => $".org 0x{entry.Routine:X8}\nrts\nmov #0,r0")];
            foreach (string routine in routines.Order(StringComparer.Ordinal)) rom.Code(routine);
            rom.Code(BackupLibrary.Source);

            GuestCode kernel = new(HighRAM, KernelSize);
            kernel.Define("clock", rom.Address("clock"));
            string entries = string.Empty;
            foreach (int interrupt in Enumerable.Range(0, 32).Where(i => i is not (14 or 15)).OrderBy(InterruptEntry))
                entries += $".org 0x{InterruptEntry(interrupt):X8}\nmov.l r0,@-r15\nbra interrupt\nmov #{interrupt},r0\n";
            kernel.Code(Kernel.Replace("{0}", entries));
            byte[] memory = kernel.Build();
            Tables(memory);

            byte[] image = rom.Build();
            memory.CopyTo(image, (int)KernelCopy);
            return image;
        }

        private static void Tables(byte[] memory)
        {
            void Word(uint offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(memory.AsSpan((int)offset), value);

            // Each processor's vectors: master at 06000000, slave at 06000400.
            for (uint table = 0; table <= 0x400; table += 0x400)
                for (uint vector = 0; vector < 0x80; vector++)
                    Word(table + vector * 4, vector is 4 or 6 or 9 or 10 ? FatalVector : IgnoredVector);
            Word(0x0B * 4, NmiReturn);
            for (int interrupt = 0; interrupt < 32; interrupt++) Word(0x100 + (uint)interrupt * 4, InterruptEntry(interrupt));

            Word(0x248, 0x2000);
            Word(0x250, SlaveIdle);
            Word(0x254, 0x06000678);
            Word(0x260, 0x06000D00);        // system work memory
            Word(0x26C, 0x186C);
            Word(0x280, 0x06000810);
            foreach ((int pointer, uint routine) in BootRoutines) Word((uint)pointer, routine);
            for (uint pointer = 0x300; pointer < 0x380; pointer += 4) Word(pointer, NoHandler);
            Word(0x300, 0x06000794);
            Word(0x304, 0x0600077C);
            Word(0x310, 0x06000784);
            Word(0x314, 0x06000774);
            Word(0x320, 0x060006B0);
            Word(0x324, 0);                 // the clock: 0 = 320, 1 = 352
            Word(0x328, 0x1A18);
            Word(0x32C, 0x1A18);
            Word(0x330, 0x060007F0);
            Word(0x334, 0x060007FE);
            Word(0x340, 0x060007B0);
            Word(0x344, 0x060007C0);
            Word(0x348, 0xFFFFFFFF);        // the system controller's interrupt mask
            Word(0x34C, 0x06000664);
            Word(0x350, 0);
            Word(0x354, 0);                 // the backup library's memory, once a game started it
            Word(0x358, BackupLibrary.Entry);
            Word(0x35C, 0x1A18);

            for (int bit = 0; bit < 16; bit++) BinaryPrimitives.WriteUInt16BigEndian(memory.AsSpan(0x380 + bit * 2), (ushort)(1 << bit));
            // While an interrupt's handler runs: the processor's level, and the interrupts of the same
            // and lower priority masked.
            ReadOnlySpan<byte> levels = [15, 14, 13, 12, 11, 10, 9, 8, 8];
            for (int interrupt = 0; interrupt < 32; interrupt++)
            {
                Word(0xA00 + (uint)interrupt * 4, NoHandler);
                int level = interrupt < levels.Length ? levels[interrupt] : 7;
                int first = level == 7 ? 9 : 15 - level;
                Word(Priorities + (uint)interrupt * 4, (uint)level << 20 | (ushort)(0xFFFF << first));
            }
        }

        // The hardware as a game's program finds it.
        private static readonly (uint Address, int Bits, uint Value)[] Devices =
        [
            // Sound: the 68000 has nothing to run, and waits for a game's own program.
            (0x25B00400, 16, 0x0200), (0x25A00000, 32, 0x00001000), (0x25A00004, 32, 0x00000400),
            (0x25A00400, 32, 0x4E722700), (0x25A00404, 16, 0x60FA),
            // System controller: transfers start on request, nothing interrupts.
            (0x25FE000C, 32, 0), (0x25FE0014, 32, 7), (0x25FE002C, 32, 0), (0x25FE0034, 32, 7), (0x25FE004C, 32, 0),
            (0x25FE0054, 32, 7), (0x25FE0090, 32, 0x3FF), (0x25FE0094, 32, 0x1FF), (0x25FE0098, 32, 0),
            (0x25FE00A0, 32, 0xFFFFFFFF), (0x25FE00A8, 32, 1), (0x25FE00B0, 32, 0x1FF01FF0), (0x25FE00B4, 32, 0x1FF01FF0),
            (0x25FE00B8, 32, 0x1F), (0x25FE00C4, 32, 1),
            // Sprites: an empty list, drawn every field, the whole screen erased.
            (0x25C00000, 16, 0x8000), (0x25D00000, 16, 0), (0x25D00006, 16, 0), (0x25D00008, 16, 0),
            (0x25D0000A, 16, 0x50DF), (0x25D00004, 16, 2),
            // Backgrounds: the display is off; memory in four banks nothing reads, no zoom, windows
            // over the whole screen, sprites with palette and direct colours.
            (0x25F8000E, 16, 0x0300), (0x25F80010, 32, 0xFFFFFFFF), (0x25F80014, 32, 0xFFFFFFFF), (0x25F80018, 32, 0xFFFFFFFF),
            (0x25F8001C, 32, 0xFFFFFFFF), (0x25F80078, 32, 0x00010000), (0x25F8007C, 32, 0x00010000), (0x25F80088, 32, 0x00010000),
            (0x25F8008C, 32, 0x00010000), (0x25F800C4, 16, 0x013F), (0x25F800C6, 16, 0x00DF), (0x25F800CC, 16, 0x013F),
            (0x25F800CE, 16, 0x00DF), (0x25F800E0, 16, 0x0020),
            // The master's own devices: its interrupt vectors, the cache on, the memory's timing.
            (0xFFFFFE10, 8, 0x81), (0xFFFFFE60, 16, 0x0F00), (0xFFFFFE62, 16, 0x6061), (0xFFFFFE64, 16, 0x6263),
            (0xFFFFFE66, 16, 0x6465), (0xFFFFFE68, 16, 0x6600), (0xFFFFFE92, 8, 0x01), (0xFFFFFEE0, 16, 0x0001),
            (0xFFFFFEE4, 16, 0x6869), (0xFFFFFF0C, 32, 0x6E), (0xFFFFFFA0, 32, 0x6D), (0xFFFFFFA8, 32, 0x6C),
            (0xFFFFFFE0, 32, 0xA55A03F1), (0xFFFFFFE8, 32, 0xA55A5555), (0xFFFFFFEC, 32, 0xA55A0078),
            (0xFFFFFFF0, 32, 0xA55A0008), (0xFFFFFFF8, 32, 0xA55A0036)
        ];

        // The master processor and the devices, ready for the disc's program.
        internal static void Start(HWController.HWController hw)
        {
            const int Slice = 256;
            TLB bus = hw.sh2Master.tlb;
            if (hw.vdp2.Clock352) hw.ChangeClock(false);
            Image.AsSpan((int)KernelCopy, KernelSize).CopyTo(new Span<byte>(RAM.HIGH_RAM, KernelSize));
            hw.sh2Master.GPr[SH2.SH2.VBR].u32 = HighRAM;
            foreach ((uint address, int bits, uint value) in Devices) bus.TLB_Write(address, bits, value);

            // The CD block starts and finds the disc; its commands identify it, and check the disc.
            for (int phase = 0; phase < hw.vdp2.Clock / 8 * 9 / Slice; phase++) hw.cdBlock.Advance(Slice, hw.vdp2.Clock);
            foreach (uint command in (ReadOnlySpan<uint>)[0x0100, 0xE000])
            {
                bus.TLB_Write(0x25890008, 16, 0xFFFE);      // no command done yet
                bus.TLB_Write(0x25890018, 16, command);
                for (uint register = 0x2589001C; register <= 0x25890024; register += 4) bus.TLB_Write(register, 16, 0);
                for (int phase = 0; phase < 256; phase++) hw.cdBlock.Advance(Slice, hw.vdp2.Clock);
                for (uint register = 0x25890018; register <= 0x25890024; register += 4) bus.TLB_Read(register, 16, out _);
            }

            // The peripheral controller: the reset button on, the clock and region read, sound on.
            void Peripheral(uint command)
            {
                bus.TLB_Write(0x2010001F, 8, command);
                hw.smpc.Advance((int)hw.vdp2.Clock);
            }
            Peripheral(0x19);
            bus.TLB_Write(0x20100001, 8, 0x01);
            bus.TLB_Write(0x20100003, 8, 0x02);
            bus.TLB_Write(0x20100005, 8, 0xF0);
            Peripheral(0x10);
            Peripheral(0x06);
        }
    }
}
