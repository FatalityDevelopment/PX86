using PX86;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        public static bool EnableTraceLog;
        public static string TraceLogPath = Path.Combine("dumps", "JITx86_vu1_trace.txt");

        public static long XgkickExits { get; private set; }

        // ====================================================================
        //  The four calls the chain makes into managed code.
        //
        //  RunX86Chain is the run. It decides its own control flow and returns the
        //  cycles it retired; these are only the work that was never the VU's --
        //  VU0's pending control word on the way in, and VIF's stop notification,
        //  the GIF hand-off and INTC on the way out. None of them sits on a pair's
        //  path: a pair block never calls managed code.
        // ====================================================================

        // CTC2 from VU0 (FBRST 0x200 / CMSAR1) since the last run, applied before the
        // first pair issues -- the same thing the interpreter's Run does first.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeApplyVu0Control()
        {
            // CMSAR1 starts through VIF, which is owned by the EE thread.
            if (!VU1.OnVuWorkerThread)
                _vu.ApplyPendingVu0Control();
        }

        // E bit retired: flush the pipelines, drop VPU_STAT's busy bit and tell VIF
        // the microprogram is done.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeFinishProgram()
        {
            _vu.FinishNativeProgram();
        }

        // Arms a kick the chain just executed, or pays out a qword of one already in
        // flight. Returns 0 when the run ends here: either the GIF would not take the
        // qword, which is where the interpreter breaks out of its own loop, or the
        // program stopped while the packet was being flushed.
        /// <summary>
        /// Arms the transfer an XGKICK pair recorded. One call per XGKICK
        /// instruction: the emitted drain does every qword of it itself.
        /// </summary>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeXgkickArm() => _vu.ArmNativeXgkick();

        /// <summary>
        /// Hands a batch to the GIF. <paramref name="source"/> is what the emitted drain
        /// points it at: VU1 data memory itself when nothing was withheld ahead of this
        /// chunk, or the staging buffer when a withheld prefix is going out with it. The
        /// GIF reads the qwords in place during this call, before VU1 runs on.
        /// </summary>

        // What the chains' ManagedXgkickPublish slot holds: the GIF's emitted PATH1 publish
        // once it is built, which hands back to NativeXgkickPublish for what it does not
        // take, and NativeXgkickPublish itself until then.
        private static long XgkickPublishEntry =>
            xgkickPublishNative != 0 ? xgkickPublishNative : (long)(delegate* unmanaged[Cdecl]<int, ulong*, void>)&NativeXgkickPublish;
        private static long xgkickPublishNative;

        // The GIF built its publish: chains built from here on take it, and the routine
        // tables of the chains already built are repointed.
        internal static void InstallXgkickPublish(long entry)
        {
            xgkickPublishNative = entry;
            long slot = XgkickPublishEntry;
            if (RoutineTable != IntPtr.Zero)
                *(long*)(RoutineTable + Routine.ManagedXgkickPublish) = slot;
            if (SmartRoutineTable != IntPtr.Zero)
                *(long*)(SmartRoutineTable + Routine.ManagedXgkickPublish) = slot;
            if (SmartV2RoutineTable != IntPtr.Zero)
                *(long*)(SmartV2RoutineTable + Routine.ManagedXgkickPublish) = slot;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void NativeXgkickPublish(int qwords, ulong* source)
        {
            PX86.PS2Emulator.HWController.Gif gif = PX86.PS2Emulator.HWController.Gif.instance;
            if (gif == null || qwords <= 0)
                return;

            VU1.RuntimeState* state = _vu.runState;
            bool endsTransfer = state->XgkickEndPacket != 0 &&
                state->XgkickQwordsRemaining == state->XgkickTransferable;

            // GIF's producer-end cleanup checks XgkickActive. The native emitter
            // clears XgkickEnabled only AFTER this callback returns, so at the final
            // publication tell GIF that this XGKICK has ended before it can drain the
            // final qwords and inspect PATH1's incomplete tag state.
            if (endsTransfer)
                state->XgkickEnabled = 0;

            Diagnostics.Emu.XgkickPublishes++; // DIAG
            Diagnostics.Emu.XgkickPublishQwords += qwords; // DIAG
            gif.XgkickPath1Staged(source, qwords, state->XgkickCountPending != 0);
            state->XgkickCountPending = 0;

            if (endsTransfer)
                gif.EndPath1XgkickTransfer();
        }

        // The emitted PATH1 publish (GIFx86Path1) hands a batch back here at a run
        // boundary it does not take natively. It has already done what NativeXgkickPublish
        // does before XgkickPath1Staged and that method's own prologue; this is the rest.
        // flags: 1 = a qword was processed, 2 = the transfer ends with this batch,
        // 4 = the idle tag step is still to do.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void NativeXgkickPublishResume(int qwords, ulong* source, int consumed, int flags)
        {
            PX86.PS2Emulator.HWController.Gif gif = PX86.PS2Emulator.HWController.Gif.instance;
            Diagnostics.Emu.XgkickPublishes++; // DIAG
            Diagnostics.Emu.XgkickPublishQwords += qwords; // DIAG
            Diagnostics.Emu.XgkickNativeHandovers++; // DIAG
            gif.ContinueStagedPath1(source, qwords, consumed, (flags & 1) != 0, (flags & 4) != 0);
            _vu.runState->XgkickCountPending = 0;
            if ((flags & 2) != 0)
                gif.EndPath1XgkickTransfer();
        }

        // The emitted publish took the whole batch and ran the tail; what is left needs
        // managed code: a FINISH/PATH3 completion interrupt, the VIF1 wake-up, or the
        // end of the transfer retiring PATH1. flags as for NativeXgkickPublishResume.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void NativeXgkickPublishFinish(int flags)
        {
            PX86.PS2Emulator.HWController.Gif gif = PX86.PS2Emulator.HWController.Gif.instance;
            gif.FinishStagedPath1((flags & 1) != 0);
            _vu.runState->XgkickCountPending = 0;
            if ((flags & 2) != 0)
                gif.EndPath1XgkickTransfer();
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeXgkick()
        {
            XgkickExits++;
            return _vu.DrainNativeXgkick() && _vu.Running ? 1 : 0;
        }

        // T or D bit armed by FBRST. The chain has already stopped the program.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeRaiseInterrupt()
        {
            _vu.RaiseNativeInterrupt();
        }
    }
}
