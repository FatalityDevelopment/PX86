using PX86;
using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;

namespace PX86.PS2Emulator.VU.VU0
{
    // ============================================================================
    //  VU0 smartV2 (vu0 mode 3)
    // ============================================================================
    //  VU1's smartV2 on VU0: a program is compiled whole -- every pair twice, a FAST copy
    //  under a compile-time FMAC pipe and a LIVE copy that scans the run-time pipe and
    //  gates back into fast code -- and runs with ACC in XMM6 and one hot VI in RDI.
    //  Unlike VU1 it caches no VF register and charges every fast pair on its own: the
    //  EE syncs VU0 before every COP2 transfer, so most runs are a cycle or two and the
    //  cost of a run is its way in and out (see the builder).
    //
    //  VU0 is tied to the EE: between two runs the EE reads and writes VU0's registers
    //  (QMTC2/LQC2/CTC2, CFC2/QMFC2/SQC2) and any run may be the last before such an
    //  access. So nothing the compiler knows about VU0 state may outlive a run:
    //    - every run starts from memory: ACC, the cached VF registers and the VI in RDI
    //      are loaded on the way in, and everything goes back on the way out;
    //    - a run resumed where the last one left off re-enters through the live copy's
    //      gate, which compares the pipe in memory, never through knowledge carried in
    //      the code;
    //    - knowledge a fresh run could not re-establish is not used at all: which VF
    //      registers an earlier pair left in range (clamp elision), which flag word a
    //      later read will see (flag latches) and which MAC bits it keeps (constant
    //      FMAND masks).
    //  Flag liveness follows VU0's CD recompiler: what runs after the program -- the EE
    //  through CFC2 included -- observes the flags at its exits (E, M, T, D).
    //
    //  The chain ABI is VU1 smartV2's:
    //    RBX  VectorUnit_Registers*   architectural VU0 register file
    //    RSI  RuntimeState*           execution state shared with the interpreter
    //    RDI  int                     the program's hot VI, sign-extended
    //    RBP  int                     the run's wrapping COUNT target
    //    R12  uint*                   VU0 data memory
    //    R13  ulong                   now, materialized at events (SmartEventLimit - R10)
    //    R14  routine table base
    //    R15  exit block address
    //    R10  long                    budget left before the next event
    //    XMM6 ACC
    //    scratch: RAX RCX RDX R8 R9 R11, XMM0-XMM5
    // ============================================================================
    public static unsafe partial class VU0_V2
    {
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

            internal const byte AccXmm = 6;

            // Callee-saved registers the entry block preserves for the host.
            internal static readonly X64Reg[] Preserved =
                { X64Reg.RBX, X64Reg.RBP, X64Reg.RSI, X64Reg.RDI, X64Reg.R12, X64Reg.R13, X64Reg.R14, X64Reg.R15 };

            // Frame: 32-byte call shadow space + pair scratch. Eight pushes leave RSP 8
            // past a 16-byte boundary, so the frame carries the extra 8 that puts every
            // CALL made from the chain back on one.
            internal const int FrameBytes = 200;

            // Pair scratch slots, RSP relative. A pair owns these for its own lifetime
            // only, except the branch latch, which carries a branch to its delay pair.
            internal const int ScratchVf = 32;          // 16-byte pre-pair VF snapshot for the lower op
            internal const int ScratchFt = 68;          // scalar FT operand snapshot (FDIV)
            internal const int ScratchBranch = 72;      // branch latched before this pair issued
            internal const int ScratchTarget = 76;      // its target byte address
            internal const int ScratchSpare = 84;
            // A branch issued inside another branch's delay pair, held until the one in
            // flight has landed.
            internal const int ScratchParked = 96;
            internal const int ScratchParkedTarget = 100;

            // 16-byte aligned: the host's nonvolatile XMM6 across a run.
            internal const int SavedAccXmm = 128;

