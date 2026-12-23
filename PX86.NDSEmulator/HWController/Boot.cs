using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class HWController
    {
        // Cold-start only, after Reset. No address interception in either CPU.
        public unsafe int BootCartridge()
        {
            if (cartridge.ROMSize < 0x200 || firmware.Data.Length < 0x200)
            {
                LastError = "Nintendo DS Fast Boot requires a cartridge and firmware.";
                return -2;
            }
            byte* ram = RAM.MainRAM, wram = RAM.SharedWRAM, privateRAM = RAM.ARM7_WRAM;
            byte* r9 = RAM.ARM9_HW_REGS, r7 = RAM.ARM7_HW_REGS;
            fixed (byte* rom = cartridge.ROM)
            {
                uint* arm9Header = (uint*)(rom + 0x20);
                uint* arm7Header = (uint*)(rom + 0x30);
                uint source9 = arm9Header[0], entry9 = arm9Header[1], dest9 = arm9Header[2], size9 = arm9Header[3];
                uint source7 = arm7Header[0], entry7 = arm7Header[1], dest7 = arm7Header[2], size7 = arm7Header[3];
                if (!ValidBootSegment(source9, entry9, dest9, size9) || !ValidBootSegment(source7, entry7, dest7, size7))
                {
                    LastError = $"Nintendo DS Fast Boot invalid ROM header: ARM9 {source9:X8}/{entry9:X8}/{dest9:X8}/{size9:X8}, ARM7 {source7:X8}/{entry7:X8}/{dest7:X8}/{size7:X8}.";
                    return -2;
                }
                // The ARM9 binary is in main RAM. ARM7 may use shared/main/private WRAM.
                if (dest9 < 0x02000000 || (ulong)dest9 + size9 > 0x023BFE00 ||
                    !((dest7 >= 0x02000000 && (ulong)dest7 + size7 <= 0x023BFE00) ||
                      (dest7 >= 0x037F8000 && (ulong)dest7 + size7 <= 0x03807E00)))
                {
                    LastError = "Nintendo DS Fast Boot executable destination is outside boot RAM.";
                    return -2;
                }
                if (cartridge.CopyBootCode(source9, ram + dest9 - 0x02000000, size9, true) < 0)
                {
                    LastError = PX86.Menus.ConsoleSettings.NintendoDS.UseBIOS
                        ? $"Nintendo DS Fast Boot ARM9 secure-area decryption failed at ROM {source9:X8}."
                        : "This game dump is encrypted, and the key is in the console's ARM7 BIOS. Turn on Use BIOS in the Nintendo DS settings and select the files, or use a decrypted dump.";
                    return -2;
                }
                if (dest7 < 0x03800000 && dest7 >= 0x037F8000)
                {
                    uint sharedLength = Math.Min(size7, 0x03800000u - dest7);
                    Buffer.MemoryCopy(rom + source7, wram + dest7 - 0x037F8000, (long)sharedLength, sharedLength);
                    if (size7 > sharedLength)
                        Buffer.MemoryCopy(rom + source7 + sharedLength, privateRAM, (long)(size7 - sharedLength), size7 - sharedLength);
                }
                else
                {
                    byte* target = dest7 >= 0x03800000 ? privateRAM + dest7 - 0x03800000 : ram + dest7 - 0x02000000;
                    Buffer.MemoryCopy(rom + source7, target, (long)size7, size7);
                }
                // Firmware handoff records in the top main-RAM mirror (027FFxxx).
                byte* setup = ram + 0x3FF800;
                Buffer.MemoryCopy(rom, setup + 0x600, 0x180, 0x170);
                uint chip = cartridge.ChipID;
                for (int offset = 0; offset <= 0x400; offset += 0x400)
                {
                    *(uint*)(setup + offset) = *(uint*)(setup + offset + 4) = chip;
                    *(ushort*)(setup + offset + 8) = *(ushort*)(rom + 0x15E);
                    *(ushort*)(setup + offset + 10) = *(ushort*)(rom + 0x6C);
                }
                *(ushort*)(setup + 0x10) = 0xFFFF;
                *(ushort*)(setup + 0x50) = *(ushort*)(setup + 0x410) = 0x5835;
                *(ushort*)(setup + 0x430) = 0xFFFF;
                *(ushort*)(setup + 0x440) = 1;
                *(uint*)(setup + 0x60) = dest7;
                *(uint*)(setup + 0x80) = 7;
                *(uint*)(setup + 0x84) = 6;
                firmware.CopyBootSettings(setup);

                // Establish the bus ownership before applying ARM9 TCM overlays.
                arm9.tlb.TLB_Write(0x04000247, 8, 3);
                arm9.tlb.TLB_Write(0x04000204, 16, 0xE880);
                arm7.tlb.TLB_Write(0x04000204, 16, 0);
                arm9.tlb.TLB_Write(0x04000304, 16, 0x820F);
                arm7.tlb.TLB_Write(0x04000304, 16, 1);
                arm7.tlb.TLB_Write(0x04000134, 16, 0x8000);
                arm7.spu.Write(0x504, 0x200, 0xFFFF);
                *(ushort*)(r7 + 0x206) = 0x30;
                *(ushort*)(r7 + 0x308) = 0x1204;
                r9[0x300] = r7[0x300] = 1;
                cartridge.BootComplete(*(uint*)(rom + 0x60));
                arm9.Boot(entry9);
                arm7.Boot(entry7);
            }
            return 0;
        }

        private bool ValidBootSegment(uint source, uint entry, uint destination, uint length)
        {
            uint pc = entry & ~1u;
            return source >= 0x200 && length != 0 && (ulong)source + length <= (ulong)cartridge.ROMSize &&
                (destination & 3) == 0 && ((entry & 1) != 0 || (entry & 3) == 0) &&
                pc >= destination && (ulong)pc + ((entry & 1) != 0 ? 2u : 4u) <= (ulong)destination + length;
        }
    }
}
