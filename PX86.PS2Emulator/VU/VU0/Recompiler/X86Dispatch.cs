using PX86;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_JITx86
    {
        public static bool EnableTraceLog;
        public static string TraceLogPath = Path.Combine("dumps", "JITx86_vu0_trace.txt");

        // ====================================================================
        //  The two calls the chain makes into managed code.
        //
        //  RunX86Chain is the run. It decides its own control flow and returns the
        //  cycles it retired; these are only the work that was never the VU's --
        //  VIF's stop notification and INTC. Neither sits on a pair's path: a pair
        //  block never calls managed code. VU0 has no PATH1, so unlike VU1 there is
        //  no GIF hand-off among them.
        // ====================================================================

        // E bit retired: flush the pipelines, drop VPU_STAT's busy bit, tell VIF the
        // microprogram is done and clear the branch state the next start must not see.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeFinishProgram()
        {
            _vu.FinishNativeProgram();
        }

        // T or D bit armed by FBRST. The chain has already stopped the program.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeRaiseInterrupt()
        {
            _vu.RaiseNativeInterrupt();
        }

        // The same two terminals, for smartV2's chain (VU0_V2), which ends a program the
        // same way.
        internal static readonly IntPtr NativeFinishProgramPtr = (IntPtr)(delegate* unmanaged[Cdecl]<void>)&NativeFinishProgram;
        internal static readonly IntPtr NativeRaiseInterruptPtr = (IntPtr)(delegate* unmanaged[Cdecl]<void>)&NativeRaiseInterrupt;
    }
}
