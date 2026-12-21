using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal sealed unsafe partial class Vif
    {
        // The managed code the emitted VIF0 walk and CheckQueue call: VIF1's entries
        // (WalkEntries.cs) for unit 0.

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif0DmaTransfer(uint madr, uint qwc, uint chcr) =>
            instance.vif0.DmaTransfer(madr, qwc, chcr) ? 1 : 0;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif0DmaTransferWords(uint w0, uint w1, uint tagAddr) =>
            instance.vif0.DmaTransferWords(w0, w1, tagAddr) ? 1 : 0;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif0ContinueDirectTransfer(uint* source, int scratch, uint byteOffset, int startSlot,
            int totalWords, int wordIndex) =>
            instance.vif0.ContinueDirectTransfer(source, scratch != 0, byteOffset, startSlot, totalWords, wordIndex,
                (uint)(totalWords >> 2)) ? 1 : 0;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif0ContinueTransferWords(int remainingWords) =>
            instance.vif0.ContinueTransferWords(remainingWords) ? 1 : 0;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif0ProcessCommand(uint command) =>
            instance.vif0.ProcessCommand(command, retryHeldCommand: true);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif0CheckQueueCore() =>
            instance.vif0.CheckQueueCore(completeDma: true) ? 1 : 0;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif0QueuePass() =>
            instance.vif0.CheckQueueCore(completeDma: false) ? 1 : 0;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif0ResumeDeferred() =>
            instance.vif0.ResumeDeferredInputFromNative();

        internal static readonly nint NativeVif0DmaTransferEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, uint, int>)&NativeVif0DmaTransfer;
        internal static readonly nint NativeVif0DmaTransferWordsEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, uint, int>)&NativeVif0DmaTransferWords;
        internal static readonly nint NativeVif0ContinueDirectTransferEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint*, int, uint, int, int, int, int>)&NativeVif0ContinueDirectTransfer;
        internal static readonly nint NativeVif0ContinueTransferWordsEntry =
            (nint)(delegate* unmanaged[Cdecl]<int, int>)&NativeVif0ContinueTransferWords;
        internal static readonly nint NativeVif0ProcessCommandEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, void>)&NativeVif0ProcessCommand;
        internal static readonly nint NativeVif0CheckQueueCoreEntry =
            (nint)(delegate* unmanaged[Cdecl]<int>)&NativeVif0CheckQueueCore;
        internal static readonly nint NativeVif0QueuePassEntry =
            (nint)(delegate* unmanaged[Cdecl]<int>)&NativeVif0QueuePass;
        internal static readonly nint NativeVif0ResumeDeferredEntry =
            (nint)(delegate* unmanaged[Cdecl]<void>)&NativeVif0ResumeDeferred;
    }
}
