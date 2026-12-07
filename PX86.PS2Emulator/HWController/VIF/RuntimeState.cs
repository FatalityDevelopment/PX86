using PX86;
namespace PX86.PS2Emulator.HWController
{
    // ==================================================================================
    //  The VIF unit's entire state, blittable.
    //
    //  Every value a VIF unit owns lives here: the gate flags, the register file, the
    //  parser's cursors, the VU-start queue, the retained input ring and the UNPACK
    //  payload. One allocation per unit, never moved, so emitted x86 reaches any of it
    //  with a base register and a displacement -- which is what lets the EE's slow-path
    //  register store, the parser resumption test, the command decode, the UNPACK feed
    //  and the MPG upload run as native code instead of bouncing into managed VIF.
    //
    //  The VifUnit members are properties and pointers over this block, never mirrors of
    //  it. There is exactly one copy of each value, so the managed path, the emitted path
    //  and the savestate cannot disagree.
    //
    //  The save-state serializer still writes the same members in the same order, so the
    //  on-disk layout is unchanged by this and old .sav files keep loading.
    // ==================================================================================
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Explicit, Size = 0x18000)]
    internal unsafe struct VifRuntimeState
    {
        // ---- the parser-resumption gate ----
        // CheckQueueNeededX86 ORs exactly these together: each is 0 when there is
        // nothing to do, so the answer falls out with no branches.
        [System.Runtime.InteropServices.FieldOffset(0x00)] public int VuExecuting;
        [System.Runtime.InteropServices.FieldOffset(0x04)] public int Vps;
        [System.Runtime.InteropServices.FieldOffset(0x08)] public int PendingCommandWords;
        [System.Runtime.InteropServices.FieldOffset(0x0C)] public int PendingDirect;
        [System.Runtime.InteropServices.FieldOffset(0x10)] public int PendingInterruptStall;
        [System.Runtime.InteropServices.FieldOffset(0x14)] public int QueuedVuCount;
        [System.Runtime.InteropServices.FieldOffset(0x18)] public int DeferredInputRead;
        [System.Runtime.InteropServices.FieldOffset(0x1C)] public int DeferredInputCount;
        [System.Runtime.InteropServices.FieldOffset(0x20)] public int DeferredWaitForVu;
        [System.Runtime.InteropServices.FieldOffset(0x24)] public int DeferredResumeScheduled;
        [System.Runtime.InteropServices.FieldOffset(0x28)] public int MicroLaunchJustStarted;
        [System.Runtime.InteropServices.FieldOffset(0x2C)] public int DmaCompletionPendingFlag;
        [System.Runtime.InteropServices.FieldOffset(0x30)] public int WaitingExecCommandValid;

        // ---- the register block ----
        // What an emitted read/write path has to reach. The EE's slow-path store used to
        // bounce into managed code to land on these; now it stores straight here.
        [System.Runtime.InteropServices.FieldOffset(0x34)] public uint Stat;
        [System.Runtime.InteropServices.FieldOffset(0x38)] public uint Err;
        [System.Runtime.InteropServices.FieldOffset(0x3C)] public int StatErr0;
        [System.Runtime.InteropServices.FieldOffset(0x40)] public int StatErr1;
        [System.Runtime.InteropServices.FieldOffset(0x44)] public uint Mark;
        [System.Runtime.InteropServices.FieldOffset(0x48)] public uint Cycle;
        [System.Runtime.InteropServices.FieldOffset(0x4C)] public uint Mode;
        [System.Runtime.InteropServices.FieldOffset(0x50)] public uint Num;
        [System.Runtime.InteropServices.FieldOffset(0x54)] public uint Mask;
        [System.Runtime.InteropServices.FieldOffset(0x58)] public uint Code;
        [System.Runtime.InteropServices.FieldOffset(0x5C)] public uint Itops;
        [System.Runtime.InteropServices.FieldOffset(0x60)] public uint BaseReg;
        [System.Runtime.InteropServices.FieldOffset(0x64)] public uint Ofst;
        [System.Runtime.InteropServices.FieldOffset(0x68)] public uint Tops;
        [System.Runtime.InteropServices.FieldOffset(0x6C)] public uint Itop;
        [System.Runtime.InteropServices.FieldOffset(0x70)] public uint Top;
        [System.Runtime.InteropServices.FieldOffset(0x74)] public int Fqc;

        [System.Runtime.InteropServices.FieldOffset(0x80)] public fixed uint Row[4];
        [System.Runtime.InteropServices.FieldOffset(0x90)] public fixed uint Col[4];

        // ---- per-unit geometry, set at construction and constant afterwards ----
        // Emitted code that serves both units reads these rather than baking two copies
        // of every routine.
        [System.Runtime.InteropServices.FieldOffset(0xA0)] public int Id;
        [System.Runtime.InteropServices.FieldOffset(0xA4)] public uint BaseOffset;
        [System.Runtime.InteropServices.FieldOffset(0xA8)] public uint FifoOffset;
        [System.Runtime.InteropServices.FieldOffset(0xAC)] public int MaxFqc;
        [System.Runtime.InteropServices.FieldOffset(0xB0)] public uint DataQwordMask;
        [System.Runtime.InteropServices.FieldOffset(0xB4)] public uint DataWordMask;
        [System.Runtime.InteropServices.FieldOffset(0xB8)] public uint DataQwordCount;
        [System.Runtime.InteropServices.FieldOffset(0xBC)] public uint DataWordCount;
        [System.Runtime.InteropServices.FieldOffset(0xC0)] public uint CodeWordMask;

        // ---- stall / status latches that BuildStat folds into STAT ----
        [System.Runtime.InteropServices.FieldOffset(0xC4)] public int StalledStop;
        [System.Runtime.InteropServices.FieldOffset(0xC8)] public int StalledForceBreak;
        [System.Runtime.InteropServices.FieldOffset(0xCC)] public int StalledInterrupt;
        [System.Runtime.InteropServices.FieldOffset(0xD0)] public int InterruptDetected;
        [System.Runtime.InteropServices.FieldOffset(0xD4)] public int InterruptLatchedThisInput;
        [System.Runtime.InteropServices.FieldOffset(0xD8)] public int MarkDetected;
        [System.Runtime.InteropServices.FieldOffset(0xDC)] public int DoubleBufferFlag;
        [System.Runtime.InteropServices.FieldOffset(0xE0)] public int FifoDirectionRead;
        [System.Runtime.InteropServices.FieldOffset(0xE4)] public int GifWait;
        [System.Runtime.InteropServices.FieldOffset(0xE8)] public int DirectGifWait;

        // ---- the command currently being assembled ----
        [System.Runtime.InteropServices.FieldOffset(0xEC)] public uint PendingCommand;
        [System.Runtime.InteropServices.FieldOffset(0xF0)] public uint PendingCommandCode;
        [System.Runtime.InteropServices.FieldOffset(0xF4)] public uint PendingImmediate;
        [System.Runtime.InteropServices.FieldOffset(0xF8)] public uint PendingNum;
        [System.Runtime.InteropServices.FieldOffset(0xFC)] public uint PendingDirectQwc;
        [System.Runtime.InteropServices.FieldOffset(0x100)] public int PendingDirectHl;
        [System.Runtime.InteropServices.FieldOffset(0x104)] public int PayloadIndex;
        [System.Runtime.InteropServices.FieldOffset(0x108)] public int DirectWordCount;
        [System.Runtime.InteropServices.FieldOffset(0x10C)] public uint WaitingExecCommand;

        // ---- MPG (microprogram) upload cursor ----
        [System.Runtime.InteropServices.FieldOffset(0x110)] public int PendingMpg;
        [System.Runtime.InteropServices.FieldOffset(0x114)] public uint MpgWordIndex;
        [System.Runtime.InteropServices.FieldOffset(0x118)] public uint MpgWordsRemaining;

        // ---- UNPACK cursor and decode geometry ----
        [System.Runtime.InteropServices.FieldOffset(0x11C)] public int PendingUnpack;
        [System.Runtime.InteropServices.FieldOffset(0x120)] public uint UnpackWordIndex;
        [System.Runtime.InteropServices.FieldOffset(0x124)] public uint UnpackWordsRemaining;
        [System.Runtime.InteropServices.FieldOffset(0x128)] public int UnpackPayloadBytes;
        [System.Runtime.InteropServices.FieldOffset(0x12C)] public int UnpackPayloadOffset;
        [System.Runtime.InteropServices.FieldOffset(0x130)] public int ActiveWordInQword;
        [System.Runtime.InteropServices.FieldOffset(0x134)] public int StreamWordOffset;
        [System.Runtime.InteropServices.FieldOffset(0x138)] public int UnpackStartAligned;
        [System.Runtime.InteropServices.FieldOffset(0x13C)] public uint UnpackVectorCount;
        [System.Runtime.InteropServices.FieldOffset(0x140)] public uint UnpackSourceVectorCount;
        [System.Runtime.InteropServices.FieldOffset(0x144)] public int UnpackZeroExtend;

        // ---- DMA handshake bookkeeping ----
        [System.Runtime.InteropServices.FieldOffset(0x148)] public int DmaSourceChainPause;
        [System.Runtime.InteropServices.FieldOffset(0x14C)] public uint LastDmaAcceptedQwc;
        [System.Runtime.InteropServices.FieldOffset(0x150)] public int LastDmaTagWordsAccepted;

        // ---- FIFO staging ----
        [System.Runtime.InteropServices.FieldOffset(0x154)] public int FifoPartialWords;
        [System.Runtime.InteropServices.FieldOffset(0x160)] public fixed uint FifoPartial[4];
        [System.Runtime.InteropServices.FieldOffset(0x170)] public fixed uint FifoReadScratch[4];
        [System.Runtime.InteropServices.FieldOffset(0x180)] public fixed uint DirectWords[4];

        // ---- Commit()'s "nothing changed" cache ----
        // Runtime-only. LastCommitValid = 0 forces the next Commit to rewrite every
        // RAM.HW_REGS slot fresh rather than trusting a stale comparison.
        [System.Runtime.InteropServices.FieldOffset(0x190)] public int LastCommitValid;
        [System.Runtime.InteropServices.FieldOffset(0x194)] public uint LastCommitStat;
        [System.Runtime.InteropServices.FieldOffset(0x198)] public uint LastCommitErr;
        [System.Runtime.InteropServices.FieldOffset(0x19C)] public uint LastCommitMark;
        [System.Runtime.InteropServices.FieldOffset(0x1A0)] public uint LastCommitCycle;
        [System.Runtime.InteropServices.FieldOffset(0x1A4)] public uint LastCommitMode;
        [System.Runtime.InteropServices.FieldOffset(0x1A8)] public uint LastCommitNum;
        [System.Runtime.InteropServices.FieldOffset(0x1AC)] public uint LastCommitMask;
        [System.Runtime.InteropServices.FieldOffset(0x1B0)] public uint LastCommitCode;
        [System.Runtime.InteropServices.FieldOffset(0x1B4)] public uint LastCommitItops;
        [System.Runtime.InteropServices.FieldOffset(0x1B8)] public uint LastCommitItop;
        [System.Runtime.InteropServices.FieldOffset(0x1BC)] public uint LastCommitBaseReg;
        [System.Runtime.InteropServices.FieldOffset(0x1C0)] public uint LastCommitOfst;
        [System.Runtime.InteropServices.FieldOffset(0x1C4)] public uint LastCommitTops;
        [System.Runtime.InteropServices.FieldOffset(0x1C8)] public uint LastCommitTop;
        // Set by every commit request: STAT and the RAM.HW_REGS mirror are brought up to
        // date only where something reads them (FlushCommit), not on every parser tick.
        [System.Runtime.InteropServices.FieldOffset(0x1CC)] public int CommitDirty;
        [System.Runtime.InteropServices.FieldOffset(0x1D0)] public fixed uint LastCommitRow[4];
        [System.Runtime.InteropServices.FieldOffset(0x1E0)] public fixed uint LastCommitCol[4];

        // ---- counters and legacy serialized timestamps ----
        [System.Runtime.InteropServices.FieldOffset(0x1F0)] public uint LastLoggedStat;
        [System.Runtime.InteropServices.FieldOffset(0x1F4)] public int CmdMisalignDumpCount;
        [System.Runtime.InteropServices.FieldOffset(0x1F8)] public ulong DirectCommandCount;
        [System.Runtime.InteropServices.FieldOffset(0x200)] public ulong DirectQwordCount;
        [System.Runtime.InteropServices.FieldOffset(0x208)] public long StalledInterruptSetTicks;
        [System.Runtime.InteropServices.FieldOffset(0x210)] public long VuBlockWaitSetTicks;
        [System.Runtime.InteropServices.FieldOffset(0x218)] public long GifWaitSetTicks;

        // ---- the VU-start queue (ring of VuStartQueueCapacity slots) ----
        [System.Runtime.InteropServices.FieldOffset(0x220)] public int QueuedVuHead;
        [System.Runtime.InteropServices.FieldOffset(0x224)] public int QueuedVuTail;
        [System.Runtime.InteropServices.FieldOffset(0x228)] public int QueuedVuUnpackCalls;
        // VU1 may be forced to its terminal internally when a held VIF command has
        // no remaining EE->VU debt.  Completion is not observable by VIF until the
        // following hardware scheduler tick; this latch owns that one-tick boundary.
        [System.Runtime.InteropServices.FieldOffset(0x22C)] public int VuFinishScheduled;
        // CheckQueue's re-entry guard and the transfer it refused meanwhile: the emitted
        // VIF1 MFIFO walk tests them before taking a transfer itself.
        [System.Runtime.InteropServices.FieldOffset(0x230)] public int QueueProcessing;
        [System.Runtime.InteropServices.FieldOffset(0x234)] public int DmaRefusedDuringQueue;
        [System.Runtime.InteropServices.FieldOffset(0x240)] public fixed byte QueuedVuResume[64];
        [System.Runtime.InteropServices.FieldOffset(0x280)] public fixed uint QueuedVuAddress[64];
        [System.Runtime.InteropServices.FieldOffset(0x380)] public fixed ushort QueuedVuTop[64];
        [System.Runtime.InteropServices.FieldOffset(0x400)] public fixed ushort QueuedVuItop[64];

        // ---- retained stream input across a scheduler boundary ----
        // Placed at the TAIL of the block, past everything that was here before it grew:
        // these are 4096 entries now and moving them in place would have shifted every
        // later field. 0x480..0x1000 is left as a hole on purpose so no existing offset,
        // and nothing the emitted VIF code addresses, moves at all.
        [System.Runtime.InteropServices.FieldOffset(0x13000)] public fixed uint DeferredInputWords[4096];
        [System.Runtime.InteropServices.FieldOffset(0x17000)] public fixed byte DeferredInputSlots[4096];

        // ---- the active UNPACK payload ----
        // 64 KB, on its own page-aligned boundary inside the block so the emitted
        // decoder addresses it with one constant displacement.
        [System.Runtime.InteropServices.FieldOffset(0x1000)] public fixed byte UnpackPayload[0x10000];

        // ---- widened UNPACK vectors, between the format kernel and the transform ----
        // A narrow format under MODE is two steps: widen the packed source to 4x32
        // lanes, then transform those lanes against ROW. Both steps already exist as
        // native kernels, so they meet here instead of in a managed per-vector loop.
        // NUM is eight bits, so 256 vectors is the most an UNPACK can produce.
        [System.Runtime.InteropServices.FieldOffset(0x11000)] public fixed uint UnpackWiden[256 * 4];

        // ---- masked UNPACK blend descriptors ----
        // STMASK is constant for the whole command, so the per-lane decision it
        // encodes is resolved once into three lane masks per write cycle instead of a
        // shift and a switch per lane per vector. Four descriptors cover it: cycles 0,
        // 1, 2, and 3-or-beyond, which all reuse mask row 3 and COL 3.
        //   +0  keep    lanes taking the unpacked value
        //   +16 replace ROW or COL for the lanes that take one, zero elsewhere
        //   +32 enable  lanes that are written at all; code 3 leaves VU memory alone
        [System.Runtime.InteropServices.FieldOffset(0x12000)] public fixed uint MaskBlend[4 * 12];
        // The native parser's masked UNPACK: per mask row (cycle 0, 1, 2, 3-and-on), the
        // lanes that keep their value, the constant lanes (ROW / COL) and the lanes written,
        // 16 bytes each. Kept while NativeMaskKey matches; separate from the managed path's tables.
        [System.Runtime.InteropServices.FieldOffset(0x12100)] public fixed uint NativeMaskRows[4 * 12];
        // What NativeMaskRows was built from: ROW, COL, MASK, and a built flag (zero until
        // the first build). The tables are kept while ROW, COL and MASK still match.
        [System.Runtime.InteropServices.FieldOffset(0x12200)] public fixed uint NativeMaskKey[12];

        // One descriptor pointer per write cycle, so the kernel indexes by cycle
        // rather than recomputing min(cycle, 3) and a multiply every vector. WL can be
        // up to 256.
        [System.Runtime.InteropServices.FieldOffset(0x12400)] public fixed ulong MaskPhase[256];

        // Added to every lane before the blend: ROW under MODE 1, zero otherwise.
        // MODE 2 and MODE 3 are not blended here -- they write ROW back, and only for
        // the lanes STMASK left as unpacked values, which this cannot express.
        [System.Runtime.InteropServices.FieldOffset(0x12C00)] public fixed uint MaskModeAdd[4];
    }
}
