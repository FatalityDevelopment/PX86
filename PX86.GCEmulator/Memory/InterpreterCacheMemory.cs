using System;
using System.Runtime.InteropServices;

namespace PX86.GCEmulator.Memory
{
    // The Gekko interpreter's caches live outside the unified block, in an allocation of their own
    // that exists only while the CPU interprets: a recompiled CPU never reserves them.
    // Fresh pages read as zero and take no RAM until the interpreter decodes into them.
    internal static unsafe class InterpreterCacheMemory
    {
        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000, PAGE_READWRITE = 0x04;

        [DllImport("kernel32", SetLastError = true)]
        private static extern void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protect);

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool VirtualFree(void* address, nuint size, uint freeType);

        internal static byte* Allocate(nuint bytes)
        {
            void* block = VirtualAlloc(null, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (block == null)
                throw new OutOfMemoryException("Unable to allocate " + bytes + " bytes of interpreter cache (error " +
                    Marshal.GetLastPInvokeError() + ").");
            return (byte*)block;
        }

        internal static void Free(byte* block)
        {
            if (block != null && !VirtualFree(block, 0, MEM_RELEASE))
                throw new InvalidOperationException("Unable to free interpreter cache (error " +
                    Marshal.GetLastPInvokeError() + ").");
        }
    }
}
