using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.Memory
{
    // The interpreters' caches live outside the unified block, in an allocation of their own
    // that exists only while that CPU interprets: a recompiled CPU never reserves them.
    // Fresh pages read as zero and take no RAM until the interpreter decodes into them.
    internal static unsafe class InterpreterCacheMemory
    {
        internal static byte* Allocate(nuint bytes)
        {
            nint block = SystemMemory.Allocate(bytes);
            if (block == 0)
                throw new OutOfMemoryException("Unable to allocate " + bytes + " bytes of interpreter cache (error " +
                    Marshal.GetLastPInvokeError() + ").");
            return (byte*)block;
        }

        internal static void Free(byte* block)
        {
            if (block != null && !SystemMemory.Free((nint)block))
                throw new InvalidOperationException("Unable to free interpreter cache (error " +
                    Marshal.GetLastPInvokeError() + ").");
        }
    }
}
