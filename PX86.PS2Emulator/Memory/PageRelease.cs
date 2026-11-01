using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.Memory
{
    /// <summary>
    /// Clears a large table by handing its pages back to Windows instead of writing zeros
    /// into them. A page written with zeros stays in the working set for the life of the
    /// process, so every run that touched a new part of a fixed table (the JIT caches, the
    /// GIF rings, the upload pool) left it resident after Stop -- memory only ever grew.
    /// A decommitted-and-recommitted page reads as zero and takes no RAM until it is
    /// written again.
    ///
    /// Only for element types with no GC references: the collector never reads the
    /// contents of such an array, so for the instant the interior pages are decommitted
    /// nothing but this thread can look at them. The array's header page (and any partial
    /// first/last page) is zeroed in place and never decommitted.
    /// </summary>
    internal static unsafe class PageRelease
    {
        private const nuint PageSize = 4096;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_DECOMMIT = 0x4000;
        private const uint PAGE_READWRITE = 0x04;

        [DllImport("kernel32", ExactSpelling = true)]
        private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocationType, uint protect);

        [DllImport("kernel32", ExactSpelling = true)]
        private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint freeType);

        private static readonly bool Windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public static void Clear<T>(T[] array) where T : unmanaged
        {
            if (array == null || array.Length == 0)
                return;
            fixed (T* p = array)
                Clear(p, (nuint)array.Length * (nuint)sizeof(T));
        }

        public static void Clear(void* start, nuint bytes)
        {
            nuint first = (nuint)start;
            nuint end = first + bytes;
            nuint pagesStart = (first + PageSize - 1) & ~(PageSize - 1);
            nuint pagesEnd = end & ~(PageSize - 1);
            if (!Windows || pagesEnd <= pagesStart)
            {
                NativeMemory.Clear(start, bytes);
                return;
            }

            NativeMemory.Clear(start, pagesStart - first);
            NativeMemory.Clear((void*)pagesEnd, end - pagesEnd);
            nuint length = pagesEnd - pagesStart;
            if (!VirtualFree((IntPtr)(void*)pagesStart, (UIntPtr)(ulong)length, MEM_DECOMMIT) ||
                VirtualAlloc((IntPtr)(void*)pagesStart, (UIntPtr)(ulong)length, MEM_COMMIT, PAGE_READWRITE) != (IntPtr)(void*)pagesStart)
                throw new InvalidOperationException($"PageRelease: could not recommit 0x{(ulong)length:X} bytes at 0x{(ulong)pagesStart:X}.");
        }
    }
}
