using System.Runtime.InteropServices;
using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.CPU
{
    public sealed unsafe partial class CPU : IDisposable
    {
        public const int B = 0, C = 1, D = 2, E = 3, H = 4, L = 5, DATA = 6, A = 7, F = 8;
        public const byte Zero = 0x80, Subtract = 0x40, HalfCarry = 0x20, Carry = 0x10;
        public readonly Bus bus;
        public byte* GPr;
        public RuntimeState* runState;
        public ushort Position { get => runState->Address; set => runState->Address = value; }
        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            public ushort Address;
            public uint GlobalIndex;
        }
        public ushort SP;
        public bool IME, Halted, Stopped, Locked, HaltBug;
        private int enableDelay;
        private SM83.ICacheEntry* decodeCache;
        // The breakpoint cache (MemoryLayout.BREAKPOINT_*), read only while any is set.
        public BreakpointEntry* Breakpoints;
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        private GCHandle registerPin;
        public delegate* managed<CPU, ref SM83.ICacheEntry, int>[] ExecTable = null!;

        public ushort BC { get => (ushort)(GPr[B] << 8 | GPr[C]); set { GPr[B] = (byte)(value >> 8); GPr[C] = (byte)value; } }
        public ushort DE { get => (ushort)(GPr[D] << 8 | GPr[E]); set { GPr[D] = (byte)(value >> 8); GPr[E] = (byte)value; } }
        public ushort HL { get => (ushort)(GPr[H] << 8 | GPr[L]); set { GPr[H] = (byte)(value >> 8); GPr[L] = (byte)value; } }

        public CPU(Bus memory)
        {
            bus = memory;
        }

        public void Init()
        {
            if (registerPin.IsAllocated)
                return;
            registerPin = GCHandle.Alloc(bus.ram.CPU_REGISTERS, GCHandleType.Pinned);
            GPr = (byte*)registerPin.AddrOfPinnedObject();
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            decodeCache = (SM83.ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.ICACHE);
            Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.BREAKPOINTS);
            InitializeExecTable();
        }

        public void Reset(bool useBIOS)
        {

            Array.Clear(bus.ram.CPU_REGISTERS);
            runState->Address = useBIOS ? (ushort)0 : (ushort)0x100;
            runState->GlobalIndex = runState->Address;
            SP = useBIOS ? (ushort)0 : (ushort)0xFFFE;
            IME = Halted = Stopped = Locked = HaltBug = false;
            enableDelay = 0;
            // The launch clear emptied the breakpoint cache; the debugger sets its records again.
            BreakpointCount = Debugger.Trace.Held(0);
            BreakpointResume = null;
            if (!useBIOS)
            {
                GPr[A] = bus.ColorHardware ? (byte)0x11 : (byte)1;
                GPr[F] = bus.ColorHardware ? (byte)0x80 : (byte)0xB0;
                BC = bus.ColorHardware ? (ushort)0 : (ushort)0x13;
                DE = bus.ColorHardware ? (ushort)0xFF56 : (ushort)0xD8;
                HL = bus.ColorHardware ? (ushort)0x000D : (ushort)0x014D;
            }
        }

        public void Dispose()
        {
            if (registerPin.IsAllocated)
                registerPin.Free();
            GPr = null;
            if (runState != null) NativeMemory.Free(runState);
            decodeCache = null;
            Breakpoints = BreakpointResume = null;
            runState = null;
        }
    }
}
