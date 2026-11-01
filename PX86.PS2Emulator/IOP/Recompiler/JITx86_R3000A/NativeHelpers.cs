using System;
using System.Runtime.CompilerServices;

namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        // IOP JIT-only native copy primitive. No temporary arrays or marshal buffers.
        // Intrinsic cpblk lowers to the runtime's optimized native memcpy path.
        internal static unsafe class NativeHelpers
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void Copy(byte[] source, void* destination, int bytes)
            {
                if (source == null || bytes < 0 || bytes > source.Length)
                    throw new ArgumentOutOfRangeException(nameof(bytes));
                if (bytes == 0)
                    return;
                fixed (byte* src = source)
                    Unsafe.CopyBlockUnaligned(destination, src, (uint)bytes);
            }
        }
    }
}
