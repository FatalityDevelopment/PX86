using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU0
{
    public partial class VU0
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

        // Process-lifetime execution state, shared byte for byte between the
        // interpreter and the recompiler's chain. The same layout as VU1's, minus
        // the XGKICK block: VU0 has no PATH1, so its XGKICK is a no-op and there is
        // no GIF hand-off to model. VU0's M bit stays in v0registers.mBitBreak,
        // where the EE JIT's macro gate already reads it.
        [StructLayout(LayoutKind.Explicit, Size = 0x340)]
        public unsafe struct RuntimeState
        {
            // ---- execution ----
            [FieldOffset(0x00)] public int Running;
            [FieldOffset(0x04)] public int Stalled;
            [FieldOffset(0x08)] public int InRun;
            [FieldOffset(0x0C)] public uint CyclesRan;     // published by the chain's exit block
            [FieldOffset(0x10)] public uint CycleLimit;    // invocation budget, read by the entry block
            [FieldOffset(0x14)] public int ExitReason;    // VU0_JITx86.ExitReason

            // ---- branching ----
            [FieldOffset(0x18)] public int BranchPending;
            [FieldOffset(0x1C)] public uint BranchTarget;
            [FieldOffset(0x20)] public int DelayBranchPending;
            [FieldOffset(0x24)] public uint DelayBranchTarget;
            [FieldOffset(0x28)] public int BranchDelaySlotActive;
            [FieldOffset(0x2C)] public uint BranchDelaySlotTarget;

            // ---- pair bit state ----
            // EndsAfterPair is the E-bit latch: the pair carrying the E bit still runs
            // its delay pair, so the chain records the stop and acts one pair later.
            [FieldOffset(0x30)] public int EndsAfterPair;
            [FieldOffset(0x34)] public int TBitPending;
            [FieldOffset(0x38)] public int DBitPending;

            // ---- FDIV (Q) and EFU (P) pipelines ----
            [FieldOffset(0x4C)] public float PreviousQ;
            [FieldOffset(0x50)] public float PendingQ;
            [FieldOffset(0x54)] public uint PendingQStatus;
            [FieldOffset(0x58)] public int PendingQValid;
            [FieldOffset(0x5C)] public float PreviousP;

            // ---- integer pipeline ----
            [FieldOffset(0x64)] public int VIRegNumber;
            [FieldOffset(0x68)] public int VIOldValue;
            [FieldOffset(0x6C)] public int SuppressLowerVectorWrite;

            // ---- FMAC interlock pipe ----
            // Shared by micro and macro mode. It used to sit outside the pinned
            // register block because only the interpreter read it; the chain reads
            // it every cycle, so it belongs here with the rest of the state.
            [FieldOffset(0x70)] public FmacPipe FmacPipeState;

            // ---- per-cycle gate block ----
            // These are read by the chain as THREE 8-byte loads OR'd together, so
            // they must stay adjacent, in this order, and 8-byte aligned. Moving or
            // separating any of them silently breaks that gate. Placed here rather
            // than where they used to sit (0x3C/0x60) because 0x3C is 4-mod-8, which
            // made both of the old 64-bit loads unaligned. Savestates address every
            // field of this struct by name, so the move does not affect them.
            [FieldOffset(0x90)] public int WaitForQ;
            [FieldOffset(0x94)] public int WaitForP;
            [FieldOffset(0x98)] public int QBusyCycles;
            [FieldOffset(0x9C)] public int PBusyCycles;
            [FieldOffset(0xA0)] public int VIBackupCycles;
            // Padding, always zero, so the third gate load reads a known
            // quantity beside VIBackupCycles instead of a live field.
            [FieldOffset(0xA4)] public int PipeGateReserved;

            // ---- this unit's own clock ----
            // Count is the EE's COUNT as of the last time this unit was level with it. What
            // the unit owes the EE is therefore the modular distance eeCount - Count, and
            // nothing anywhere accumulates it: there is no counter to settle, no per-EE-
            // instruction increment, and no way for two tallies to disagree. A launch sets
            // Count level with the EE so a program never inherits debt from EE time that
            // ran before it started. COUNT is 32 bits and wraps, which is exactly why the
            // two are equalised at launch -- the subtraction in that order is the true
            // forward distance for any gap under 2^31, and a sync is nowhere near that.
            [FieldOffset(0xA8)] public uint Count;

            // ---- macro-mode pipeline clock ----
            [FieldOffset(0x80)] public uint MacroPipeCount;
            [FieldOffset(0x84)] public uint MacroPipeClockValid;

            // ---- smartV2 (vu0 mode 3) run state ----
            // Host bookkeeping of one native run, never architectural: savestates do not
            // carry it and a reset clears it. Every field is rebuilt by the chain's entry
            // (or cleared when nothing may be resumed), so the EE reading and writing VU0
            // between two runs never meets a value cached across the boundary.
            [FieldOffset(0xB0)] public ulong SmartResume;      // where the last run left off, 0 = dispatch by Position
            [FieldOffset(0xB8)] public ulong SmartEventLimit;  // the cycle R10 reaches zero at
            [FieldOffset(0xC0)] public ulong SmartLimit;       // the cycle this invocation runs to
            [FieldOffset(0xC8)] public ulong SmartAgeCycle;    // cycle the Q/P countdowns are current to
            [FieldOffset(0xD0)] public long SmartFlagDelta;    // flagCycle - cycle, fixed for the run
            [FieldOffset(0xD8)] public ulong SmartViExpire;    // cycle the VI backup window closes at
            [FieldOffset(0xE0)] public ulong SmartCacheMap;    // the running program's cached-VF home slots, 0 = none
            [FieldOffset(0xE8)] public ulong SmartCarryOn;     // in-run continuation of an event, 0 = through the reload
            // The EE gate's touch-distance row while VU0 is parked in a spin loop, 0 = the
            // row of the pair at Position. See VU0_V2.SpinGateRow.
            [FieldOffset(0xF0)] public ulong SmartGateRow;
            // Where unused cached-XMM slots flush to (VU0 caches none; the builder's map
            // stays for its shape).
            [FieldOffset(0x100)] public ulong SmartCacheDummy;
            // VF registers (bit per register) something outside a run may have left out of
            // range: the EE's macro transfers and ops OR in what they may write. A run that
            // re-enters fast code assuming a register in range checks this first, and its
            // cold verify clears the bits of registers that are in range after all.
            [FieldOffset(0x108)] public uint SmartVfMaybeRaw;
            // Set by a run's exit when, from the pair it stopped before (ParkPos, the
            // Position), VU0 parks in a spin on the VI values it holds: that pair's
            // VU0_V2.ParkRows row, which the EE's macro gate may read like a parked row while
            // Position is still ParkPos. 0 = none. Anything else that can write a VU0 VI
            // between runs (every macro op but the four transfers and BC2) clears it.
            [FieldOffset(0x110)] public ulong ParkRow;
            [FieldOffset(0x118)] public uint ParkPos;

            // ---- EE writes awaiting VU0's time ----
            // A QMTC2 / LQC2 / CTC2-to-VI whose register VU0 may still reach before the EE's
            // time no longer levels VU0 on the spot: the EE's macro gate records the time and
            // the register's old value here and the write lands at once. The next run puts
            // the old values back, runs to each recorded time in turn, re-applies what the EE
            // wrote there, and carries on: what that many separate syncs did, in one
            // invocation. Host bookkeeping, emptied by every run; never architectural.
            [FieldOffset(0x120)] public int PendingWrites;     // entries recorded
            [FieldOffset(0x124)] public int PendingNext;       // next entry to re-apply in a run
            [FieldOffset(0x128)] public uint PendingTarget;    // where the invocation itself runs to
            [FieldOffset(0x12C)] public uint PendingRan;       // cycles run by the earlier segments
            [FieldOffset(0x130)] public int PendingRelative;   // 1: the invocation's budget counts from its last segment (Finish/Wait)
            // 16 entries of 32 bytes: +0 EE time, +4 register (0-31 VF, 32 + n VI n), +16 value.
            [FieldOffset(0x140)] public fixed byte PendingEntries[PendingCapacity * PendingEntrySize];
        }
        internal const int PendingCapacity = 16;
        internal const int PendingEntrySize = 32;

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

        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct VU_Macro_AsmStructure
        {
            [FieldOffset(0)] public byte b1;
            [FieldOffset(1)] public byte b2;
            [FieldOffset(2)] public byte b3;
            [FieldOffset(3)] public byte b4;

            [FieldOffset(0)] public short sImmediate;
            [FieldOffset(0)] public ushort uImmediate;

            [FieldOffset(0)] public int i32;
            [FieldOffset(0)] public uint u32;

            public int COP2() { return (int)((u32 >> 26) & 0x3F); }
            public int CO() { return (int)((u32 >> 25) & 0x01); }

            public int Dest() { return (int)((u32 >> 21) & 0x0F); }

            public int Ft() { return (int)((u32 >> 16) & 0x1F); }
            public int Fs() { return (int)((u32 >> 11) & 0x1F); }
            public int Fd() { return (int)((u32 >> 6) & 0x1F); }

            public int It() { return (int)((u32 >> 16) & 0x1F); }
            public int Is() { return (int)((u32 >> 11) & 0x1F); }
            public int Id() { return (int)((u32 >> 6) & 0x1F); }

            public int Rt() { return (int)((u32 >> 16) & 0x1F); }
            public int Rd() { return (int)((u32 >> 11) & 0x1F); }

            public int Func() { return (int)(u32 & 0x3F); }
            public int VFunc11() { return (int)(u32 & 0x7FF); }

            public int Ftf() { return (int)((u32 >> 23) & 0x03); }
            public int Fsf() { return (int)((u32 >> 21) & 0x03); }

            public short Imm16() { return (short)(u32 & 0xFFFF); }
            public ushort UImm16() { return (ushort)(u32 & 0xFFFF); }
            public int Imm5()
            {
                return (int)((u32 >> 6) & 0x1F);
            }

            public int Imm15()
            {
                uint hi = (u32 >> 21) & 0x0F;
                uint lo = u32 & 0x7FF;
                return (int)((hi << 11) | lo);
            }

            public int Offset16() { return (short)(u32 & 0xFFFF); }
            public int Base() { return (int)((u32 >> 21) & 0x1F); } // LQC2/SQC2 base

            public bool IBit() { return (u32 & 0x1) != 0; } // QMFC2.i / QMTC2.i / CFC2.i / CTC2.i
        }

        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct VU_MicroUpper_AsmStructure
        {
            [FieldOffset(0)] public byte b1;
            [FieldOffset(1)] public byte b2;
            [FieldOffset(2)] public byte b3;
            [FieldOffset(3)] public byte b4;

            [FieldOffset(0)] public short sImmediate;
            [FieldOffset(0)] public ushort uImmediate;

            [FieldOffset(0)] public int i32;
            [FieldOffset(0)] public uint u32;

            public bool IBit() { return ((u32 >> 31) & 1) != 0; }
            public bool EBit() { return ((u32 >> 30) & 1) != 0; }
            public bool MBit() { return ((u32 >> 29) & 1) != 0; }
            public bool DBit() { return ((u32 >> 28) & 1) != 0; }
            public bool TBit() { return ((u32 >> 27) & 1) != 0; }

            public int Dest() { return (int)((u32 >> 21) & 0x0F); }

            public int Ft() { return (int)((u32 >> 16) & 0x1F); }
            public int Fs() { return (int)((u32 >> 11) & 0x1F); }
            public int Fd() { return (int)((u32 >> 6) & 0x1F); }

            public int Func() { return (int)(u32 & 0x3F); }
            public int Func11() { return (int)(u32 & 0x7FF); }
        }
        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct VU_MicroLower_AsmStructure
        {
            [FieldOffset(0)] public byte b1;
            [FieldOffset(1)] public byte b2;
            [FieldOffset(2)] public byte b3;
            [FieldOffset(3)] public byte b4;

            [FieldOffset(0)] public short sImmediate;
            [FieldOffset(0)] public ushort uImmediate;

            [FieldOffset(0)] public int i32;
            [FieldOffset(0)] public uint u32;

            public int Op7() { return (int)((u32 >> 25) & 0x7F); }
            public int LowerOp() { return Op7(); }

            public int Dest() { return (int)((u32 >> 21) & 0x0F); }

            public int Ft() { return (int)((u32 >> 16) & 0x1F); }
            public int Fs() { return (int)((u32 >> 11) & 0x1F); }

            public int It() { return (int)((u32 >> 16) & 0x0F); }
            public int Is() { return (int)((u32 >> 11) & 0x0F); }
            public int Id() { return (int)((u32 >> 6) & 0x0F); }

            public int Ftf() { return (int)((u32 >> 23) & 0x03); }
            public int Fsf() { return (int)((u32 >> 21) & 0x03); }

            public int Func() { return (int)(u32 & 0x3F); }
            public int Func11() { return (int)(u32 & 0x7FF); }

            public int Imm5()
            {
                uint value = (u32 >> 6) & 0x1F;
                return (value & 0x10) != 0 ? (int)(value | 0xFFFFFFE0) : (int)value;
            }

            public int Imm11()
            {
                uint value = u32 & 0x7FF;
                return (value & 0x400) != 0 ? (int)(value | 0xFFFFF800) : (int)value;
            }

            public int Imm12()
            {
                uint value = u32 & 0xFFF;
                return (value & 0x800) != 0 ? (int)(value | 0xFFFFF000) : (int)value;
            }

            public int Imm15()
            {
                uint hi = (u32 >> 21) & 0x0F;
                uint lo = u32 & 0x7FF;
                return (int)((hi << 11) | lo);
            }

            public uint Imm24()
            {
                return u32 & 0x00FFFFFF;
            }

            public short Imm16() { return (short)(u32 & 0xFFFF); }
            public ushort UImm16() { return (ushort)(u32 & 0xFFFF); }
        }
    }
}
