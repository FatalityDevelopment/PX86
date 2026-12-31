using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU1
{
    public partial class VU1
    {
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        public struct Vector4
        {
            [FieldOffset(0)] public float x;
            [FieldOffset(4)] public float y;
            [FieldOffset(8)] public float z;
            [FieldOffset(12)] public float w;

            [FieldOffset(0)] public int iX;
            [FieldOffset(4)] public int iY;
            [FieldOffset(8)] public int iZ;
            [FieldOffset(12)] public int iW;

            [FieldOffset(0)] public uint uiX;
            [FieldOffset(4)] public uint uiY;
            [FieldOffset(8)] public uint uiZ;
            [FieldOffset(12)] public uint uiW;

            [FieldOffset(0)] public long lXY;
            [FieldOffset(8)] public long lZW;

            [FieldOffset(0)] public ulong ulXY;
            [FieldOffset(8)] public ulong ulZW;
        }

        [StructLayout(LayoutKind.Sequential, Size = 16)]
        public struct FmacPipe
        {
            // One packed upper+lower VF producer pair per elapsed VU cycle.
            // Stage0 is one cycle old; Stage3 is the writeback-age slot.
            public uint Stage0;
            public uint Stage1;
            public uint Stage2;
            public uint Stage3;
        }

        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct FloatConverter
        {
            [FieldOffset(0)] public float f;
            [FieldOffset(0)] public int i;
            [FieldOffset(0)] public uint ui;
        }

        // VU1 execution state, outside the architectural register file. Every field the
        // native chain reads or writes lives here at a fixed offset, so a recompiled pair
        // addresses all of it through one base register and nothing is copied in or out
        // around a native invocation -- the interpreter and the chain share this memory.
        // Booleans are int-sized: native code tests and sets them with plain 32-bit moves.
        [StructLayout(LayoutKind.Explicit, Size = 0x250)]
        public unsafe struct RuntimeState
        {
            // ---- execution ----
            [FieldOffset(0x00)] public int Running;
            [FieldOffset(0x04)] public int Stalled;
            [FieldOffset(0x08)] public int InRun;
            [FieldOffset(0x0C)] public uint CyclesRan;     // published by the chain's exit block
            [FieldOffset(0x10)] public uint CycleLimit;    // invocation budget, read by the entry block
            [FieldOffset(0x14)] public int ExitReason;    // VU1_JITx86.ExitReason

            // ---- branching ----
            [FieldOffset(0x18)] public int BranchPending;
            [FieldOffset(0x1C)] public uint BranchTarget;
            [FieldOffset(0x20)] public int DelayBranchPending;
            [FieldOffset(0x24)] public uint DelayBranchTarget;
            [FieldOffset(0x28)] public int BranchDelaySlotActive;
            [FieldOffset(0x2C)] public uint BranchDelaySlotTarget;

            // ---- pair bit state ----
            // EndsAfterPair is the E-bit latch: the pair carrying the E bit still runs its
            // delay pair, so the chain records the stop here and acts on it one pair later.
            [FieldOffset(0x30)] public int EndsAfterPair;
            [FieldOffset(0x34)] public int TBitPending;
            [FieldOffset(0x38)] public int DBitPending;

            // ---- smartVU ----
            // The SmartVU_Cache table of the micro-memory image VU1 is in, or zero when
            // there is none (CD recompiler mode, or an image not yet resolved). The chain's
            // dispatch reads it: a nonzero entry is the pair's whole-program code, anything
            // else falls through to the cycle-dependent icache exactly as before.
            [FieldOffset(0x40)] public ulong SmartCache;

            // ---- FDIV (Q) and EFU (P) pipelines ----
            [FieldOffset(0x4C)] public float PreviousQ;
            [FieldOffset(0x50)] public float PendingQ;
            [FieldOffset(0x54)] public uint PendingQStatus;
            [FieldOffset(0x58)] public int PendingQValid;
            [FieldOffset(0x5C)] public float PreviousP;

            // ---- integer pipeline / flag commit ----
            [FieldOffset(0x64)] public int VIRegNumber;
            [FieldOffset(0x68)] public int VIOldValue;
            [FieldOffset(0x6C)] public uint CommittedMac;
            [FieldOffset(0x70)] public uint CommittedStatus;
            [FieldOffset(0x74)] public uint CommittedClip;
            [FieldOffset(0x78)] public long CommittedFlagReady;
            [FieldOffset(0x80)] public long CommittedClipReady;
            [FieldOffset(0x88)] public int SuppressLowerVectorWrite;
            // A merged batch whose last packet is the transfer's EOP packet: its qwords
            // (MergeFinal set for the flush, which then publishes with MergeMode 2).
            [FieldOffset(0x8C)] public int XgkickMergeEop;

            // ---- XGKICK ----
            // The chain runs only while no transfer is in flight; an XGKICK pair records
            // its request here and leaves, so the GIF hand-off never happens inside native
            // code. XgkickEnabled is the entry gate.
            [FieldOffset(0x90)] public uint XgkickQwordAddress;
            [FieldOffset(0x94)] public int XgkickQwordsRemaining;
            [FieldOffset(0x98)] public int XgkickEndPacket;
            [FieldOffset(0x9C)] public int XgkickCountPending;
            [FieldOffset(0xA0)] public int XgkickCycleCredit;
            [FieldOffset(0xA4)] public uint XgkickRequestAddress;
            [FieldOffset(0xA8)] public int XgkickRequestPending;
            // Set by the per-cycle routine once a qword's worth of credit is paid
            // for, so the host does the paced GIF hand-off and nothing else.
            [FieldOffset(0xAC)] public int XgkickDrainDue;

            // The staging buffer's fill level, and its pinned base. The buffer is
            // written by the emitted transfer loop, so both live here rather than as
            // managed fields; it is never reallocated, so the pin is permanent.
            [FieldOffset(0x228)] public int XgkickStagingQwords;
            [FieldOffset(0xB4)] public int XgkickMergeFinal;
            [FieldOffset(0x220)] public ulong XgkickStagingBase;

            // The GIF's own emitted PATH1 admission entry, published by the GIF when
            // it builds it. The emitted drain calls straight through this slot, so
            // neither side has to exist before the other.
            [FieldOffset(0xC0)] public ulong GifCanAcceptPath1;

            // The drain's loop-carried values. They were RSP-relative frame slots, which
            // only worked while the drain ran on the chain's own frame; it is a callable
            // routine now and adjusts RSP for its own calls, so they live here instead.
            [FieldOffset(0xC8)] public int XgkickStreamed;
            [FieldOffset(0xCC)] public int XgkickTransferable;
            [FieldOffset(0xD0)] public int XgkickBoundary;
            // The GIF's admission as the drain last read it, while nothing can have closed
            // it since: 1 = the whole FIFO free (no limit), 0 = read it again. Only this
            // run's own publishes can close it, so each publish and each run entry clear
            // it. Allowed is 0 where the GIF runs beside VU1 (thread mode): never kept.
            [FieldOffset(0xD4)] public int XgkickAdmissionOpen;
            [FieldOffset(0xD8)] public int XgkickAdmissionAllowed;
            // smartV2: where the transfer can still read data memory -- from ExtentStart, the
            // cursor when it was walked, to the end of the EOP packet the tags lead to, in
            // qwords (ExtentLen; -1 = not walked). A store outside it changes nothing the
            // transfer takes. Walked again after any store inside it (that store may be a tag).
            [FieldOffset(0xDC)] public int XgkickExtentStart;

            // ---- per-cycle gate block ----
            // These are read by the chain as THREE 8-byte loads OR'd together, so
            // they must stay adjacent, in this order, and 8-byte aligned. Moving or
            // separating any of them silently breaks that gate. Placed here rather
            // than where they used to sit (0x3C/0x60) because 0x3C is 4-mod-8, which
            // made both of the old 64-bit loads unaligned. Savestates address every
            // field of this struct by name, so the move does not affect them.
            [FieldOffset(0xE0)] public int WaitForQ;
            [FieldOffset(0xE4)] public int WaitForP;
            [FieldOffset(0xE8)] public int QBusyCycles;
            [FieldOffset(0xEC)] public int PBusyCycles;
            [FieldOffset(0xF0)] public int VIBackupCycles;
            [FieldOffset(0xF4)] public int XgkickEnabled;

            // ---- this unit's own clock ----
            // Count is the EE's COUNT as of the last time this unit was level with it. What
            // the unit owes the EE is therefore the modular distance eeCount - Count, and
            // nothing anywhere accumulates it: there is no counter to settle, no per-EE-
            // instruction increment, and no way for two tallies to disagree. A launch sets
            // Count level with the EE so a program never inherits debt from EE time that
            // ran before it started. COUNT is 32 bits and wraps, which is exactly why the
            // two are equalised at launch -- the subtraction in that order is the true
            // forward distance for any gap under 2^31, and a sync is nowhere near that.
            [FieldOffset(0xF8)] public uint Count;
            [FieldOffset(0xFC)] public int XgkickMarkRest;

            // ---- smartVU clock ----
            // Only the smart chain touches these. Inside a run it keeps no per-cycle
            // state at all: R10 counts down to SmartEventLimit, so "now" is always
            // SmartEventLimit - R10, and everything that used to tick every cycle is
            // brought up to "now" only where something reads it.
            [FieldOffset(0x100)] public ulong SmartResume;     // where the run left off, 0 = dispatch by Position
            [FieldOffset(0x108)] public ulong SmartEventLimit;  // the cycle R10 reaches zero at
            [FieldOffset(0x110)] public ulong SmartLimit;       // the cycle this invocation runs to
            [FieldOffset(0x118)] public ulong SmartAgeCycle;    // cycle Q/P/VI-backup countdowns are current to
            [FieldOffset(0x120)] public long SmartFlagDelta;   // flagCycle - cycle, fixed for the run
            [FieldOffset(0x128)] public ulong SmartXgBase;      // cycle the XGKICK credit is current to
            [FieldOffset(0x130)] public long SmartTemp;
            // SmartEventLimit + SmartFlagDelta + 4, set with every event limit: minus R10, the
            // flag cycle a result written now becomes readable at.
            [FieldOffset(0x138)] public long SmartFlagReadyBase;

            // The host's XMM9-XMM15 while a smart run holds VU registers in them. Seven
            // 16-byte slots from here to 0x1B0; the chain is not re-entrant, so one set.
            [FieldOffset(0x140)] public long SmartSavedXmm;

            // The VI backup as an absolute cycle inside a smart run: an integer result is
            // hidden from a branch while now < SmartViExpire. Converted from and back to
            // VIBackupCycles at the run's edges, so nothing outside smartVU sees it.
            [FieldOffset(0x1B0)] public ulong SmartViExpire;

            // Eight flag latches (0x1C0-0x1DF): a CLIP or MAC producer whose value some reader
            // was resolved to at compile time also stores it here, and that reader loads it
            // instead of scanning the four-deep flag pipe.
            [FieldOffset(0x1C0)] public uint FlagLatch;

            // A smart run keeps its program's hottest VF registers only in XMM9-XMM15: no
            // store per write. SmartCacheMap points at the running program's seven target
            // addresses (VF slots, or SmartCacheDummy for an unused register); every flush
            // -- leaving, and before an in-run event resumes through a reload -- stores the
            // registers through it. 0 = nothing cached.
            [FieldOffset(0x1E0)] public ulong SmartCacheMap;
            // smartV2: the unit's row table (SmartV2_IndexEntry[2048]); the prebuilt exits
            // and dispatch read it.
            [FieldOffset(0x1E8)] public ulong SmartV2Table;
            [FieldOffset(0x1F0)] public ulong SmartCacheDummy;

            // Where an in-run event carries on when it does not leave: straight back into
            // the code, registers intact (0 = through the SmartResume reload, after a flush).
            [FieldOffset(0x200)] public ulong SmartCarryOn;

            // Exact requested-cycle smartVU: when a run ends in the middle of a
            // compile-time FMAC stall, the cycles already paid cannot be charged again
            // on the next invocation. This holds the remaining static cost for the pair
            // at Position, including its eventual issue cycle. Zero is the overwhelmingly
            // common case and takes no hot-path work inside specialized graphs.
            [FieldOffset(0x208)] public int SmartRequestedStallLeft;

            // XGKICK packet merging (the drain): whole packets deferred into one publication,
            // their first qword address and count; MergeMode tells the GIF publish to stop at
            // a packet boundary a separate publication would have met differently, and how many
            // qwords it took (PublishTaken).
            [FieldOffset(0x20C)] public int XgkickMergeQwords;
            [FieldOffset(0x210)] public int XgkickMergeStart;
            [FieldOffset(0x214)] public int XgkickMergeMode;
            [FieldOffset(0x218)] public int XgkickPublishTaken;
            // After a rewind: the qword address + 1 of the packet the publish gave back first,
            // which goes out on its own (0 = none) -- else it would be deferred again, forever.
            [FieldOffset(0x21C)] public int XgkickMergeSkip;
            // smartV2: the cycle of the last store the drain did not have to run before, counted
            // back from SmartEventLimit + XgkickMarkBias (0 = none). The per-store drains would have run there: the next event,
            // XGKICK or exit replays that drain first, with the credit of that cycle, so every
            // point outside the run sees the transfer exactly where they would have left it.
            // MarkRest holds the credit paid after the mark across the replay.
            [FieldOffset(0xB8)] public ulong XgkickMarkTime;
            [FieldOffset(0xB0)] public int XgkickExtentLen;
            // The merged batch's last deferred packet that is not the EOP packet: its qword
            // offset from XgkickMergeStart. The GIF publish hands the packets before it to the
            // GS worker as one record and walks only this one (and the EOP packet) itself.
            [FieldOffset(0x22C)] public int XgkickMergeLast;

            // When the last program stopped, on VU1's own clock, and whether that is still
            // the start a waiting VIF launch takes (VU1.StopCount/StopCountValid). Clear of
            // the flag latches: latches 4-5 (0x1D0-0x1D7) once shared these two fields.
            [FieldOffset(0x230)] public uint StopCount;
            [FieldOffset(0x234)] public int StopCountValid;
            // smartV2: how many pairs past the address its image was compiled at the program
            // that was entered last sits. One image serves every address a program is loaded
            // at; the entry stubs of a placement set this, and the image adds it to every VU1
            // code address it hands out.
            [FieldOffset(0x238)] public int SmartImageDelta;
            // smartV2, one invocation: its exit block, and the COUNT its budget ends at.
            [FieldOffset(0x240)] public ulong SmartExit;
            [FieldOffset(0x248)] public int SmartCountTarget;

        }
    }
}
