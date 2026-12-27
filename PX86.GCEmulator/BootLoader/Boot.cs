using System.Buffers.Binary;
using PX86.GCEmulator.Memory;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator
{
    public sealed partial class DOL
    {
        public unsafe void Boot(Processor gekko, GCM? disc = null)
        {
            // Direct executable boot supplies the documented post-IPL memory
            // layout. It does not install host replacements for guest functions.
            // Disc-specific apploader execution is a separate full-boot path.
            if ((EntryPoint & 0x80000000) == 0)
                throw new InvalidDataException("Direct boot requires a DOL entry in the cached or uncached RAM view.");
            uint arenaHigh = 0x81800000;
            uint arenaLow = 0x80003100;
            byte[] fst = [];
            byte[] bi2 = [];
            uint fstAddress = 0;
            uint bi2Address = 0;
            if (disc != null && disc.FSTSize != 0)
            {
                if (disc.FSTMaxSize > RAM.SIZE_MAIN_RAM - 0x3100 || disc.FSTSize < 12)
                    throw new InvalidDataException("Disc FST does not fit in main RAM.");
                fstAddress = (RAM.SIZE_MAIN_RAM - disc.FSTMaxSize) & ~31u;
                if (fstAddress < 0x3100 + 0x2000)
                    throw new InvalidDataException("Disc FST and boot information exceed main RAM.");
                bi2Address = (fstAddress - 0x2000) & ~31u;
                bi2 = new byte[0x2000];
                disc.Read(0x440, bi2);
                fst = new byte[disc.FSTSize];
                disc.Read(disc.FSTOffset, fst);
                uint entries = BinaryPrimitives.ReadUInt32BigEndian(fst.AsSpan(8));
                if (fst[0] != 1 || entries == 0 || (ulong)entries * 12 > (ulong)fst.Length)
                    throw new InvalidDataException("Disc FST root is invalid.");
                for (int i = 0; i < 18; i++)
                    if (Sizes[i] != 0 && (ulong)(Addresses[i] & 0x3FFFFFFF) + Sizes[i] > bi2Address)
                        throw new InvalidDataException("Disc FST overlaps the executable.");
                if (BSSSize != 0 && (ulong)(BSSAddress & 0x3FFFFFFF) + BSSSize > bi2Address)
                    throw new InvalidDataException("Disc FST overlaps executable BSS.");
                arenaHigh = 0x80000000 | bi2Address;
            }
            for (int i = 0; i < 18; i++)
                if (Sizes[i] != 0)
                    arenaLow = Math.Max(arenaLow, 0x80000000 | ((Addresses[i] & 0x3FFFFFFF) + Sizes[i]));
            if (BSSSize != 0)
                arenaLow = Math.Max(arenaLow, 0x80000000 | ((BSSAddress & 0x3FFFFFFF) + BSSSize));
            arenaLow = (arenaLow + 31) & ~31u;
            if (arenaLow > arenaHigh)
                throw new InvalidDataException("The executable exceeds the boot arena.");

            gekko.Reset();
            HWController.HWController.Reset();
            new Span<uint>(RAM.MAIN_RAM, (int)RAM.SIZE_MAIN_RAM / 4).Clear();
            RAM.MarkGXMainRamWrite(0, RAM.SIZE_MAIN_RAM);
            // IBAT0/DBAT0 map the cached RAM view; DBAT1 maps the uncached
            // RAM and hardware window. Physical-table holes remain unmapped.
            gekko.SPr[528] = 0x80001FFF;
            gekko.SPr[529] = 0x00000002;
            gekko.SPr[530] = 0xC0001FFF;
            gekko.SPr[531] = 0x00000002;
            gekko.SPr[536] = 0x80001FFF;
            gekko.SPr[537] = 0x00000002;
            gekko.SPr[538] = 0xC0001FFF;
            gekko.SPr[539] = 0x0000002A;
            // Post-IPL direct boot: DBAT2 maps the lockable 16 KiB data
            // cache window; physical-page decode limits it to the real bank.
            gekko.SPr[540] = 0xE0001FFF;
            gekko.SPr[541] = 0xE0000002;
            *gekko.MSR = 0x00002032; // FP, IR, DR and recoverable interrupt.
            gekko.tlb.SelectDataMap();
            gekko.SPr[1008] = 0x0011C464; // HID0 post-IPL control value.
            gekko.SPr[1009] = 0x80000000; // HID1 clock configuration.
            gekko.SPr[920] = 0xE0000000;  // HID2 paired-single/quantized operations.
            gekko.GPr[1].u32 = arenaHigh - 16;
            // Low-memory OS parameters use the same numeric word backing as
            // Gekko stores. No host-endian block copies are used for guest data.
            RAM.MAIN_RAM[0x20 / 4] = 0x0D15EA5E;
            RAM.MAIN_RAM[0x24 / 4] = 1;
            RAM.MAIN_RAM[0x28 / 4] = RAM.SIZE_MAIN_RAM;
            RAM.MAIN_RAM[0x2C / 4] = 0x10000006;
            // No apploader arena override: the guest runtime chooses its linked
            // arena boundary, which also reserves its own stack. Section/BSS
            // ends alone are insufficient and can put that stack in the heap.
            RAM.MAIN_RAM[0x30 / 4] = 0;
            RAM.MAIN_RAM[0x34 / 4] = arenaHigh;
            RAM.MAIN_RAM[0x38 / 4] = fst.Length == 0 ? 0 : 0x80000000 | fstAddress;
            RAM.MAIN_RAM[0x3C / 4] = disc?.FSTMaxSize ?? 0;
            RAM.MAIN_RAM[0xF4 / 4] = bi2.Length == 0 ? 0 : 0x80000000 | bi2Address;
            RAM.MAIN_RAM[0xF0 / 4] = RAM.SIZE_MAIN_RAM;
            RAM.MAIN_RAM[0xF8 / 4] = 162000000;
            RAM.MAIN_RAM[0xFC / 4] = 486000000;
            if (disc != null)
            {
                HWController.DI.ResetStream(disc.Header[8] != 0);
                for (int i = 0; i < 8; i++)
                    RAM.MAIN_RAM[i] = BinaryPrimitives.ReadUInt32BigEndian(disc.Header.AsSpan(i * 4));
                for (int i = 0; i < bi2.Length / 4; i++)
                    RAM.MAIN_RAM[(bi2Address >> 2) + (uint)i] = BinaryPrimitives.ReadUInt32BigEndian(bi2.AsSpan(i * 4));
                for (int i = 0; i < fst.Length; i++)
                {
                    uint address = fstAddress + (uint)i;
                    RAM.MAIN_RAM[address >> 2] |= (uint)fst[i] << ((3 - (int)(address & 3)) * 8);
                }
            }
            Load(gekko);
        }
    }
}
