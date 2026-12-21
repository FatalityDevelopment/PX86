using System.Runtime.CompilerServices;

namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    public static unsafe partial class JITx86_ARM7
    {
        // ARM7 JIT-only native copy primitive. No temporary arrays or marshal buffers.
        internal static unsafe class NativeHelpers
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void Copy(void* destination, void* source, nuint bytes) =>
                Unsafe.CopyBlockUnaligned(destination, source, (uint)bytes);
        }
    }
}
