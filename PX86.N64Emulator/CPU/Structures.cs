using System.Runtime.InteropServices;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        [StructLayout(LayoutKind.Explicit, Size = 8)]
        public struct Register
        {
            [FieldOffset(0)] public ulong u64;
            [FieldOffset(0)] public long s64;
            [FieldOffset(0)] public uint u32;
            [FieldOffset(0)] public int s32;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            // Architectural PC as a 32-bit instruction index, retaining all 64 address bits.
            public ulong GlobalIndex;
            public ulong BranchIndex;
            public byte BranchPending;
            public byte SkipDelay;
            public byte Redirect;
            public byte Linked;
            public byte CountPhase;
            public byte ExceptionCoprocessor;
            // The selected executable page (CPU.execRAM / execCache / execPage), here so the
            // recompiler's native dispatcher reads the copy the interpreter maintains.
            public uint* ExecRAM;
            public VR4300.ICacheEntry* ExecCache;
            public ulong ExecPage;
            // The recompiler's chain keeps COUNT live as ticks, COUNT * 2 + CountPhase (one
            // tick per instruction); these are in the same ticks. CompareTick: the next
            // tick at which COUNT becomes Compare. Deadline: the tick every compiled
            // instruction tests before it runs -- CompareTick, or 0 while an enabled
            // interrupt is pending. RandomAnchor: the tick at which CPr[Random] is exact
            // (Random steps once per tick, so the chain folds the steps in when read).
            public ulong CompareTick;
            public ulong Deadline;
            public ulong RandomAnchor;
            // The current mode's native fast-path test of a TLB map entry's Flags/Access/
            // Type dword ((dword & mask) == expect: present, valid, accessible, RDRAM;
            // stores also dirty), and whether 64-bit operations and COP0/COP1 are usable.
            public uint LoadMask;
            public uint LoadExpect;
            public uint StoreMask;
            public uint StoreExpect;
            public byte Allow64;
            public byte Cop0Usable;
            public byte Cop1Usable;
            // Status.FR: the FPU register model (0 = 16 64-bit pairs) for compiled COP1.
            public byte Fr;
            // FPU control/status (CPU.FCR31), here so compiled COP1 addresses it.
            public uint FCR31;
            // The Status and TLB mode byte the chain's StatusRefresh last derived the
            // fields above from; equal again, the refresh has nothing to change.
            // NoRefreshedStatus (never a Status value) forces the next refresh.
            public ulong RefreshedStatus;
            public byte RefreshedMode;
            // Instructions the current RunX86Chain slice has retired, published by a
            // compiled block just before it calls a bus helper (MemoryLoad/MemoryStore),
            // so a hardware access can bring the RCP up to the CPU's exact time.
            public ulong SliceTicks;
        }

        internal const ulong NoRefreshedStatus = ulong.MaxValue;
    }
}
