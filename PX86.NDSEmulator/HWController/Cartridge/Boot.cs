using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        public uint ChipID
        {
            get
            {
                if (ROMSize < 0x200) return uint.MaxValue;
                if (nandBase != 0) return nandBase == NANDEnd - 0x800000 ? 0x88017FECu : 0x88007FECu;
                int megabytes = Math.Max(1, (int)((0x20000UL << Math.Min(14, (int)ROM[0x14])) >> 20));
                return 0xC2u | ((uint)(megabytes <= 128 ? megabytes - 1 : 0x100 - Math.Max(1, megabytes / 256)) << 8);
            }
        }

        internal int CopyBootCode(uint source, byte* target, uint length, bool arm9)
        {
            fixed (byte* rom = ROM)
            {
                if (arm9 && source >= 0x4000 && source < 0x8000)
                {
                    if ((ulong)source + 0x800 > (ulong)ROMSize) return -2;
                    byte* area = stackalloc byte[0x800];
                    Buffer.MemoryCopy(rom + source, area, 0x800, 0x800);
                    uint* words = (uint*)area;
                    if (words[0] != 0xE7FFDEFF || words[1] != 0xE7FFDEFF)
                    {
                        InitializeKey(2);
                        Decrypt(ref words[0], ref words[1]);
                        InitializeKey(3);
                        for (int i = 0; i < 0x200; i += 2) Decrypt(ref words[i], ref words[i + 1]);
                        if (words[0] != 0x72636E65 || words[1] != 0x6A624F79) return -2;
                        words[0] = words[1] = 0xE7FFDEFF;
                    }
                    uint secureLength = Math.Min(length, 0x800u);
                    Buffer.MemoryCopy(area, target, (long)length, secureLength);
                    if (length > secureLength)
                        Buffer.MemoryCopy(rom + source + secureLength, target + secureLength, (long)(length - secureLength), length - secureLength);
                }
                else Buffer.MemoryCopy(rom + source, target, (long)length, length);
            }
            return 0;
        }

        internal void BootComplete(uint control)
        {
            // The BIOS handoff leaves the card in main-data mode. Both ends
            // of the serial link start at the same KEY2 stream position.
            phase = 2;
            AuxControl = 0xC000;
            ROMControl = (control & 0x7F7F7FFFu) | 0x20000000;
            ResetKEY2();
            key2Active = true;
            PrepareSecureArea();
            InitializeKey(2);
        }
    }
}
