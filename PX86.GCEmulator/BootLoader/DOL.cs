using System.Buffers.Binary;
using PX86.GCEmulator.Memory;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator
{
    public sealed partial class DOL
    {
        // DOL contains seven text and eleven data sections, followed by a BSS
        // descriptor and entry address. Every header field is big-endian.
        private readonly byte[] data;
        private readonly uint[] Offsets = new uint[18];
        internal readonly uint[] Addresses = new uint[18];
        internal readonly uint[] Sizes = new uint[18];
        public readonly uint BSSAddress;
        public readonly uint BSSSize;
        public readonly uint EntryPoint;

        public DOL(byte[] bytes)
        {
            if (bytes.Length < 0x100)
                throw new InvalidDataException("The DOL header is truncated.");
            // Own the validated bytes; callers cannot change the image after validation.
            data = (byte[])bytes.Clone();
            BSSAddress = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0xD8));
            BSSSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0xDC));
            EntryPoint = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0xE0));
            bool executableEntry = false;
            for (int i = 0; i < 18; i++)
            {
                Offsets[i] = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i * 4));
                Addresses[i] = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0x48 + i * 4));
                Sizes[i] = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0x90 + i * 4));
                if (Sizes[i] == 0)
                    continue;
                uint address = Addresses[i];
                uint physical = address & 0x3FFFFFFF;
                if ((address >> 30) == 1 || physical >= RAM.SIZE_MAIN_RAM ||
                    Sizes[i] > RAM.SIZE_MAIN_RAM - physical || Offsets[i] < 0x100 ||
                    (ulong)Offsets[i] + Sizes[i] > (ulong)data.Length)
                    throw new InvalidDataException($"DOL section {i} exceeds the image or main RAM.");
                for (int previous = 0; previous < i; previous++)
                {
                    uint start = Addresses[previous] & 0x3FFFFFFF;
                    if (Sizes[previous] != 0 && physical < start + Sizes[previous] && start < physical + Sizes[i])
                        throw new InvalidDataException("DOL load sections overlap in main RAM.");
                }
                if (i < 7 && EntryPoint >= address && (ulong)EntryPoint + 4 <= (ulong)address + Sizes[i])
                    executableEntry = true;
            }
            uint bss = BSSAddress & 0x3FFFFFFF;
            if (BSSSize != 0 && ((BSSAddress >> 30) == 1 || bss >= RAM.SIZE_MAIN_RAM || BSSSize > RAM.SIZE_MAIN_RAM - bss))
                throw new InvalidDataException("DOL BSS exceeds main RAM.");
            if (!executableEntry || (EntryPoint & 3) != 0)
                throw new InvalidDataException("DOL entry is not an aligned instruction in a text section.");
        }

        // Whether main RAM holds it now: the instructions at its entry are its own.
        internal unsafe bool Loaded()
        {
            for (int i = 0; i < 7; i++)
            {
                uint into = EntryPoint - Addresses[i];
                if (Sizes[i] == 0 || into >= Sizes[i]) continue;
                for (uint at = into; at < Math.Min(into + 32, Sizes[i] - 3); at += 4)
                    if (RAM.MAIN_RAM[((Addresses[i] + at) & 0x3FFFFFFF) >> 2] != BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)(Offsets[i] + at)))) return false;
                return true;
            }
            return false;
        }

        public unsafe void Load(Processor gekko)
        {
            // BSS can enclose initialized sections in some link layouts. Clear it
            // first, then install the file-backed bytes without erasing them.
            uint bss = BSSAddress & 0x3FFFFFFF;
            for (uint i = 0; i < BSSSize; i++)
            {
                uint address = bss + i;
                int shift = (3 - (int)(address & 3)) * 8;
                RAM.MAIN_RAM[address >> 2] &= ~(0xFFu << shift);
            }
            for (int section = 0; section < 18; section++)
            {
                uint start = Addresses[section] & 0x3FFFFFFF;
                uint size = Sizes[section];
                if (size == 0)
                    continue;
                for (uint i = 0; i < size; i++)
                {
                    uint address = start + i;
                    int shift = (3 - (int)(address & 3)) * 8;
                    ref uint word = ref RAM.MAIN_RAM[address >> 2];
                    word = (word & ~(0xFFu << shift)) | ((uint)data[Offsets[section] + i] << shift);
                }
            }
            gekko.runState->ClearReservation();
            gekko.runState->MappingValid = false;
            gekko.runState->GlobalIndex = (EntryPoint - gekko.runState->BaseAddress) >> 2;
        }
    }
}
