using PX86;
using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        // ============================================================================
        //  Native chain ABI (Windows x64)
        // ============================================================================
        //  RunX86Chain is entered once per invocation. The entry block establishes the
        //  bases below and every recompiled pair inherits them; nothing between the
        //  entry and the exit block touches managed code, allocates, or rebuilds a
        //  frame. A pair may clobber only the scratch set.
        //
        //    RBX  VectorUnit_Registers*   architectural VU1 register file
        //    RSI  RuntimeState*           execution state shared with the interpreter
        //    RDI  VU_CD_ICacheEntry*      base of the active cycle-dependent icache
        //    RBP  routine table base      shared native helpers, built once at init
        //    R12  uint*                   VU1 data memory (16 KB)
        //    R13  int                     cycles retired -- incremented by EVERY pair
        //    R14  int                     cycle budget for this invocation
        //    R15  exit block address
        //    R10  VU_CD_ICacheEntry*      dispatch / computed-target slot; preserved by helpers
        //
        //    scratch: RAX RCX RDX R8 R9 R11, XMM0-XMM5
        //
        //  Helpers are native blocks reached with `call qword ptr [RBP+slot]`; they
        //  return with RET and preserve everything except the scratch set. Their
        //  addresses are resolved once in Initialize() and never change, so a pair
        //  never carries a relocation and never calls through managed code.
        // ============================================================================
        internal static class Reg
        {
            internal const X64Reg Vu = X64Reg.RBX;
            internal const X64Reg State = X64Reg.RSI;
            internal const X64Reg Cache = X64Reg.RDI;
            internal const X64Reg Limit = X64Reg.R14;
            internal const X64Reg Data = X64Reg.R12;
            internal const X64Reg Cycles = X64Reg.R13;
            internal const X64Reg Routines = X64Reg.RBP;   // no REX.B: most vector instructions read a constant here
            internal const X64Reg Exit = X64Reg.R15;
            internal const X64Reg Pair = X64Reg.R10;

            // Callee-saved XMM state carried across the entire one-pair-per-block chain.
            // These are fixed architectural mirrors, so every pair can use them without
            // introducing cache tags or changing the independent block ABI.
            internal const byte AccXmm = 6;
            internal const byte QXmm = 7;
            internal const byte IXmm = 8;
            internal const byte FmacXmm = 9; // CDI history, materialized at native/managed boundaries

            // Callee-saved registers the entry block preserves for the host.
            internal static readonly X64Reg[] Preserved =
                { X64Reg.RBX, X64Reg.RBP, X64Reg.RSI, X64Reg.RDI, X64Reg.R12, X64Reg.R13, X64Reg.R14, X64Reg.R15 };

            // Frame: 32-byte call shadow space + pair scratch. Eight pushes leave RSP
            // 8 past a 16-byte boundary, so the frame carries the extra 8 that puts
            // every CALL made from the chain back on one -- managed callees spill XMM
            // with aligned moves and a misaligned RSP would fault in them.
            internal const int FrameBytes = 200;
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
            // smartVU: a branch issued inside another branch's delay pair, held until
            // the one in flight has landed.
            internal const int ScratchParked = 96;
            internal const int ScratchParkedTarget = 100;

            // The emitted XGKICK drain's three loop-carried values. They are frame
            // slots rather than registers because the drain calls the GIF, which
            // owns every volatile register across the call.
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
            internal const int SavedAccXmm = 128;
            internal const int SavedQXmm = 144;
            internal const int SavedIXmm = 160;
            internal const int SavedXmmSpare = 176;
            internal const int SavedFmacXmm = SavedXmmSpare;

            internal const int ScratchXgkickStreamed = 104;
            internal const int ScratchXgkickTransfer = 108;
            internal const int ScratchXgkickBoundary = 112;
            internal const int WorkerContinuation = 116;
            internal const int WorkerEndCount = 120;
        }

        // Shared native helper slots inside the routine table.
        internal static class Routine
        {
            internal const int AdvanceCycle = 0;   // one VU cycle: FMAC/Q/P/flag clock/VI backup
            internal const int StallCycle = 8;     // one interlocked cycle, no instruction issue
            internal const int FmacHazard = 16;    // FMAC RAW scan -> stall count in EAX
            internal const int FinishProgram = 24; // E-bit stop: flush pipelines, clear Running
            internal const int CommitQ = 32;       // publish a completed FDIV result
            internal const int Xgkick = 40;        // pair executed, GIF hand-off left
            internal const int Interrupt = 48;     // T/D bit: pair executed, program stops
            // The four calls the chain makes into managed code. They are the work
            // that was never the VU's: VU0's pending control word, VIF's stop
            // notification, the GIF hand-off and INTC. Everything else the chain
            // does, it does itself.
            internal const int ApplyVu0Control = 56;
            internal const int ManagedFinish = 64;
            internal const int ManagedXgkick = 72;
            internal const int ManagedInterrupt = 80;
            // The emitted XGKICK drain's own two: arming a transfer, which is the
            // GIF's flush of whatever the new one supersedes, and publishing a
            // staged batch, which is the GIF's front end. Everything between them
            // -- the pacing, the tag, the copy, the cursor -- is emitted.
            internal const int ManagedXgkickArm = 88;
            internal const int ManagedXgkickPublish = 96;
            // The credit-paced transfer itself, as a callable native routine so a qword
            // coming due does not have to force the chain out to the exit block and back
            // in through dispatch.
            internal const int XgkickDrain = 104;
            internal const int AdvanceSpecial = 112; // Q/P/VI/XGKICK cold per-cycle work after hot FMAC shift
            internal const int AdvanceBurst = 120;  // N pure stall cycles at once; XGKICK must be inactive
            internal const int Slots = 128;

            // The broadcast float clamp constants sit immediately after the routine
            // table and are read as SSE memory operands off the same base register.
            internal const int ConstBlock = 128;
            internal const int ConstMaxFloat = ConstBlock + 0;    // 0x7F7FFFFF per lane
            internal const int ConstMinFloat = ConstBlock + 16;   // 0xFF7FFFFF per lane
            internal const int ConstMinNormal = ConstBlock + 32;  // 0x00800000 per lane
            // Hot conversion/flag constants live in the native image too.  Keeping
            // them here removes immediate->GPR->XMM broadcasts from every FTOI/ITOF
            // and the shift-pair used twice by every MAC flag producer.
            internal const int ConstScale = ConstBlock + 48;       // 6 x 16 bytes: +4,+12,+15,-4,-12,-15
            internal const int ConstAbsMask = ConstBlock + 144;    // 0x7FFFFFFF per lane
            internal const int ConstFtoiLimit = ConstBlock + 160;  // 0x4EFFFFFF per lane
            internal const int ConstFmacIdentity = ConstBlock + 176; // valid + VF index per halfword
            internal const int ConstFmacReaders = ConstBlock + 192; // 32 identity vectors
            internal const int ConstFmacFields = ConstFmacReaders + 32 * 16; // 16 lane-mask vectors
            internal const int ConstFmacActive = ConstFmacFields + 16 * 16; // stages 0..2 valid bits
            // FMAC adder alignment (AlignAddends), at this offset in all three VU1 images:
            // +0 exponent mask 0x7F800000, +16 24 << 23, +32 -1.0f, +48 zero.
            internal const int ConstAlign = ConstFmacActive + 16;
        }

        // Why the chain gave control back. There are exactly four, and none of them
        // is a fallback: every VU1 instruction runs as emitted code. Three of them
        // are work that belongs to another unit, and the fourth is the clock.
        public enum ExitReason
        {
            BudgetExpired = 0,  // the invocation's cycles are spent
            Stopped = 1,        // E bit retired, the program is finished
            XGKick = 2,         // packet armed -- the GIF hand-off is not part of the VU
            Interrupt = 3,      // T or D bit armed by FBRST -- INTC is not part of the VU
        }

        // ============================================================================
        //  Fixed offsets. Resolved once from the real structures so a layout change
        //  cannot silently desynchronize the emitted code.
        // ============================================================================
        // Reg.Vu and Reg.State point into the middle of their data (Base), where most accesses
        // then have a one-byte offset. Every offset below counts from there.
        internal static class Vu
        {
            internal const int Base = 464;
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
            internal static readonly int VPU_STAT = Off(nameof(VectorUnit_Registers.VPU_STAT));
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
            internal static readonly int FmacPipe = Off(nameof(VectorUnit_Registers.FmacPipe));
            private static int Off(string field) => (int)Marshal.OffsetOf<VectorUnit_Registers>(field) - Base;
        }

        internal static class St
        {
            internal const int Base = 176;
            internal static readonly int Running = Off(nameof(VU1.RuntimeState.Running));
            internal static readonly int InRun = Off(nameof(VU1.RuntimeState.InRun));
            internal static readonly int Stalled = Off(nameof(VU1.RuntimeState.Stalled));
            internal static readonly int CyclesRan = Off(nameof(VU1.RuntimeState.CyclesRan));
            internal static readonly int CycleLimit = Off(nameof(VU1.RuntimeState.CycleLimit));
            internal static readonly int ExitReason = Off(nameof(VU1.RuntimeState.ExitReason));
            internal static readonly int BranchPending = Off(nameof(VU1.RuntimeState.BranchPending));
            internal static readonly int BranchTarget = Off(nameof(VU1.RuntimeState.BranchTarget));
            internal static readonly int DelayBranchPending = Off(nameof(VU1.RuntimeState.DelayBranchPending));
            internal static readonly int DelayBranchTarget = Off(nameof(VU1.RuntimeState.DelayBranchTarget));
            internal static readonly int BranchDelaySlotActive = Off(nameof(VU1.RuntimeState.BranchDelaySlotActive));
            internal static readonly int EndsAfterPair = Off(nameof(VU1.RuntimeState.EndsAfterPair));
            internal static readonly int TBitPending = Off(nameof(VU1.RuntimeState.TBitPending));
            internal static readonly int DBitPending = Off(nameof(VU1.RuntimeState.DBitPending));
            internal static readonly int Count = Off(nameof(VU1.RuntimeState.Count));
            internal static readonly int WaitForQ = Off(nameof(VU1.RuntimeState.WaitForQ));
            internal static readonly int WaitForP = Off(nameof(VU1.RuntimeState.WaitForP));
            internal static readonly int QBusy = Off(nameof(VU1.RuntimeState.QBusyCycles));
            internal static readonly int PBusy = Off(nameof(VU1.RuntimeState.PBusyCycles));
            internal static readonly int PreviousQ = Off(nameof(VU1.RuntimeState.PreviousQ));
            internal static readonly int PendingQ = Off(nameof(VU1.RuntimeState.PendingQ));
            internal static readonly int PendingQStatus = Off(nameof(VU1.RuntimeState.PendingQStatus));
            internal static readonly int PendingQValid = Off(nameof(VU1.RuntimeState.PendingQValid));
            internal static readonly int PreviousP = Off(nameof(VU1.RuntimeState.PreviousP));
            internal static readonly int VIBackupCycles = Off(nameof(VU1.RuntimeState.VIBackupCycles));
            internal static readonly int VIRegNumber = Off(nameof(VU1.RuntimeState.VIRegNumber));
            internal static readonly int VIOldValue = Off(nameof(VU1.RuntimeState.VIOldValue));
            internal static readonly int CommittedMac = Off(nameof(VU1.RuntimeState.CommittedMac));
            internal static readonly int StopCount = Off(nameof(VU1.RuntimeState.StopCount));
            internal static readonly int StopCountValid = Off(nameof(VU1.RuntimeState.StopCountValid));
            internal static readonly int CommittedStatus = Off(nameof(VU1.RuntimeState.CommittedStatus));
            internal static readonly int CommittedClip = Off(nameof(VU1.RuntimeState.CommittedClip));
            internal static readonly int CommittedFlagReady = Off(nameof(VU1.RuntimeState.CommittedFlagReady));
            internal static readonly int CommittedClipReady = Off(nameof(VU1.RuntimeState.CommittedClipReady));
            internal static readonly int XgkickEnabled = Off(nameof(VU1.RuntimeState.XgkickEnabled));
            internal static readonly int XgkickMarkTime = Off(nameof(VU1.RuntimeState.XgkickMarkTime));
            internal static readonly int XgkickExtentStart = Off(nameof(VU1.RuntimeState.XgkickExtentStart));
            internal static readonly int XgkickExtentLen = Off(nameof(VU1.RuntimeState.XgkickExtentLen));
            internal static readonly int XgkickMarkRest = Off(nameof(VU1.RuntimeState.XgkickMarkRest));
            internal static readonly int XgkickRequestAddress = Off(nameof(VU1.RuntimeState.XgkickRequestAddress));
            internal static readonly int XgkickRequestPending = Off(nameof(VU1.RuntimeState.XgkickRequestPending));
            internal static readonly int XgkickCycleCredit = Off(nameof(VU1.RuntimeState.XgkickCycleCredit));
            internal static readonly int XgkickDrainDue = Off(nameof(VU1.RuntimeState.XgkickDrainDue));
            internal static readonly int XgkickQwordAddress = Off(nameof(VU1.RuntimeState.XgkickQwordAddress));
            internal static readonly int XgkickQwordsRemaining = Off(nameof(VU1.RuntimeState.XgkickQwordsRemaining));
            internal static readonly int XgkickEndPacket = Off(nameof(VU1.RuntimeState.XgkickEndPacket));
            internal static readonly int XgkickCountPending = Off(nameof(VU1.RuntimeState.XgkickCountPending));
            internal static readonly int XgkickStagingQwords = Off(nameof(VU1.RuntimeState.XgkickStagingQwords));
            internal static readonly int XgkickStagingBase = Off(nameof(VU1.RuntimeState.XgkickStagingBase));
            internal static readonly int GifCanAcceptPath1 = Off(nameof(VU1.RuntimeState.GifCanAcceptPath1));
            internal static readonly int XgkickStreamed = Off(nameof(VU1.RuntimeState.XgkickStreamed));
            internal static readonly int XgkickTransferable = Off(nameof(VU1.RuntimeState.XgkickTransferable));
            internal static readonly int XgkickBoundary = Off(nameof(VU1.RuntimeState.XgkickBoundary));
            internal static readonly int XgkickAdmissionOpen = Off(nameof(VU1.RuntimeState.XgkickAdmissionOpen));
            internal static readonly int XgkickAdmissionAllowed = Off(nameof(VU1.RuntimeState.XgkickAdmissionAllowed));
            internal static readonly int SmartCache = Off(nameof(VU1.RuntimeState.SmartCache));
            internal static readonly int SmartResume = Off(nameof(VU1.RuntimeState.SmartResume));
            internal static readonly int SmartEventLimit = Off(nameof(VU1.RuntimeState.SmartEventLimit));
            internal static readonly int SmartLimit = Off(nameof(VU1.RuntimeState.SmartLimit));
            internal static readonly int SmartAgeCycle = Off(nameof(VU1.RuntimeState.SmartAgeCycle));
            internal static readonly int SmartFlagDelta = Off(nameof(VU1.RuntimeState.SmartFlagDelta));
            internal static readonly int SmartXgBase = Off(nameof(VU1.RuntimeState.SmartXgBase));
            internal static readonly int SmartFlagReadyBase = Off(nameof(VU1.RuntimeState.SmartFlagReadyBase));
            internal static readonly int SmartTemp = Off(nameof(VU1.RuntimeState.SmartTemp));
            internal static readonly int SmartSavedXmm = Off(nameof(VU1.RuntimeState.SmartSavedXmm));
            internal static readonly int SmartViExpire = Off(nameof(VU1.RuntimeState.SmartViExpire));
            internal static readonly int FlagLatch = Off(nameof(VU1.RuntimeState.FlagLatch));
            internal static readonly int SmartCacheMap = Off(nameof(VU1.RuntimeState.SmartCacheMap));
            internal static readonly int SmartCarryOn = Off(nameof(VU1.RuntimeState.SmartCarryOn));
            internal static readonly int SmartExit = Off(nameof(VU1.RuntimeState.SmartExit));
            internal static readonly int SmartCountTarget = Off(nameof(VU1.RuntimeState.SmartCountTarget));
            internal static readonly int SmartImageDelta = Off(nameof(VU1.RuntimeState.SmartImageDelta));
            internal static readonly int SmartRequestedStallLeft = Off(nameof(VU1.RuntimeState.SmartRequestedStallLeft));
            internal static readonly int XgkickMergeQwords = Off(nameof(VU1.RuntimeState.XgkickMergeQwords));
            internal static readonly int XgkickMergeEop = Off(nameof(VU1.RuntimeState.XgkickMergeEop));
            internal static readonly int XgkickMergeFinal = Off(nameof(VU1.RuntimeState.XgkickMergeFinal));
            internal static readonly int XgkickMergeStart = Off(nameof(VU1.RuntimeState.XgkickMergeStart));
            internal static readonly int XgkickMergeMode = Off(nameof(VU1.RuntimeState.XgkickMergeMode));
            internal static readonly int XgkickPublishTaken = Off(nameof(VU1.RuntimeState.XgkickPublishTaken));
            internal static readonly int XgkickMergeSkip = Off(nameof(VU1.RuntimeState.XgkickMergeSkip));
            internal static readonly int XgkickMergeLast = Off(nameof(VU1.RuntimeState.XgkickMergeLast));
            private static int Off(string field) => (int)Marshal.OffsetOf<VU1.RuntimeState>(field) - Base;
        }

        internal static class SD
        {
            internal const int Active = 0x0000;
            internal const int Backend = 0x0004;
            internal const int Requested = 0x0008;
            internal const int StartPc = 0x000C;
            internal const int StartCount = 0x0010;
            internal const int Write = 0x0014;
            internal const int Read = 0x0018;
            internal const int Ring = 0x0020;
        }

        // Cycle-dependent icache entry: the recompiler fills in this pair's block and
        // the next pair's block, and the emitted code reads both through RDI/R10.
        internal static class Slot
        {
            internal static readonly int Size = sizeof(VU1.VU_CD_ICacheEntry);
            internal static readonly int Entry = Off(e => &e->x86DelegatePtr);
            internal static readonly int LinearEntry = Off(e => &e->Linear_x86DelegatePtr);
            internal static readonly int NextEntry = Off(e => &e->Next_x86DelegatePtr);
            internal static readonly int NextIndex = Off(e => &e->NextIndex);
            internal static readonly int Readers = Off(e => &e->FmacRead0);
            internal static readonly int Valid = Off(e => &e->Valid);

            private delegate void* Field(VU1.VU_CD_ICacheEntry* entry);
            private static int Off(Field field)
            {
                VU1.VU_CD_ICacheEntry probe = default;
                return (int)((byte*)field(&probe) - (byte*)&probe);
            }
        }
    }
}
