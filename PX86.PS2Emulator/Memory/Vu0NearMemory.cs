using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.Memory
{
    // One reserved address range holding the VU0 register file and every table the emitted
    // code reads off it (RBP): they are all within a 32-bit displacement of each other
    // wherever the range lands. Process lifetime. Pages are committed as they are handed
    // out, at start-up only; nothing is ever given back.
    internal static unsafe class Vu0NearMemory
    {
        private const nuint RangeBytes = 256u << 20;
        // Below the registers: what the emitted code reads most, at one-byte displacements
        // (JITx86.Vu0Near* constants).
        private const int RegisterOffset = 0x100;

        private static readonly object allocationLock = new object();
        private static byte* range;
        private static nuint used;

        // The register file (VectorUnit_Registers), zeroed.
        internal static readonly uint* Registers =
            (uint*)((byte*)Alloc((nuint)(RegisterOffset + RAM.SIZE_CPU_REGISTERS_VU0)) + RegisterOffset);

        // Zeroed, 64-byte aligned.
        internal static void* Alloc(nuint size)
        {
            lock (allocationLock)
            {
                if (range == null)
                {
                    range = OperatingSystem.IsWindows()
                        ? (byte*)VirtualAlloc(null, RangeBytes, 0x2000, 0x01)                  // MEM_RESERVE, PAGE_NOACCESS
                        : (byte*)NativeMemory.AllocZeroed(RangeBytes);
                    if (range == null)
                        throw new OutOfMemoryException("No address range for the VU0 register file and its tables.");
                }
                size = (size + 63) & ~(nuint)63;
                if (size > RangeBytes - used)
                    throw new OutOfMemoryException("The VU0 table range is full.");
                byte* p = range + used;
                if (OperatingSystem.IsWindows() && VirtualAlloc(p, size, 0x1000, 0x04) == null) // MEM_COMMIT, PAGE_READWRITE
                    throw new OutOfMemoryException("VU0 table memory could not be committed.");
                used += size;
                return p;
            }
        }

        // The array's contents in this range.
        internal static ulong Copy<T>(T[] source) where T : unmanaged
        {
            T* p = (T*)Alloc((nuint)source.Length * (nuint)sizeof(T));
            source.CopyTo(new Span<T>(p, source.Length));
            return (ulong)p;
        }

        [DllImport("kernel32.dll")]
        private static extern void* VirtualAlloc(void* address, nuint size, uint type, uint protect);
    }
}
