using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal sealed unsafe partial class Vif
    {
        // The managed code the emitted VIF1 MFIFO walk (VIFx86Walk) calls, each at the point
        // the managed walk runs it, with the unit state exactly as the managed walk has it
        // there.

        // The whole VifUnit.DmaTransfer: a transfer the direct path does not take.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif1DmaTransfer(uint madr, uint qwc, uint chcr) =>
            instance.vif1.DmaTransfer(madr, qwc, chcr) ? 1 : 0;

        // The whole VifUnit.DmaTransferWords: TTE words behind retained input or an open command.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif1DmaTransferWords(uint w0, uint w1, uint tagAddr) =>
            instance.vif1.DmaTransferWords(w0, w1, tagAddr) ? 1 : 0;

        // DirectLoop on from wordIndex, then DmaTransfer's tail (qwc is totalWords / 4).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif1ContinueDirectTransfer(uint* source, int scratch, uint byteOffset, int startSlot,
            int totalWords, int wordIndex) =>
            instance.vif1.ContinueDirectTransfer(source, scratch != 0, byteOffset, startSlot, totalWords, wordIndex,
                (uint)(totalWords >> 2)) ? 1 : 0;

        // DmaTransferWords' CheckQueueCore pass on over its remaining words, then its tail.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif1ContinueTransferWords(int remainingWords) =>
            instance.vif1.ContinueTransferWords(remainingWords) ? 1 : 0;

        // ProcessWord for a word the parser stopped at; wordsAfter >= 0 from DirectLoop.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1ProcessWord(uint word, int slot, int wordsAfter)
        {
            if (wordsAfter >= 0) Diagnostics.VifParserStop(word, wordsAfter); // DIAG
            instance.vif1.ProcessWord(word, slot);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1LatchPendingInterrupt(int stallBeforeRetainedInput) =>
            instance.vif1.LatchPendingInterrupt(stallBeforeRetainedInput != 0);

        // AppendDeferredPointer when live retained words have to move in front.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1Retain(uint* source, int slot, int count) =>
            instance.vif1.AppendDeferredPointer(source, slot, count);

        // The emitted CheckQueue (VIFx86CheckQueue): a held command the parser's retry does
        // not own; the rest of the pass; the DMA resume / completion at its end.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1ProcessCommand(uint command) =>
            instance.vif1.ProcessCommand(command, retryHeldCommand: true);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif1CheckQueueCore() =>
            instance.vif1.CheckQueueCore(completeDma: true) ? 1 : 0;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1QueueResume(int source)
        {
            Diagnostics.Vif1ResumeSource = source; // DIAG
            Dmac.ResumeVif(1);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1CompleteDma() => Dmac.CompleteDMA(1);

        internal static readonly nint NativeVif1ProcessCommandEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, void>)&NativeVif1ProcessCommand;
        internal static readonly nint NativeVif1CheckQueueCoreEntry =
            (nint)(delegate* unmanaged[Cdecl]<int>)&NativeVif1CheckQueueCore;
        internal static readonly nint NativeVif1QueueResumeEntry =
            (nint)(delegate* unmanaged[Cdecl]<int, void>)&NativeVif1QueueResume;
        internal static readonly nint NativeVif1CompleteDmaEntry =
            (nint)(delegate* unmanaged[Cdecl]<void>)&NativeVif1CompleteDma;

        // VIF1's emitted CheckQueue (VIFx86CheckQueue), published by VIFx86.Initialize.
        internal static delegate* unmanaged<int> Vif1CheckQueueX86;

        internal static readonly nint NativeVif1DmaTransferEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, uint, int>)&NativeVif1DmaTransfer;
        internal static readonly nint NativeVif1DmaTransferWordsEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, uint, int>)&NativeVif1DmaTransferWords;
        internal static readonly nint NativeVif1ContinueDirectTransferEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint*, int, uint, int, int, int, int>)&NativeVif1ContinueDirectTransfer;
        internal static readonly nint NativeVif1ContinueTransferWordsEntry =
            (nint)(delegate* unmanaged[Cdecl]<int, int>)&NativeVif1ContinueTransferWords;
        internal static readonly nint NativeVif1ProcessWordEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, int, int, void>)&NativeVif1ProcessWord;
        internal static readonly nint NativeVif1LatchPendingInterruptEntry =
            (nint)(delegate* unmanaged[Cdecl]<int, void>)&NativeVif1LatchPendingInterrupt;
        internal static readonly nint NativeVif1RetainEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint*, int, int, void>)&NativeVif1Retain;
    }
}
