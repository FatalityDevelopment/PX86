using PX86;
using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_JITx86
    {
        // ============================================================================
        //  Native chain ABI (Windows x64)
        // ============================================================================
        //  RunX86Chain is entered once per invocation. The entry block establishes the
        //  bases below and every recompiled pair inherits them; nothing between the
        //  entry and the exit block touches managed code, allocates, or rebuilds a
        //  frame. A pair may clobber only the scratch set.
        //
        //    RBX  VectorUnit_Registers*   architectural VU0 register file
        //    RSI  RuntimeState*           execution state shared with the interpreter
        //    RDI  VU_CD_ICacheEntry*      base of the active cycle-dependent icache
        //    RBP  int                     cycle budget for this invocation
        //    R12  uint*                   VU0 data memory (16 KB)
        //    R13  int                     cycles retired -- incremented by EVERY pair
        //    R14  routine table base      shared native helpers, built once at init
        //    R15  exit block address
        //    R10  VU_CD_ICacheEntry*      the pair currently executing
        //
        //    scratch: RAX RCX RDX R8 R9 R11, XMM0-XMM5
        //
        //  Helpers are native blocks reached with `call qword ptr [R14+slot]`; they
        //  return with RET and preserve everything except the scratch set. Their
        //  addresses are resolved once in Initialize() and never change, so a pair
        //  never carries a relocation and never calls through managed code.
        // ============================================================================
        internal static class Reg
        {
            internal const X64Reg Vu = X64Reg.RBX;
            internal const X64Reg State = X64Reg.RSI;
            internal const X64Reg Cache = X64Reg.RDI;
            internal const X64Reg Limit = X64Reg.RBP;
            internal const X64Reg Data = X64Reg.R12;
            internal const X64Reg Cycles = X64Reg.R13;
            internal const X64Reg Routines = X64Reg.R14;
            internal const X64Reg Exit = X64Reg.R15;
            internal const X64Reg Pair = X64Reg.R10;

            // Callee-saved XMM state carried across the entire one-pair-per-block chain.
            // These are fixed architectural mirrors, so every pair can use them without
            // introducing cache tags or changing the independent block ABI.
            internal const byte AccXmm = 6;
            internal const byte QXmm = 7;
            internal const byte IXmm = 8;
            // The four-stage FMAC producer pipe stays resident for the entire native run.
            // This removes the load/store round-trip that used to happen on every VU pair.
            internal const byte FmacXmm = 9;

            // Callee-saved registers the entry block preserves for the host.
            internal static readonly X64Reg[] Preserved =
                { X64Reg.RBX, X64Reg.RBP, X64Reg.RSI, X64Reg.RDI, X64Reg.R12, X64Reg.R13, X64Reg.R14, X64Reg.R15 };

            // Frame: 32-byte call shadow space + pair scratch. Eight pushes leave RSP
            // 8 past a 16-byte boundary, so the frame carries the extra 8 that puts
            // every CALL made from the chain back on one -- managed callees spill XMM
            // with aligned moves and a misaligned RSP would fault in them.
            internal const int FrameBytes = 184;
            internal const int ShadowBytes = 32;

            // Pair scratch slots, RSP relative. A pair owns these for its own
            // lifetime only; nothing here survives an inter-pair jump.
            internal const int ScratchVf = 32;          // 16-byte pre-pair VF snapshot for the lower op
            internal const int ScratchUpper = 48;       // 16-byte upper-write snapshot (restore-for-lower)
            internal const int ScratchClip = 64;        // pre-pair CLIP for a lower op that reads it
            internal const int ScratchFt = 68;          // scalar FT operand snapshot (FDIV)
            internal const int ScratchBranch = 72;      // branch latched before this pair issued
            internal const int ScratchTarget = 76;      // its target byte address
            internal const int ScratchEnd = 80;         // E-bit latch as it stood before this pair
            internal const int ScratchSpare = 84;

            // Broadcast constants the arithmetic path would otherwise rebuild from an
            // immediate, three instructions at a time -- ClampVector alone rebuilt all
            // three, and runs two or three times per arithmetic pair. They live in
            // callee-saved XMM registers, so the entry block saves the host's copies into
            // the frame and the exit restores them: once per invocation, never per pair.
            internal const byte ConstSignMask = 13;      // 0x80000000 per lane
            internal const byte ConstMaxFloat = 14;      // 0x7F7FFFFF per lane
            internal const byte ConstMinNormal = 15;     // 0x00800000 per lane
            internal const byte ConstMinFloat = 12;      // 0xFF7FFFFF per lane

            // 16-byte aligned within the frame, which is itself aligned at this point.
            // These slots used to hold broadcast constants before those constants moved
            // into the native routine image. Reuse the already-reserved aligned space to
            // preserve the host's nonvolatile XMM6-XMM8 across a chain invocation.
            internal const int SavedAccXmm = 112;
            internal const int SavedQXmm = 128;
            internal const int SavedIXmm = 144;
            internal const int SavedFmacXmm = 160;
        }

        // Shared native helper slots inside the routine table.
        internal static class Routine
        {
            internal const int AdvanceCycle = 0;   // one VU cycle: FMAC/Q/P/flag clock/VI backup
            internal const int StallCycle = 8;     // one interlocked cycle, no instruction issue
            internal const int FmacHazard = 16;    // FMAC RAW scan -> stall count in EAX
            internal const int FinishProgram = 24; // E-bit stop: flush pipelines, clear Running
            internal const int CommitQ = 32;       // publish a completed FDIV result
            internal const int Interrupt = 40;     // T/D bit: pair executed, program stops
            internal const int MBitBreak = 64;     // M bit: pair executed, program parks
            // The two calls the chain makes into managed code. They are the work that
            // was never the VU's: the stop notification and INTC. VU0 has no PATH1,
            // so unlike VU1 there is no GIF hand-off to leave for.
            internal const int ManagedFinish = 48;
            internal const int ManagedInterrupt = 56;
            internal const int AdvanceSpecial = 72; // Q/P/VI cold per-cycle work after hot FMAC shift
            internal const int AdvanceBurst = 80;   // N pure stall cycles at once
            internal const int Slots = 88;

            // Keep the constants after the expanded table and aligned for packed SSE.
            internal const int ConstBlock = 96;
            internal const int ConstMaxFloat = ConstBlock + 0;    // 0x7F7FFFFF per lane
            internal const int ConstMinFloat = ConstBlock + 16;   // 0xFF7FFFFF per lane
            internal const int ConstMinNormal = ConstBlock + 32;  // 0x00800000 per lane
            // Hot conversion/flag constants live in the native image too.  Keeping
            // them here removes immediate->GPR->XMM broadcasts from every FTOI/ITOF
            // and the shift-pair used twice by every MAC flag producer.
            internal const int ConstScale = ConstBlock + 48;       // 6 x 16 bytes: +4,+12,+15,-4,-12,-15
            internal const int ConstAbsMask = ConstBlock + 144;    // 0x7FFFFFFF per lane
            internal const int ConstFtoiLimit = ConstBlock + 160;  // 0x4EFFFFFF per lane
            // FMAC adder alignment (AlignAddends): +0 exponent mask 0x7F800000,
            // +16 24 << 23, +32 -1.0f, +48 zero.
            internal const int ConstAlign = ConstBlock + 176;
        }

        // Why the chain gave control back. There are exactly three, and none of them
        // is a fallback: every VU0 instruction runs as emitted code. VU1's fourth,
        // XGKick, does not exist here -- VU0 has no PATH1 and its XGKICK is a no-op.
        public enum ExitReason
        {
            BudgetExpired = 0,  // the invocation's cycles are spent
            Stopped = 1,        // E bit retired, the program is finished
            Interrupt = 2,      // T or D bit armed by FBRST -- INTC is not part of the VU
            MBitBreak = 3,      // M bit: the program parks here, still Running
        }

        // ============================================================================
        //  Fixed offsets. Resolved once from the real structures so a layout change
        //  cannot silently desynchronize the emitted code.
        // ============================================================================
        internal static class Vu
        {
            internal static readonly int VF = Off(nameof(VectorUnit_Registers.VF));
            internal static readonly int VI = Off(nameof(VectorUnit_Registers.VI));
            internal static readonly int ACC = Off(nameof(VectorUnit_Registers.ACC));
            internal static readonly int I = Off(nameof(VectorUnit_Registers.I));
            internal static readonly int IRaw = Off(nameof(VectorUnit_Registers.IRaw));
            internal static readonly int Q = Off(nameof(VectorUnit_Registers.Q));
            internal static readonly int P = Off(nameof(VectorUnit_Registers.P));
            internal static readonly int R = Off(nameof(VectorUnit_Registers.R));
            internal static readonly int STATUS = Off(nameof(VectorUnit_Registers.STATUS));
            internal static readonly int MAC = Off(nameof(VectorUnit_Registers.MAC));
            internal static readonly int CLIP = Off(nameof(VectorUnit_Registers.CLIP));
            internal static readonly int Position = Off(nameof(VectorUnit_Registers.position));
            internal static readonly int TPC = Off(nameof(VectorUnit_Registers.TPC));
            internal static readonly int FBRST = Off(nameof(VectorUnit_Registers.FBRST));
            internal static readonly int TOP = Off(nameof(VectorUnit_Registers.TOP));
            internal static readonly int ITOP = Off(nameof(VectorUnit_Registers.ITOP));
            internal static readonly int MacPipe = Off(nameof(VectorUnit_Registers.macFlagPipe));
            internal static readonly int StatusPipe = Off(nameof(VectorUnit_Registers.statusFlagPipe));
            internal static readonly int FlagReady = Off(nameof(VectorUnit_Registers.flagReadyCycle));
            internal static readonly int ClipPipe = Off(nameof(VectorUnit_Registers.clipFlagPipe));
            internal static readonly int ClipReady = Off(nameof(VectorUnit_Registers.clipReadyCycle));
            internal static readonly int NextFlagWrite = Off(nameof(VectorUnit_Registers.nextFlagWrite));
            internal static readonly int NextClipWrite = Off(nameof(VectorUnit_Registers.nextClipWrite));
            internal static readonly int FlagCycle = Off(nameof(VectorUnit_Registers.flagCycle));
            internal static readonly int CommittedMac = Off(nameof(VectorUnit_Registers.committedMac));
            internal static readonly int CommittedStatus = Off(nameof(VectorUnit_Registers.committedStatus));
            internal static readonly int CommittedClip = Off(nameof(VectorUnit_Registers.committedClip));
            internal static readonly int CommittedFlagReady = Off(nameof(VectorUnit_Registers.committedFlagReady));
            internal static readonly int CommittedClipReady = Off(nameof(VectorUnit_Registers.committedClipReady));
            internal static readonly int MBitBreak = Off(nameof(VectorUnit_Registers.mBitBreak));
            internal static readonly int VPU_STAT = Off(nameof(VectorUnit_Registers.VPU_STAT));
            private static int Off(string field) => (int)Marshal.OffsetOf<VectorUnit_Registers>(field);
        }

        internal static class St
        {
            internal static readonly int Running = Off(nameof(VU0.RuntimeState.Running));
            internal static readonly int InRun = Off(nameof(VU0.RuntimeState.InRun));
            internal static readonly int Stalled = Off(nameof(VU0.RuntimeState.Stalled));
            internal static readonly int CyclesRan = Off(nameof(VU0.RuntimeState.CyclesRan));
            internal static readonly int CycleLimit = Off(nameof(VU0.RuntimeState.CycleLimit));
            internal static readonly int ExitReason = Off(nameof(VU0.RuntimeState.ExitReason));
            internal static readonly int BranchPending = Off(nameof(VU0.RuntimeState.BranchPending));
            internal static readonly int BranchTarget = Off(nameof(VU0.RuntimeState.BranchTarget));
            internal static readonly int DelayBranchPending = Off(nameof(VU0.RuntimeState.DelayBranchPending));
            internal static readonly int DelayBranchTarget = Off(nameof(VU0.RuntimeState.DelayBranchTarget));
            internal static readonly int BranchDelaySlotActive = Off(nameof(VU0.RuntimeState.BranchDelaySlotActive));
            internal static readonly int EndsAfterPair = Off(nameof(VU0.RuntimeState.EndsAfterPair));
            internal static readonly int TBitPending = Off(nameof(VU0.RuntimeState.TBitPending));
            internal static readonly int DBitPending = Off(nameof(VU0.RuntimeState.DBitPending));
            internal static readonly int Count = Off(nameof(VU0.RuntimeState.Count));
            internal static readonly int WaitForQ = Off(nameof(VU0.RuntimeState.WaitForQ));
            internal static readonly int WaitForP = Off(nameof(VU0.RuntimeState.WaitForP));
            internal static readonly int QBusy = Off(nameof(VU0.RuntimeState.QBusyCycles));
            internal static readonly int PBusy = Off(nameof(VU0.RuntimeState.PBusyCycles));
            internal static readonly int PreviousQ = Off(nameof(VU0.RuntimeState.PreviousQ));
            internal static readonly int PendingQ = Off(nameof(VU0.RuntimeState.PendingQ));
            internal static readonly int PendingQStatus = Off(nameof(VU0.RuntimeState.PendingQStatus));
            internal static readonly int PendingQValid = Off(nameof(VU0.RuntimeState.PendingQValid));
            internal static readonly int PreviousP = Off(nameof(VU0.RuntimeState.PreviousP));
            internal static readonly int VIBackupCycles = Off(nameof(VU0.RuntimeState.VIBackupCycles));
            internal static readonly int VIRegNumber = Off(nameof(VU0.RuntimeState.VIRegNumber));
            internal static readonly int VIOldValue = Off(nameof(VU0.RuntimeState.VIOldValue));
            // VU0's FMAC pipe lives in the runtime state, not in the register file
            // the way VU1's does: micro and macro mode share it.
            internal static readonly int FmacPipe = Off(nameof(VU0.RuntimeState.FmacPipeState));
            internal static readonly int MacroPipeClockValid = Off(nameof(VU0.RuntimeState.MacroPipeClockValid));
            private static int Off(string field) => (int)Marshal.OffsetOf<VU0.RuntimeState>(field);
        }

        // Cycle-dependent icache entry: the recompiler fills in this pair's block and
        // the next pair's block, and the emitted code reads both through RDI/R10.
        internal static class Slot
        {
            internal static readonly int Size = sizeof(VU0.VU_CD_ICacheEntry);
            internal static readonly int Entry = Off(e => &e->x86DelegatePtr);
            internal static readonly int LinearEntry = Off(e => &e->Linear_x86DelegatePtr);
            internal static readonly int NextEntry = Off(e => &e->Next_x86DelegatePtr);
            internal static readonly int NextIndex = Off(e => &e->NextIndex);
            internal static readonly int Readers = Off(e => &e->FmacRead0);
            internal static readonly int Valid = Off(e => &e->Valid);

            private delegate void* Field(VU0.VU_CD_ICacheEntry* entry);
            private static int Off(Field field)
            {
                VU0.VU_CD_ICacheEntry probe = default;
                return (int)((byte*)field(&probe) - (byte*)&probe);
            }
        }
    }
}
