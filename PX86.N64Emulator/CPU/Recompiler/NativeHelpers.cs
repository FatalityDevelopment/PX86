using System;
using System.Runtime.CompilerServices;

namespace PX86.N64Emulator
{
    public static unsafe partial class JITx86_VR4300
    {
        // VR4300 JIT-only native copy primitive. No temporary arrays or marshal buffers.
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

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void Copy(void* destination, void* source, nuint bytes) =>
                Unsafe.CopyBlockUnaligned(destination, source, (uint)bytes);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void Copy(IntPtr destination, byte[] source)
            {
                if (source == null || source.Length == 0)
                    return;
                fixed (byte* src = source)
                    Unsafe.CopyBlockUnaligned((void*)destination, src, (uint)source.Length);
            }
        }
    }
}
