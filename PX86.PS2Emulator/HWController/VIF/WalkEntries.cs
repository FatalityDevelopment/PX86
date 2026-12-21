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
            instance.vif1.ProcessWord(word, slot);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1LatchPendingInterrupt(int stallBeforeRetainedInput) =>
            instance.vif1.LatchPendingInterrupt(stallBeforeRetainedInput != 0);

        // AppendDeferredPointer when live retained words have to move in front.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1Retain(uint* source, int slot, int count) =>
            instance.vif1.AppendDeferredPointer(source, slot, count);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif0Retain(uint* source, int slot, int count) =>
            instance.vif0.AppendDeferredPointer(source, slot, count);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif0ProcessWord(uint word, int slot, int wordsAfter) =>
            instance.vif0.ProcessWord(word, slot);

        // A FIFO qword the emitted FIFO store does not take (VU0 not on smartV2 for VIF0).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVifFifo128(int unit, uint* w)
        {
            if (unit == 0) instance.vif0.WriteFifo128(w[0], w[1], w[2], w[3]);
            else instance.vif1.WriteFifo128(w[0], w[1], w[2], w[3]);
        }

        // The emitted CheckQueue (VIFx86CheckQueue): a held command the parser's retry does
        // not own; the rest of the pass; the DMA resume / completion at its end.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1ProcessCommand(uint command) =>
            instance.vif1.ProcessCommand(command, retryHeldCommand: true);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif1CheckQueueCore() =>
            instance.vif1.CheckQueueCore(completeDma: true) ? 1 : 0;

        // An EE store to a VIF register before the native store routine exists.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVifWrite32(uint offset, uint value) => Write32(offset, value);

        // The VIF1 register store's managed switch (VU1 on its thread).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1WriteRegister(uint reg, uint value) =>
            instance.vif1.Write32(reg, value);

        // STAT.FDR to read: the GS image download's backlog, in qwords (the GS's query).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static uint NativeGsDownloadQwords() =>
            PX86.PS2Emulator.GS.PS2Vulkan.instance?.PendingImageDownloadQwords() ?? 0u;

        // ResumeDeferredInput from where the emitted resume handed back (or with VU1 on its thread).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1ResumeDeferred() =>
            instance.vif1.ResumeDeferredInputFromNative();

        // CheckQueueCore(completeDma: false) from where the emitted pass handed back.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVif1QueuePass() =>
            instance.vif1.CheckQueueCore(completeDma: false) ? 1 : 0;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1QueueResume(int source)
        {
            Dmac.ResumeVif(1);
        }

        // The emitted MPG's completion when its upload changed micro memory: what the last
        // payload word's ProcessPayloadWord runs (CompleteEeMicroUpload, CompleteUpload).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1MpgComplete(uint startWord, uint wordCount)
        {
            CompleteEeMicroUpload();
            PX86.PS2Emulator.VU.VU1.VU1 vu = LinkedVu1;
            if (vu?.CodeMem != null)
                GetVu1MicroProgramCache(vu).CompleteUpload(vu.CodeMem, startWord, wordCount);
        }
        internal static readonly nint NativeVif1MpgCompleteEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, void>)&NativeVif1MpgComplete;

        // The same completion for an MPG the parser ran for a managed caller, which called
        // it without a GC transition: [0] set, [1] the first word, [2] the words. The parser
        // returns right after such an MPG and the caller runs this before anything else.
        internal static readonly uint* PendingMpgCompletion = (uint*)NativeMemory.AllocZeroed(16);

        // [0] 1: VIF1's upload (VU1), 2: VIF0's (VU0).
        internal static void CompletePendingMpg()
        {
            uint unit = PendingMpgCompletion[0];
            PendingMpgCompletion[0] = 0;
            CompleteEeMicroUpload();
            if (unit == 2)
            {
                PX86.PS2Emulator.VU.VU0.VU0 vu0 = linkedVu0;
                if (vu0?.CodeMem != null)
                    GetVu0MicroProgramCache(vu0).CompleteUpload(vu0.CodeMem, PendingMpgCompletion[1], PendingMpgCompletion[2]);
                return;
            }
            PX86.PS2Emulator.VU.VU1.VU1 vu = LinkedVu1;
            if (vu?.CodeMem != null)
                GetVu1MicroProgramCache(vu).CompleteUpload(vu.CodeMem, PendingMpgCompletion[1], PendingMpgCompletion[2]);
        }

        // VIF0's emitted MPG completion when its upload changed VU0 micro memory.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif0MpgComplete(uint startWord, uint wordCount)
        {
            CompleteEeMicroUpload();
            PX86.PS2Emulator.VU.VU0.VU0 vu0 = linkedVu0;
            if (vu0?.CodeMem != null)
                GetVu0MicroProgramCache(vu0).CompleteUpload(vu0.CodeMem, startWord, wordCount);
        }
        internal static readonly nint NativeVif0MpgCompleteEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, void>)&NativeVif0MpgComplete;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVif1CompleteDma() => Dmac.CompleteDMA(1);

        internal static readonly nint NativeVif1ProcessCommandEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, void>)&NativeVif1ProcessCommand;
        internal static readonly nint NativeVifWrite32Entry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, void>)&NativeVifWrite32;
        internal static readonly nint NativeVif1WriteRegisterEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, void>)&NativeVif1WriteRegister;
        internal static readonly nint NativeGsDownloadQwordsEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint>)&NativeGsDownloadQwords;
        internal static readonly nint NativeVif1ResumeDeferredEntry =
            (nint)(delegate* unmanaged[Cdecl]<void>)&NativeVif1ResumeDeferred;
        internal static readonly nint NativeVif1QueuePassEntry =
            (nint)(delegate* unmanaged[Cdecl]<int>)&NativeVif1QueuePass;
        internal static readonly nint NativeVif1CheckQueueCoreEntry =
            (nint)(delegate* unmanaged[Cdecl]<int>)&NativeVif1CheckQueueCore;
        internal static readonly nint NativeVif1QueueResumeEntry =
            (nint)(delegate* unmanaged[Cdecl]<int, void>)&NativeVif1QueueResume;
        internal static readonly nint NativeVif1CompleteDmaEntry =
            (nint)(delegate* unmanaged[Cdecl]<void>)&NativeVif1CompleteDma;

        // VIF1's emitted CheckQueue (VIFx86CheckQueue), published by VIFx86.Initialize.
        internal static delegate* unmanaged<int> Vif1CheckQueueX86;
        internal static delegate* unmanaged<int> Vif0CheckQueueX86;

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
        internal static readonly nint NativeVif0RetainEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint*, int, int, void>)&NativeVif0Retain;
        internal static readonly nint NativeVif0ProcessWordEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint, int, int, void>)&NativeVif0ProcessWord;
        internal static readonly nint NativeVifFifo128Entry =
            (nint)(delegate* unmanaged[Cdecl]<int, uint*, void>)&NativeVifFifo128;
        internal static readonly nint NativeVif1RetainEntry =
            (nint)(delegate* unmanaged[Cdecl]<uint*, int, int, void>)&NativeVif1Retain;
    }
}
