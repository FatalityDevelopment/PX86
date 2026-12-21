using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        // Branch state: 0 sequential, 1 delayed branch (next opcode is the slot),
        // 2 transfer right after the current opcode (BT/BF, exception entry).
        public const byte BranchNone = 0;
        public const byte BranchDelayed = 1;
        public const byte BranchImmediate = 2;

        // The machine part of RuntimeState; everything past it is rebuilt, never saved.
        public const int SavedStateBytes = 0x40;

        [StructLayout(LayoutKind.Explicit, Size = 0xA8)]
        public struct RuntimeState
        {
            // SH4 clock count: the machine timebase every device reads.
            [FieldOffset(0x00)] public ulong Cycle;
            // Retired opcodes (the cycle count also includes sleep time).
            [FieldOffset(0x08)] public long Count;
            [FieldOffset(0x10)] public uint BaseAddress;
            [FieldOffset(0x14)] public int GlobalIndex;
            [FieldOffset(0x18)] public int GlobalMaxIndex;
            [FieldOffset(0x1C)] public uint Opcode;
            [FieldOffset(0x20)] public uint GlobalNewAddress;
            // Address of the delayed branch whose slot is executing (exception return point).
            [FieldOffset(0x24)] public uint BranchPC;
            [FieldOffset(0x28)] public byte isBranching;
            [FieldOffset(0x29)] public bool isParked;
            [FieldOffset(0x2B)] public byte InDelay;
            // Highest pending interrupt priority (0 = none) and its INTEVT code.
            [FieldOffset(0x2C)] public int PendingLevel;
            [FieldOffset(0x30)] public uint PendingCode;
            // Lowest fetch index of the current page (MMU pages are smaller than the region).
            [FieldOffset(0x38)] public int GlobalMinIndex;
            // Exception result of a failed fetch translation, raised at the next fetch.
            [FieldOffset(0x3C)] public int FetchFault;

            // ---- Recompiler (SyncX86State derives all of it from the state above) ----
            // An interrupt the core accepts now: priority above IMASK, BL clear.
            [FieldOffset(0x40)] public bool pendingInterrupt;
            // The chain takes its state up again after the current instruction (translation,
            // breaks, written code, standby).
            [FieldOffset(0x41)] public bool ChainStop;
            // Fast boot: return FastBootReturn at the boot ROM's first system call.
            [FieldOffset(0x42)] public bool FastBoot;
            // BaseAddress | ModeSZ | ModePR | ModeFD | ModeUser: what a block is compiled for.
            [FieldOffset(0x44)] public uint Mode;
            // Zero: these fields are stale (the interpreter or a state change ran since); a
            // state change also sets ChainStop, so a running chain never uses them.
            [FieldOffset(0x48)] public IntPtr ICachePtr;
            // Value of a hardware read (two words for a pair).
            [FieldOffset(0x50)] public uint IoValue;
            [FieldOffset(0x54)] public uint IoValue1;
            [FieldOffset(0x58)] public int cyclesRan;
            [FieldOffset(0x5C)] public int recacheCounter;
            // The guest's rounding and denormal modes as a host control word.
            [FieldOffset(0x60)] public uint Mxcsr;
            // Register jumps to lower indices stay in the region (0: none, in a mapped page).
            [FieldOffset(0x64)] public uint JumpLimit;
            // The active one of the two table sets below.
            [FieldOffset(0x68)] public IntPtr TablePtr;
            // Region of the running code (TLB.REGION_*); the managed cache references follow it
            // in SelectRegion.
            [FieldOffset(0x70)] public int Region;
            [FieldOffset(0x74)] public uint ExceptionCount;
            [FieldOffset(0x78)] public uint InterruptCount;
            [FieldOffset(0x7C)] public uint LastExceptionCode;
            [FieldOffset(0x80)] public uint LastExceptionPC;
            // CCN exception registers (Ccn.Tra, Expevt, Intevt).
            [FieldOffset(0x84)] public uint Tra;
            [FieldOffset(0x88)] public uint Expevt;
            [FieldOffset(0x8C)] public uint Intevt;
            // JITx86.FastLoadTable for both modes, or its sets for address translation.
            [FieldOffset(0x90)] public IntPtr PrivilegedTablePtr;
            [FieldOffset(0x98)] public IntPtr UserTablePtr;
            // Ccn.Tea.
            [FieldOffset(0xA0)] public uint Tea;
        }

        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct Register
        {
            [FieldOffset(0)] public uint u32;
            [FieldOffset(0)] public float f32;
            [FieldOffset(0)] public int s32;
            [FieldOffset(0)] public ushort u16;
            [FieldOffset(0)] public short s16;
            [FieldOffset(0)] public byte u8;
            [FieldOffset(0)] public sbyte s8;
        }
    }
}