            // The chain's own word (mode) and the host's MXCSR across a run.
            internal const int MxcsrSaved = 88;
            internal const int MxcsrChain = 92;
        }

        // Routine table slots and the constant block after them, read as memory operands
        // off R14.
        internal static class Routine
        {
            internal const int FinishProgram = 24; // E-bit stop terminal
            internal const int CommitQ = 32;       // publish a completed FDIV result
            internal const int Interrupt = 48;     // T/D bit terminal
            // The two calls the chain makes into managed code: VIF's stop notification
            // and INTC. VU0 has no PATH1, so there is no GIF hand-off.
            internal const int ManagedFinish = 64;
            internal const int ManagedInterrupt = 80;
            internal const int Slots = 128;

            internal const int ConstBlock = 128;
            internal const int ConstMaxFloat = ConstBlock + 0;    // 0x7F7FFFFF per lane
            internal const int ConstMinFloat = ConstBlock + 16;   // 0xFF7FFFFF per lane
        }

        internal const int SmartDispatchSlot = Routine.ConstBlock + 48;
        internal const int SmartEventSlot = Routine.ConstBlock + 56;
        internal const int SmartMBitSlot = Routine.ConstBlock + 64;
        internal const int SmartAgeSlot = Routine.ConstBlock + 72;
        internal const int SmartWaitQSlot = Routine.ConstBlock + 80;
        internal const int SmartWaitPSlot = Routine.ConstBlock + 88;
        internal const int SmartMaterializeSlot = Routine.ConstBlock + 96;
        internal const int SmartToDispatchSlot = Routine.ConstBlock + 104;
        // In the routine slots (0..Routine.Slots): ECX = the VF registers a fast copy
        // assumes in range; EAX = those of them still possibly out of range (0: enter).
        internal const int SmartVerifyRawSlot = 120;
        private const int SmartTableQwords = 8;
        // The CLIP interleave table: index = over | under << 3.
        internal const int SmartClipTable = Routine.ConstBlock + 112;
        // Broadcast constants: 2^4, 2^12, 2^15, 2^-4, 2^-12, 2^-15, then the masks.
        internal const int SmartConstScale = Routine.ConstBlock + 176;
        internal const int SmartConstAbsMask = Routine.ConstBlock + 272;
        internal const int SmartConstFtoiLimit = Routine.ConstBlock + 288;
        internal const int SmartConstSign = Routine.ConstBlock + 304;
        // VF00.w and VF00.x/y/z broadcast.
        internal const int SmartV2ConstOne = Routine.ConstBlock + 320;
        internal const int SmartV2ConstZero = Routine.ConstBlock + 336;
        // 16 x 16 bytes: the MAC lane mask for each DEST mask.
        internal const int SmartV2ConstMacLanes = Routine.ConstBlock + 352;
        // VF00 as a vector, (0, 0, 0, 1).
        internal const int SmartV2ConstVf0 = Routine.ConstBlock + 608;
        // FMAC adder alignment (AlignAddends): +0 exponent mask 0x7F800000,
        // +16 24 << 23, +32 -1.0f, +48 zero.
        internal const int SmartV2ConstAlign = Routine.ConstBlock + 624;

        // Why the chain gave control back -- VU0_JITx86.ExitReason's values.
        public enum ExitReason
        {
            BudgetExpired = 0,  // the invocation's cycles are spent
            Stopped = 1,        // E bit retired, the program is finished
            Interrupt = 2,      // T or D bit armed by FBRST
            MBitBreak = 3,      // M bit: the program parks here, still Running
        }

