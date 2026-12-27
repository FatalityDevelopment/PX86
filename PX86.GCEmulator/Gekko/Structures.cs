using System.Runtime.InteropServices;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct Register32
        {
            [FieldOffset(0)] public uint u32;
            [FieldOffset(0)] public int s32;
            [FieldOffset(0)] public ushort u16;
            [FieldOffset(0)] public short s16;
            [FieldOffset(0)] public byte u8;
            [FieldOffset(0)] public sbyte s8;
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        public struct FloatingRegister
        {
            [FieldOffset(0)] public double ps0;
            [FieldOffset(8)] public double ps1;
            [FieldOffset(0)] public ulong u64;
            [FieldOffset(8)] public ulong ps1Bits;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            // Executable backing word index. The mapped guest address is
            // BaseAddress + (GlobalIndex << 2).
            public uint GlobalIndex;

            // Cached backing-page index used by the instruction fetch path.
            public uint ExecPage;
            public uint PhysicalPage;
            public uint BaseAddress;
            public bool MappingValid;

            // Processor exception cause bits to be saved in SRR1.
            public uint ExceptionCause;
            public uint ReservationAddress;
            public bool ReservationValid;
            public bool DecrementerPending;
            public bool BranchInstruction;
            public bool BranchTaken;
            public bool SuppressTrace;
            public bool InException;

            // One time-base/decrementer tick per twelve Gekko clock cycles.
            public ulong Cycles;
            public ulong TimeBase;
            public byte TimeBasePhase;
            public ulong DecodeMisses;

            // Native execution scratch. Not part of guest state or the save-state format.
            // The recompiler addresses the CPU-owned, pinned RuntimeState directly.
            public uint PC;
            // The hottest native scratch fields sit within 127 bytes of the
            // state base (RBX), so compiled code addresses them with disp8.
            public uint HostMxcsr;
            public uint GuestMxcsr;
            public uint MxcsrScratch;
            // CR while compiled code runs, a byte per field: field n is at 7 - n.
            public fixed byte CrFields[8];
            public ulong FprfValue;
            // A CR field's LT, GT and EQ bits for compiled compares.
            public fixed uint CrFieldBits[3];
            public byte FpRun;
            // Bit 0: FprfValue has to be classified. Bit 1: FpccValue then replaces FPCC.
            public byte FprfPending;
            // 1 when the guest MXCSR control bits (FPSCR.RN/NI) differ from
            // the host's: only then does a run end reload the host MXCSR.
            public byte MxcsrSwitch;
            public ulong SliceEnd;
            public int Error;
            // Not 0: the code page has to be selected. A linked entry tests it together with Error.
            public int CodeStale;
            public bool CodeValid { get => CodeStale == 0; set => CodeStale = value ? 0 : 1; }
            public uint FpccValue;
            public int BlockInstructions;
            public uint MxcsrSaved;
            // Native slices use the authoritative CPU cycle counter, not a
            // separate completed-block counter. These scratch limits are
            // rebuilt for each RunX86Chain entry.
            public ulong SliceStart;
            public nint ReadMap;
            public nint WriteMap;
            public uint MapTag;
            // Cached physical-map tag uses 1 (physical page flags) instead of 0.
            // The version and privilege bits for translated mappings are unchanged.
            public uint MapAccessTag;
            public ulong WriteEpoch;
            public nint PageStamps;
            public uint MultipleAddress;
            public uint TemporaryValue;
            public int StringIndex;
            public int StringCount;
            public uint StringValue;
            public double QuantScale;
            public int QuantType;
            public int QuantWidth;
            public uint QuantWord;
            // Host address of each open slot group's base + floor. 0: the span has no
            // shared translation (any more), and a member makes its own.
            public fixed long GroupSlots[4];
            public nint GroupHost;
            // An idle loop's head compares its state with the known turn while Cycles is
            // below this: once a slice.
            public ulong IdleGate;
            // Native chain's currently selected physically pinned instruction bank.
            // These 32 bytes are copied as one record by a block's far entry
            // (JITx86_Gekko.PageSelection).
            public nint JitInstructionCache;
            public uint JitVirtualBase;
            public uint JitInstructionCount;
            public uint CodePage;
            public uint CodePhysicalPage;
            public int CodeBackingIndex;
            public int CodeReserved;
            // What an instruction map entry's flags must be under the selected
            // translation mode: CodeTagPhysical with MSR.IR clear.
            public uint CodeTag;
            public nint ActiveCodeHead;
            public nint ActiveCodeEntry;
            public bool ActiveCodeInvalidated;
            public nint InvalidateSavedMap;
            public uint InvalidateSavedOffset;
            public nint InvalidateSavedR8;
            public bool JitInterruptPending;
            // Ephemeral native-wait classification. Reset on cache invalidation,
            // restored state or exception; never serialized with guest state.
            public bool PollingMode;
            public bool WasPolling;
            public uint LastPollPC;
            public uint LastPollValue;
            public bool LastPollValid;
            // Scratch used solely by cold native MMU branches (no op fallback).
            public uint ColdPC;
            public int ColdRetired;
            public nint ColdContinuation;
            // The GPR bank (cpu.GPr): RCX's source after RCX is clobbered.
            public nint GprBank;
            // Both data map selections and the supervisor translated tag
            // (TLB.PublishDataMap), for data map switches in compiled code.
            public nint PhysicalReadMap, PhysicalWriteMap, TranslatedReadMap, TranslatedWriteMap;
            public uint TranslatedMapTag;
            // Native FP run state, rebuilt at every RunX86Chain entry. A run of
            // FP arithmetic executes with GuestMxcsr loaded and merges the sticky
            // MXCSR flags into FPSCR once at its end; FprfValue is the result whose
            // class FPSCR.FPRF receives at that end (the last FPRF-setting op).
            // Mirror of TLB.instructionVersion for the native page select.
            public uint InstructionVersion;
            // Shared slow-path handlers: continuation, metadata, EA, width.
            public nint HandlerContinuation;
            public ulong HandlerMeta;
            public uint HandlerEA;
            public int HandlerWidth;
            public int HandlerFpr;
            public uint HandlerPC;
            public byte HandlerRunSuspended;
            public byte HandlerFprfSuspended;
            // Native stores translate through StoreMap (R14). While a lwarx
            // reservation is held it is an all-invalid map, so every store
            // takes a slow path, each of which applies the reservation rule;
            // otherwise it is WriteMap. Keep the pair consistent through
            // these methods.
            public nint StoreMap;
            public nint ReservedStoreMap;
            // Exit cell whose resolve needed an instruction-page select: the
            // dispatch after that select points it at the far linked entry.
            public nint LinkFarCell;
            public void ClearReservation() { ReservationValid = false; StoreMap = WriteMap; }
            public void SetReservation(uint line)
            {
                ReservationAddress = line;
                ReservationValid = true;
                StoreMap = ReservedStoreMap;
            }
            // Inside the native chain TB/DEC advance lazily: their values are
            // TimeBase/TimeBasePhase/DEC as of Cycles == TbSyncCycles plus
            // the 12-cycle ticks since. SliceEnd is min(RealSliceEnd, the
            // cycle at which DEC wraps), so the wrap is observed at the same
            // block boundary as an eager update. Managed code sees them synced.
            // CR field constants for compiled compares: [0..7] LT, [8..15] GT,
            // [16..23] EQ, pre-shifted to CR field n (filled at chain init).
            public ulong TbSyncCycles;
            public ulong RealSliceEnd;
            public void PublishStoreMap() { StoreMap = ReservationValid ? ReservedStoreMap : WriteMap; }
        }
    }
}
