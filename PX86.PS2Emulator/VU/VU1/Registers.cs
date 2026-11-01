using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU1
{
    [InlineArray(32)]
    public struct VU1_VFBuffer
    {
        private VU1.Vector4 _element0;
    }

    [InlineArray(16)]
    public struct VU1_VIBuffer
    {
        private short _element0;
    }

    [InlineArray(4)]
    public struct VU1_FlagPipeU32
    {
        private uint _element0;
    }

    [InlineArray(4)]
    public struct VU1_FlagPipeI64
    {
        private long _element0;
    }

    // Consolidated VU1 register file. Every register a VU macro/micro instruction
    // touches (VF/VI/ACC/I/Q/P/R/STATUS/MAC/CLIP), plus the flag-pipeline latency
    // bookkeeping that models real VU MAC/STATUS/CLIP write delay, lives in one
    // blittable, fixed-layout struct so native x86 code can address the whole file
    // through a single base pointer instead of juggling one pinned array per group.
    [StructLayout(LayoutKind.Sequential)]
    public struct VectorUnit_Registers
    {
        public VU1_VFBuffer VF;
        public VU1_VIBuffer VI;
        public VU1.Vector4 ACC;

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

        public VU1_FlagPipeU32 macFlagPipe;
        public VU1_FlagPipeU32 statusFlagPipe;
        public VU1_FlagPipeI64 flagReadyCycle;
        public VU1_FlagPipeU32 clipFlagPipe;
        public VU1_FlagPipeI64 clipReadyCycle;
        public int nextFlagWrite;
        public int nextClipWrite;
        public long flagCycle;
        public uint cop2Condition;

        // Hardware FMAC RAW interlock state. Kept in the pinned/blittable register
        // block so the interpreter and future native VU core share one layout.
        public VU1.FmacPipe FmacPipe;
    }

    public unsafe partial class VU1
    {
        public int Position
        {
            get
            {
                return (int)v1registers->position << 2;
            }
            set
            {
                v1registers->position = (uint)(value >> 2);
            }
        }
        internal int CurrentInstructionPosition;

        public FloatConverter FConvert;

        public uint StatusFlag
        {
            get { int i = FindReadyFlagInstance(); return i >= 0 ? v1registers->statusFlagPipe[i] : CommittedStatus; }
            set
            {
                v1registers->STATUS = value;
                FillFlagPipe(v1registers->MAC, v1registers->STATUS);
            }
        }

        public uint MACFlag
        {
            get { int i = FindReadyFlagInstance(); return i >= 0 ? v1registers->macFlagPipe[i] : CommittedMac; }
            set
            {
                v1registers->MAC = value;
                FillFlagPipe(v1registers->MAC, v1registers->STATUS);
            }
        }

        public uint ClipFlag { get { int i = FindReadyClipInstance(); return i >= 0 ? v1registers->clipFlagPipe[i] : CommittedClip; } }


        public VectorUnit_Registers* v1registers;
        private GCHandle _vu1Pin;
        private GCHandle _xgkickStagingPin;

        // Execution state shared verbatim with the native chain (VU1.RuntimeState).
        // These are properties, not fields, so the interpreter and every recompiled
        // pair read and write the exact same memory -- nothing is marshalled at a
        // native entry or exit. Allocated in Init, before anything touches VU1.
        public RuntimeState* runState;

        public bool Running
        {
            get => runState->Running != 0;
            set => runState->Running = value ? 1 : 0;
        }
        public bool Stalled
        {
            get => runState->Stalled != 0;
            set => runState->Stalled = value ? 1 : 0;
        }

        public int QBusyCycles
        {
            get => runState->QBusyCycles;
            set => runState->QBusyCycles = value;
        }
        public int PBusyCycles
        {
            get => runState->PBusyCycles;
            set => runState->PBusyCycles = value;
        }
        public float PreviousQ
        {
            get => runState->PreviousQ;
            set => runState->PreviousQ = value;
        }
        public float PendingQ
        {
            get => runState->PendingQ;
            set => runState->PendingQ = value;
        }
        public uint PendingQStatus
        {
            get => runState->PendingQStatus;
            set => runState->PendingQStatus = value;
        }
        public bool PendingQValid
        {
            get => runState->PendingQValid != 0;
            set => runState->PendingQValid = value ? 1 : 0;
        }
        public float PreviousP
        {
            get => runState->PreviousP;
            set => runState->PreviousP = value;
        }
        public bool WaitForQ
        {
            get => runState->WaitForQ != 0;
            set => runState->WaitForQ = value ? 1 : 0;
        }
        public bool WaitForP
        {
            get => runState->WaitForP != 0;
            set => runState->WaitForP = value ? 1 : 0;
        }

        // COP2 branch condition lives inside the pinned VU1 register file so the
        // x86 recompiler reads it through the one authoritative VU1 base + offset.
        public bool COP2Condition
        {
            get => v1registers->cop2Condition != 0;
            set => v1registers->cop2Condition = value ? 1u : 0u;
        }

        internal uint Fbrst
        {
            get => v1registers->FBRST;
            set => v1registers->FBRST = value;
        }

        internal uint VpuStat
        {
            get => v1registers->VPU_STAT;
            set => v1registers->VPU_STAT = value;
        }

        public bool BranchPending
        {
            get => runState->BranchPending != 0;
            set => runState->BranchPending = value ? 1 : 0;
        }
        public uint BranchTarget
        {
            get => runState->BranchTarget;
            set => runState->BranchTarget = value;
        }
        public bool DelayBranchPending
        {
            get => runState->DelayBranchPending != 0;
            set => runState->DelayBranchPending = value ? 1 : 0;
        }
        public uint DelayBranchTarget
        {
            get => runState->DelayBranchTarget;
            set => runState->DelayBranchTarget = value;
        }
        internal bool BranchDelaySlotActive
        {
            get => runState->BranchDelaySlotActive != 0;
            set => runState->BranchDelaySlotActive = value ? 1 : 0;
        }
        internal uint BranchDelaySlotTarget
        {
            get => runState->BranchDelaySlotTarget;
            set => runState->BranchDelaySlotTarget = value;
        }
        internal int VIBackupCycles
        {
            get => runState->VIBackupCycles;
            set => runState->VIBackupCycles = value;
        }

        internal uint CommittedMac
        {
            get => runState->CommittedMac;
            set => runState->CommittedMac = value;
        }
        internal uint CommittedStatus
        {
            get => runState->CommittedStatus;
            set => runState->CommittedStatus = value;
        }
        internal uint CommittedClip
        {
            get => runState->CommittedClip;
            set => runState->CommittedClip = value;
        }
        internal long CommittedFlagReady
        {
            get => runState->CommittedFlagReady;
            set => runState->CommittedFlagReady = value;
        }
        internal long CommittedClipReady
        {
            get => runState->CommittedClipReady;
            set => runState->CommittedClipReady = value;
        }
        internal int VIRegNumber
        {
            get => runState->VIRegNumber;
            set => runState->VIRegNumber = value;
        }
        internal short VIOldValue
        {
            get => (short)runState->VIOldValue;
            set => runState->VIOldValue = value;
        }
        // The E bit stops the program one pair later, so this is the latch the chain
        // and the interpreter both act on after the delay pair retires.
        public bool EBitPending
        {
            get => runState->EndsAfterPair != 0;
            set => runState->EndsAfterPair = value ? 1 : 0;
        }
        public bool TBitPending
        {
            get => runState->TBitPending != 0;
            set => runState->TBitPending = value ? 1 : 0;
        }
        public bool DBitPending
        {
            get => runState->DBitPending != 0;
            set => runState->DBitPending = value ? 1 : 0;
        }
        internal bool SuppressLowerVectorWrite
        {
            get => runState->SuppressLowerVectorWrite != 0;
            set => runState->SuppressLowerVectorWrite = value ? 1 : 0;
        }

        public uint[] CodeMem = null;
        public uint[] DataMem = null;

        public void FlushRegisters()
        {
            //v1registers = default;
            v1registers->VF[0].w = 1.0f;
            v1registers->R = 0x3F800000;

            FillFlagPipe(v1registers->MAC, v1registers->STATUS);

            Running = false;
            Stalled = false;
            CommittedFlagReady = long.MinValue;
            CommittedClipReady = long.MinValue;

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
            v1registers->FmacPipe = default;
            ResetXgkickState();
        }

        private void FillFlagPipe(uint mac, uint status)
        {
            for (int i = 0; i < 4; i++)
            {
                v1registers->macFlagPipe[i] = mac;
                v1registers->statusFlagPipe[i] = status;
                v1registers->flagReadyCycle[i] = v1registers->flagCycle;
                v1registers->clipFlagPipe[i] = v1registers->CLIP;
                v1registers->clipReadyCycle[i] = v1registers->flagCycle;
            }

            v1registers->nextFlagWrite = 0;
            v1registers->nextClipWrite = 0;
            CommittedMac = mac;
            CommittedStatus = status;
            CommittedClip = v1registers->CLIP;
            CommittedFlagReady = v1registers->flagCycle;
            CommittedClipReady = v1registers->flagCycle;
        }

        private int FindReadyFlagInstance()
        {
            int best = -1;
            long bestReady = long.MinValue;

            for (int i = 0; i < 4; i++)
            {
                long ready = v1registers->flagReadyCycle[i];
                if (ready <= v1registers->flagCycle && ready >= bestReady)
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
            for (int i = 0; i < 4; i++)
            {
                long ready = v1registers->clipReadyCycle[i];
                if (ready <= v1registers->flagCycle && ready >= bestReady)
                {
                    best = i;
                    bestReady = ready;
                }
            }
            return best;
        }

        private void AdvanceFlagCycle()
        {
            v1registers->flagCycle++;
            if (VIBackupCycles > 0)
                VIBackupCycles--;
            long _now = v1registers->flagCycle;
            for (int i = 0; i < 4; i++)
            {
                long r = v1registers->flagReadyCycle[i];
                if (r <= _now && r > CommittedFlagReady)
                {
                    CommittedFlagReady = r;
                    CommittedMac = v1registers->macFlagPipe[i];
                    CommittedStatus = v1registers->statusFlagPipe[i];
                }
                long c = v1registers->clipReadyCycle[i];
                if (c <= _now && c > CommittedClipReady)
                {
                    CommittedClipReady = c;
                    CommittedClip = v1registers->clipFlagPipe[i];
                }
            }
        }

        private void AdvanceQPipe()
        {
            if (QBusyCycles <= 0)
                return;

            QBusyCycles--;

            if (QBusyCycles != 0 || !PendingQValid)
                return;

            v1registers->Q = PendingQ;

            uint qStatus = PendingQStatus & 0xC30u;

            v1registers->STATUS =
                (v1registers->STATUS & 0xFCFu) | qStatus;

            for (int i = 0; i < 4; i++)
            {
                v1registers->statusFlagPipe[i] =
                    (v1registers->statusFlagPipe[i] & 0xFCFu) | qStatus;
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

            v1registers->Q = PendingQ;

            uint qStatus = PendingQStatus & 0xC30u;

            v1registers->STATUS =
                (v1registers->STATUS & 0xFCFu) | qStatus;

            for (int i = 0; i < 4; i++)
            {
                v1registers->statusFlagPipe[i] =
                    (v1registers->statusFlagPipe[i] & 0xFCFu) | qStatus;
            }

            PendingQValid = false;
            QBusyCycles = 0;
        }
        private void QueueStatusFlagWrite(uint status)
        {
            v1registers->STATUS = status;

            long readyCycle = v1registers->flagCycle + 4;

            int previous = (v1registers->nextFlagWrite + 3) & 3;

            if (v1registers->flagReadyCycle[previous] == readyCycle)
            {
                v1registers->statusFlagPipe[previous] = status;
                return;
            }

            int index = v1registers->nextFlagWrite & 3;

            v1registers->macFlagPipe[index] = v1registers->MAC;
            v1registers->statusFlagPipe[index] = status;
            v1registers->flagReadyCycle[index] = readyCycle;

            v1registers->nextFlagWrite = (index + 1) & 3;
        }

        private void FlushMicroPipelines()
        {
            FlushQPipe();

            PBusyCycles = 0;
            PreviousP = v1registers->P;

            WaitForQ = false;
            WaitForP = false;

            VIBackupCycles = 0;
            VIRegNumber = 0;
            VIOldValue = 0;
            v1registers->FmacPipe = default;

            FillFlagPipe(v1registers->MAC, v1registers->STATUS);
        }
    }
}
