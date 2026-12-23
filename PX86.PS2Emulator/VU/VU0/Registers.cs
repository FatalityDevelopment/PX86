using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU0
{
    [InlineArray(32)]
    public struct VU0_VFBuffer
    {
        private VU0.Vector4 _element0;
    }

    [InlineArray(16)]
    public struct VU0_VIBuffer
    {
        private short _element0;
    }

    [InlineArray(4)]
    public struct VU0_FlagPipeU32
    {
        private uint _element0;
    }

    [InlineArray(4)]
    public struct VU0_FlagPipeI64
    {
        private long _element0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VectorUnit_Registers
    {
        public VU0_VFBuffer VF;
        public VU0_VIBuffer VI;
        public VU0.Vector4 ACC;

        public float I;
        public uint IRaw;
        public float Q;
        public float P;
        public uint R;

        public uint STATUS;
        public uint MAC;
        public uint CLIP;

        public uint position;
        public uint TPC;
        public uint CMSAR0;
        public uint FBRST;
        public uint VPU_STAT;
        public uint CMSAR1;
        public ushort TOP;
        public ushort ITOP;

        public VU0_FlagPipeU32 macFlagPipe;
        public VU0_FlagPipeU32 statusFlagPipe;
        public VU0_FlagPipeI64 flagReadyCycle;
        public VU0_FlagPipeU32 clipFlagPipe;
        public VU0_FlagPipeI64 clipReadyCycle;
        public int nextFlagWrite;
        public int nextClipWrite;
        public long flagCycle;
        public uint cop2Condition;
        // CTC2 requests aimed at VU1, raised by the macro CTC2 bodies (interpreter and JIT)
        // and consumed by VU1.Run: bit0 = start at vu1StartAddress (CMSAR1), bit1 = reset
        // (FBRST 0x200). Lives in the pinned register block so both paths write the same
        // word without any call; the block is dumped whole, so the savestate layout is unchanged.
        public uint vu1Control;
        public uint vu1StartAddress;
        public uint mBitBreak;
        // Last flag-pipe entries that reached their ready cycle (see FindReadyFlagInstance):
        // a read while all 4 ring slots are still in flight returns these. Pinned so the
        // JIT's EmitFillVu0FlagPipes refreshes them together with the rings; they fill the
        // 32 spare bytes of RAM.CPU_REGISTERS_VU0 (800). Old saves hold 0 here (LoadState).
        public uint committedMac;
        public uint committedStatus;
        public uint committedClip;
        public uint committedPad;
        public long committedFlagReady;
        public long committedClipReady;
    }

    public unsafe partial class VU0
    {
        public int Position
        {
            get
            {
                return (int)v0registers->position << 2;
            }
            set
            {
                v0registers->position = (uint)(value >> 2);
            }
        }
        internal int CurrentInstructionPosition;

        public FloatConverter FConvert;

        public bool Vu1ControlPending => v0registers->vu1Control != 0;

        // Stopped, VU0 has nothing in flight: the registers are what is visible (the EE's macros
        // write only them; ResumeMicro and StartMicro fill the pipe).
        public uint StatusFlag
        {
            get
            {
                if (!Running)
                    return v0registers->STATUS;
                int i = FindReadyFlagInstance();
                return i >= 0 ? v0registers->statusFlagPipe[i] : v0registers->committedStatus;
            }
            set
            {
                v0registers->STATUS = value;
                FillFlagPipe(v0registers->MAC, v0registers->STATUS);
            }
        }

        public uint MACFlag
        {
            get
            {
                if (!Running)
                    return v0registers->MAC;
                int i = FindReadyFlagInstance();
                return i >= 0 ? v0registers->macFlagPipe[i] : v0registers->committedMac;
            }
            set
            {
                v0registers->MAC = value;
                FillFlagPipe(v0registers->MAC, v0registers->STATUS);
            }
        }

        public uint ClipFlag
        {
            get
            {
                int i = FindReadyClipInstance();
                return i >= 0 ? v0registers->clipFlagPipe[i] : v0registers->committedClip;
            }
        }


        public VU_Macro_AsmStructure macroStruct;
        public VU_MicroLower_AsmStructure lowerStruct;
        public VU_MicroUpper_AsmStructure upperStruct;

        public VectorUnit_Registers* v0registers;

        // Process-lifetime execution state, shared with the recompiler's chain.
        // Every field below is a view onto it -- there is no second copy, and the
        // EE JIT's Running/Stalled/QBusy/PBusy pointers are taken from here too.
        public RuntimeState* runState;

        public bool Running { get => runState->Running != 0; set => runState->Running = value ? 1 : 0; }
        public bool Stalled { get => runState->Stalled != 0; set => runState->Stalled = value ? 1 : 0; }

        public int QBusyCycles { get => runState->QBusyCycles; set => runState->QBusyCycles = value; }
        public int PBusyCycles { get => runState->PBusyCycles; set => runState->PBusyCycles = value; }
        public float PreviousQ { get => runState->PreviousQ; set => runState->PreviousQ = value; }
        public float PendingQ { get => runState->PendingQ; set => runState->PendingQ = value; }
        public uint PendingQStatus { get => runState->PendingQStatus; set => runState->PendingQStatus = value; }
        public bool PendingQValid { get => runState->PendingQValid != 0; set => runState->PendingQValid = value ? 1 : 0; }
        public float PreviousP { get => runState->PreviousP; set => runState->PreviousP = value; }
        public bool WaitForQ { get => runState->WaitForQ != 0; set => runState->WaitForQ = value ? 1 : 0; }
        public bool WaitForP { get => runState->WaitForP != 0; set => runState->WaitForP = value ? 1 : 0; }

        // COP2 branch condition lives inside the pinned VU0 register file so the
        // x86 recompiler reads it through the one authoritative VU0 base + offset.
        public bool COP2Condition
        {
            get => v0registers->cop2Condition != 0;
            set => v0registers->cop2Condition = value ? 1u : 0u;
        }

        public bool BranchPending { get => runState->BranchPending != 0; set => runState->BranchPending = value ? 1 : 0; }
        public uint BranchTarget { get => runState->BranchTarget; set => runState->BranchTarget = value; }
        public bool DelayBranchPending { get => runState->DelayBranchPending != 0; set => runState->DelayBranchPending = value ? 1 : 0; }
        public uint DelayBranchTarget { get => runState->DelayBranchTarget; set => runState->DelayBranchTarget = value; }
        internal bool BranchDelaySlotActive { get => runState->BranchDelaySlotActive != 0; set => runState->BranchDelaySlotActive = value ? 1 : 0; }
        internal uint BranchDelaySlotTarget { get => runState->BranchDelaySlotTarget; set => runState->BranchDelaySlotTarget = value; }
        internal int VIBackupCycles { get => runState->VIBackupCycles; set => runState->VIBackupCycles = value; }

        internal int VIRegNumber { get => runState->VIRegNumber; set => runState->VIRegNumber = value; }
        internal short VIOldValue { get => (short)runState->VIOldValue; set => runState->VIOldValue = value; }
        public bool EBitPending { get => runState->EndsAfterPair != 0; set => runState->EndsAfterPair = value ? 1 : 0; }
        public bool TBitPending { get => runState->TBitPending != 0; set => runState->TBitPending = value ? 1 : 0; }
        public bool DBitPending { get => runState->DBitPending != 0; set => runState->DBitPending = value ? 1 : 0; }
        internal bool SuppressLowerVectorWrite { get => runState->SuppressLowerVectorWrite != 0; set => runState->SuppressLowerVectorWrite = value ? 1 : 0; }

        // Blittable shared VU0 FMAC interlock state used by both micro and macro mode.
        // The pinned VU0 register block is already exactly 800 bytes, so keep this outside
        // that layout on the interpreter pass; the JIT pass can bind this same 16-byte state.
        public ref FmacPipe FmacPipeState => ref runState->FmacPipeState;

        // Macro-mode pipeline clock. COUNT is advanced by 6 per EE instruction in the
        // current EE timing model; this timestamp lets COP2 lazily age VU0 hardware
        // pipelines without touching every ordinary EE instruction. Primitive fields
        // only so the state remains blittable/JIT-friendly.
        public uint MacroPipeCount { get => runState->MacroPipeCount; set => runState->MacroPipeCount = value; }
        public uint MacroPipeClockValid { get => runState->MacroPipeClockValid; set => runState->MacroPipeClockValid = value; }
        internal const uint EeCountPerVuCycle = 1u;

        public uint[] CodeMem = null;
        public uint[] DataMem = null;

        public ulong* execRAM = null;

        public void FlushRegisters()
        {
            //v0registers = default;
            v0registers->VF[0].w = 1.0f;
            v0registers->R = 0x3F800000;

            FillFlagPipe(v0registers->MAC, v0registers->STATUS);

            Running = false;
            Stalled = false;

            QBusyCycles = 0;
            PBusyCycles = 0;
            PreviousQ = 0.0f;
            PendingQ = 0.0f;
            PendingQStatus = 0;
            PendingQValid = false;
            PreviousP = 0.0f;
            WaitForQ = false;
            WaitForP = false;

            COP2Condition = false;

            BranchPending = false;
            BranchTarget = 0;
            DelayBranchPending = false;
            DelayBranchTarget = 0;
            BranchDelaySlotActive = false;
            BranchDelaySlotTarget = 0;
            VIBackupCycles = 0;
            VIRegNumber = 0;
            VIOldValue = 0;

            EBitPending = false;
            TBitPending = false;
            DBitPending = false;
            SuppressLowerVectorWrite = false;
            FmacPipeState = default;
            MacroPipeCount = 0;
            MacroPipeClockValid = 0;
        }

        private void FillFlagPipe(uint mac, uint status)
        {
            for (int i = 0; i < 4; i++)
            {
                v0registers->macFlagPipe[i] = mac;
                v0registers->statusFlagPipe[i] = status;
                v0registers->flagReadyCycle[i] = v0registers->flagCycle;
                v0registers->clipFlagPipe[i] = v0registers->CLIP;
                v0registers->clipReadyCycle[i] = v0registers->flagCycle;
            }

            v0registers->nextFlagWrite = 0;
            v0registers->nextClipWrite = 0;
            v0registers->committedMac = mac;
            v0registers->committedStatus = status;
            v0registers->committedClip = v0registers->CLIP;
            v0registers->committedFlagReady = v0registers->flagCycle;
            v0registers->committedClipReady = v0registers->flagCycle;
        }

        private int FindReadyFlagInstance()
        {
            int best = -1;
            long bestReady = long.MinValue;

            // Newest slot first with a strict compare: entries that share a ready cycle
            // (every macro-mode publication is ready == flagCycle) resolve to the most
            // recent write instead of the highest slot index.
            for (int k = 0; k < 4; k++)
            {
                int i = (v0registers->nextFlagWrite - 1 - k) & 3;
                long ready = v0registers->flagReadyCycle[i];
                if (ready <= v0registers->flagCycle && ready > bestReady)
                {
                    best = i;
                    bestReady = ready;
                }
            }

            return best;
        }

        private int FindReadyClipInstance()
        {
            int best = -1;
            long bestReady = long.MinValue;

            // Newest slot first with a strict compare: entries that share a ready cycle
            // (every macro-mode publication is ready == flagCycle) resolve to the most
            // recent write instead of the highest slot index.
            for (int k = 0; k < 4; k++)
            {
                int i = (v0registers->nextClipWrite - 1 - k) & 3;
                long ready = v0registers->clipReadyCycle[i];
                if (ready <= v0registers->flagCycle && ready > bestReady)
                {
                    best = i;
                    bestReady = ready;
                }
            }

            return best;
        }

        internal void AdvanceFlagCycle(int cycles = 1)
        {
            v0registers->flagCycle += cycles;
            VIBackupCycles = VIBackupCycles > cycles ? VIBackupCycles - cycles : 0;
            long _now = v0registers->flagCycle;
            for (int i = 0; i < 4; i++)
            {
                long r = v0registers->flagReadyCycle[i];
                if (r <= _now && r > v0registers->committedFlagReady)
                {
                    v0registers->committedFlagReady = r;
                    v0registers->committedMac = v0registers->macFlagPipe[i];
                    v0registers->committedStatus = v0registers->statusFlagPipe[i];
                }
                long c = v0registers->clipReadyCycle[i];
                if (c <= _now && c > v0registers->committedClipReady)
                {
                    v0registers->committedClipReady = c;
                    v0registers->committedClip = v0registers->clipFlagPipe[i];
                }
            }
        }

        private void AdvanceQPipe(int cycles)
        {
            if (cycles <= 0 || QBusyCycles <= 0)
                return;

            if (cycles < QBusyCycles)
            {
                QBusyCycles -= cycles;
                return;
            }

            QBusyCycles = 0;
            if (!PendingQValid)
                return;

            v0registers->Q = PendingQ;

            // FDIV completion affects only STATUS D/I current + sticky state.
            // It must NOT destroy pending FMAC/MAC/STATUS/CLIP pipeline entries.
            uint qStatus = PendingQStatus & 0xC30u;

            v0registers->STATUS =
                (v0registers->STATUS & 0xFCFu) | qStatus;

            // Pending FMAC STATUS snapshots must inherit the current FDIV D/I state
            // when they eventually become visible.
            for (int i = 0; i < 4; i++)
            {
                v0registers->statusFlagPipe[i] =
                    (v0registers->statusFlagPipe[i] & 0xFCFu) | qStatus;
            }

            PendingQValid = false;
        }

        private void FlushQPipe()
        {
            if (!PendingQValid)
            {
                QBusyCycles = 0;
                return;
            }

            v0registers->Q = PendingQ;

            uint qStatus = PendingQStatus & 0xC30u;

            v0registers->STATUS =
                (v0registers->STATUS & 0xFCFu) | qStatus;

            for (int i = 0; i < 4; i++)
            {
                v0registers->statusFlagPipe[i] =
                    (v0registers->statusFlagPipe[i] & 0xFCFu) | qStatus;
            }

            PendingQValid = false;
            QBusyCycles = 0;
        }

        // Advance all VU0 hardware pipelines by elapsed VU cycles. This never
        // executes a micro/macro instruction and never moves the micro PC. Micro Run()
        // calls it with 1 per retired/stall cycle; macro mode calls it with the COUNT-
        // derived elapsed delta.
        internal void AdvancePipeline(int cycles)
        {
            if (cycles <= 0)
                return;

            // Preserve real event ordering while Q and the 4-cycle flag/FMAC pipes can
            // still interact. Current VU0 Q latency tops out at 13 cycles, so after 16
            // clock edges every short pipeline is drained and any remaining idle time can
            // be collapsed arithmetically instead of looping through a long EE gap.
            int exact = cycles > 16 ? 16 : cycles;
            for (int i = 0; i < exact; i++)
            {
                AdvanceFmacPipeline(1);
                AdvanceQPipe(1);
                if (PBusyCycles > 0)
                    PBusyCycles--;
                AdvanceFlagCycle(1);
            }

            int remaining = cycles - exact;
            if (remaining > 0)
            {
                AdvanceFmacPipeline(remaining);
                AdvanceQPipe(remaining);
                if (PBusyCycles > 0)
                    PBusyCycles = remaining >= PBusyCycles ? 0 : PBusyCycles - remaining;
                AdvanceFlagCycle(remaining);
            }

            if (QBusyCycles == 0)
                WaitForQ = false;
            if (PBusyCycles == 0)
                WaitForP = false;
        }
        private void QueueStatusFlagWrite(uint status)
        {
            v0registers->STATUS = status;

            long readyCycle = v0registers->flagCycle + 4;

            // Upper + lower FMAC/flag work from the same pair belongs to the same
            // four-cycle flag-pipeline position.
            int previous = (v0registers->nextFlagWrite + 3) & 3;

            if (v0registers->flagReadyCycle[previous] == readyCycle)
            {
                v0registers->statusFlagPipe[previous] = status;
                return;
            }

            int index = v0registers->nextFlagWrite & 3;

            v0registers->macFlagPipe[index] = v0registers->MAC;
            v0registers->statusFlagPipe[index] = status;
            v0registers->flagReadyCycle[index] = readyCycle;

            v0registers->nextFlagWrite = (index + 1) & 3;
        }

        private void FlushMicroPipelines()
        {
            // End-of-program flush: FDIV/Q becomes architecturally visible.
            FlushQPipe();

            // EFU handlers already store the pending result in P and expose PreviousP
            // while busy. Ending the microprogram makes the new P immediately visible.
            PBusyCycles = 0;
            PreviousP = v0registers->P;

            WaitForQ = false;
            WaitForP = false;

            // VI backup/hazard state does not survive completion of a microprogram.
            VIBackupCycles = 0;
            VIRegNumber = 0;
            VIOldValue = 0;
            FmacPipeState = default;

            // At E/T/D termination all outstanding FMAC/flag/CLIP results have drained.
            // At this point the direct registers contain the final issued state, so make
            // that state visible in every delayed flag slot.
            FillFlagPipe(v0registers->MAC, v0registers->STATUS);
        }
    }
}
