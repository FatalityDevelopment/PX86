using System;
using System.Runtime.InteropServices;

namespace PX86
{
    public static unsafe partial class UnifiedMemory
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void* VirtualAlloc(void* address, nuint size, uint type, uint protect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFree(void* address, nuint size, uint type);

        // Once, after every console registered and before the first one initializes.
        public static void Allocate()
        {
            if (address != null || Size == 0) return;
            address = (byte*)VirtualAlloc(null, Size, 0x3000, 0x04); // MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE
            if (address == null)
                throw new OutOfMemoryException("Unable to allocate " + Size + " bytes of unified memory (error " +
                    Marshal.GetLastPInvokeError() + ").");
            committed = true;
        }

        // Makes part of the block (whole pages) usable while its console runs, keeping what is in it.
        public static void Commit(nuint start, nuint bytes)
        {
            lock (PageLock)
                if (!committed && VirtualAlloc(Base + start, bytes, 0x1000, 0x04) == null) // MEM_COMMIT, PAGE_READWRITE
                    throw new OutOfMemoryException("Unable to commit " + bytes + " bytes of unified memory (error " +
                        Marshal.GetLastPInvokeError() + ").");
        }

        private static void Commit(nuint bytes)
        {
            nuint kept = KeptBytes;
            if (bytes > kept && VirtualAlloc(address + kept, bytes - kept, 0x1000, 0x04) == null) // MEM_COMMIT, PAGE_READWRITE
                throw new OutOfMemoryException("Unable to commit " + bytes + " bytes of unified memory (error " +
                    Marshal.GetLastPInvokeError() + ").");
            committed = bytes >= Size;
        }

        private static void Decommit()
        {
            nuint kept = KeptBytes;
            if (Size > kept && !VirtualFree(address + kept, Size - kept, 0x4000)) // MEM_DECOMMIT
                throw new InvalidOperationException("Unable to release unified memory (error " +
                    Marshal.GetLastPInvokeError() + ").");
            committed = false;
        }
    }
}
