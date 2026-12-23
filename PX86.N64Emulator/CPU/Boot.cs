using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        // The key a CIC 6105 cartridge's boot code decrypts its next stage with: it XORs that
        // stage with these eight words of SP IMEM, then branches on RA's sign past the ciphertext.
        // Such a cartridge cannot start with any other values.
        private static readonly uint[] Cic6105Key =
        [
            0x3c0dbfc0, 0x8da807fc, 0x25ad07c0, 0x31080080,
            0x5500fffc, 0x3c0dbfc0, 0x8da80024, 0x3c0bb000
        ];

        // IPL1/IPL2 handoff to the cartridge's own IPL3. The PIF ROM is not
        // executed: its register setup and initial SP DMEM transfer occur here.
        public int BootCartridge()
        {
            if (runState == null || bus.cartridge.ROMSize < 0x1000)
                return HardwareUnavailable;

            Reset();
            ulong checksum = 0;
            uint* rom = (uint*)bus.ROMPtr;

            // IPL1 configures the cartridge bus from the first ROM word before
            // copying IPL3. Preserve that setup when entering IPL3 directly.
            bus.pi.Registers[5] = rom[0] & 0xff;
            bus.pi.Registers[6] = (rom[0] >> 8) & 0xff;
            bus.pi.Registers[7] = (rom[0] >> 16) & 0xf;
            bus.pi.Registers[8] = (rom[0] >> 20) & 3;

            for (int i = 0x40 / 4; i < 0x1000 / 4; i++)
                checksum += rom[i];

            byte seed = checksum switch
            {
                0x000000D6497E414BUL => 0x78, // CIC 6103
                0x0000011A49F60E96UL => 0x91, // CIC 6105
                0x000000D6D5BE5580UL => 0x85, // CIC 6106
                _ => 0x3F                     // CIC 6101/6102, standard handoff
            };

            // IPL2 places the cartridge CIC seed in PIF RAM before entering IPL3.
            // PIF RAM uses guest byte order even though its backing is native words.
            bus.pif.WriteRAM(0x24, 0);
            bus.pif.WriteRAM(0x25, 0);
            bus.pif.WriteRAM(0x26, seed);
            bus.pif.WriteRAM(0x27, 0x3f);

            // The cartridge loader stores big-endian ROM words in native
            // uint order, matching the SP DMEM instruction backing.
            for (int i = 0; i < 0x1000 / 4; i++)
                RAM.SP_DMEM[i] = rom[i];

            GPr[11].u64 = 0xffffffffa4000040UL; // t3: IPL3 entry
            GPr[20].u64 = bus.cartridge.Region switch
            {
                (byte)'D' or (byte)'F' or (byte)'I' or (byte)'P' or (byte)'S' or
                (byte)'U' or (byte)'X' or (byte)'Y' => 0UL,
                (byte)'B' => 2UL,
                _ => 1UL
            }; // s4: PAL / MPAL / NTSC
            GPr[22].u64 = seed;                  // s6: CIC challenge seed
            GPr[29].u64 = 0xffffffffa4001ff0UL; // sp
            GPr[31].u64 = 0xffffffffa4001550UL; // ra: the PIF boot's return into IMEM

            // SP IMEM as the console leaves it for the cartridge: the decryption key.
            for (int i = 0; i < Cic6105Key.Length; i++)
                RAM.SP_IMEM[i] = Cic6105Key[i];
            JITx86_RSP.InvalidateImemWrite(0, (uint)(Cic6105Key.Length * 4));

            CPr[Random] = 31;
            CPr[Status] = 0x34000000;
            CPr[PRId] = 0x00000b00;
            CPr[Config] = 0x7006e463;
            runState->GlobalIndex = 0xffffffffa4000040UL >> 2;
            runState->BranchPending = 0;
            runState->Linked = 0;
            *tlb.Mode = TLB.Kernel;
            tlb.Invalidate();
            InvalidateInstructionCache();
            LastError = string.Empty;
            return 0;
        }
    }
}