        // ============================================================================
        //  Fixed offsets, resolved once from the real structures.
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
            internal static readonly int BranchDelaySlotActive = Off(nameof(VU0.RuntimeState.BranchDelaySlotActive));
            internal static readonly int BranchDelaySlotTarget = Off(nameof(VU0.RuntimeState.BranchDelaySlotTarget));
            internal static readonly int DelayBranchPending = Off(nameof(VU0.RuntimeState.DelayBranchPending));
            internal static readonly int DelayBranchTarget = Off(nameof(VU0.RuntimeState.DelayBranchTarget));
            internal static readonly int EndsAfterPair = Off(nameof(VU0.RuntimeState.EndsAfterPair));
            internal static readonly int TBitPending = Off(nameof(VU0.RuntimeState.TBitPending));
            internal static readonly int DBitPending = Off(nameof(VU0.RuntimeState.DBitPending));
            internal static readonly int Count = Off(nameof(VU0.RuntimeState.Count));
            internal static readonly int WaitForQ = Off(nameof(VU0.RuntimeState.WaitForQ));
            internal static readonly int WaitForP = Off(nameof(VU0.RuntimeState.WaitForP));
            internal static readonly int QBusy = Off(nameof(VU0.RuntimeState.QBusyCycles));
            internal static readonly int PBusy = Off(nameof(VU0.RuntimeState.PBusyCycles));
            internal static readonly int PendingQ = Off(nameof(VU0.RuntimeState.PendingQ));
            internal static readonly int PendingQStatus = Off(nameof(VU0.RuntimeState.PendingQStatus));
            internal static readonly int PendingQValid = Off(nameof(VU0.RuntimeState.PendingQValid));
            internal static readonly int PreviousP = Off(nameof(VU0.RuntimeState.PreviousP));
            internal static readonly int VIBackupCycles = Off(nameof(VU0.RuntimeState.VIBackupCycles));
            internal static readonly int VIRegNumber = Off(nameof(VU0.RuntimeState.VIRegNumber));
            internal static readonly int VIOldValue = Off(nameof(VU0.RuntimeState.VIOldValue));
            // VU0's FMAC pipe lives in the runtime state: micro and macro mode share it.
            internal static readonly int FmacPipe = Off(nameof(VU0.RuntimeState.FmacPipeState));
            internal static readonly int SmartResume = Off(nameof(VU0.RuntimeState.SmartResume));
            internal static readonly int SmartEventLimit = Off(nameof(VU0.RuntimeState.SmartEventLimit));
            internal static readonly int SmartLimit = Off(nameof(VU0.RuntimeState.SmartLimit));
            internal static readonly int SmartAgeCycle = Off(nameof(VU0.RuntimeState.SmartAgeCycle));
            internal static readonly int SmartFlagDelta = Off(nameof(VU0.RuntimeState.SmartFlagDelta));
            internal static readonly int SmartViExpire = Off(nameof(VU0.RuntimeState.SmartViExpire));
            internal static readonly int SmartCacheMap = Off(nameof(VU0.RuntimeState.SmartCacheMap));
            internal static readonly int SmartCarryOn = Off(nameof(VU0.RuntimeState.SmartCarryOn));
            internal static readonly int SmartGateRow = Off(nameof(VU0.RuntimeState.SmartGateRow));
            internal static readonly int SmartVfMaybeRaw = Off(nameof(VU0.RuntimeState.SmartVfMaybeRaw));
            internal static readonly int ParkRow = Off(nameof(VU0.RuntimeState.ParkRow));
            internal static readonly int ParkPos = Off(nameof(VU0.RuntimeState.ParkPos));
            internal static readonly int PendingWrites = Off(nameof(VU0.RuntimeState.PendingWrites));
            internal static readonly int PendingNext = Off(nameof(VU0.RuntimeState.PendingNext));
            internal static readonly int PendingTarget = Off(nameof(VU0.RuntimeState.PendingTarget));
            internal static readonly int PendingRan = Off(nameof(VU0.RuntimeState.PendingRan));
            internal static readonly int PendingRelative = Off(nameof(VU0.RuntimeState.PendingRelative));
            internal static readonly int PendingEntries = Off(nameof(VU0.RuntimeState.PendingEntries));
            private static int Off(string field) => (int)Marshal.OffsetOf<VU0.RuntimeState>(field);
        }
    }
}
