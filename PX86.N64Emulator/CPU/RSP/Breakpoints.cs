using System.Collections.Concurrent;
using PX86;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        /*
           Break Point Operations - the recompiler compiles around a marked IMEM word and runs it
           alone after HandleBreakpoint (JITx86_RSP ChainRecompile).
       */
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        private uint BPCColor = 0xFF4D9D;

        // One per IMEM word, read only while any is set.
        internal readonly BreakpointEntry* Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.RSP_BREAKPOINTS);
        internal int BreakpointCount;
        // The breakpoint the RSP stopped at (null = none): arriving there again on resume runs its
        // word instead of stopping again.
        internal BreakpointEntry* BreakpointResume;
        // Set from any thread; applied by the emulation thread, which owns the recompiler's caches.
        private readonly ConcurrentQueue<(int Index, byte Type, byte Flags)> breakpointRequests = new();
        internal bool BreakpointRequestsPending => !breakpointRequests.IsEmpty;

        public string regDump()
        {
            string ret = $"PC={State->PC:X3}\r\n";
            for (int i = 0; i < 32; i++)
                ret += $"r{i,-2} {State->Gpr[i]:X8}" + ((i & 3) == 3 ? "\r\n" : "  ");
            return ret;
        }

        // The microcode keeps no stack: the return register and the PC.
        public string StackTrace() => $"Addr={State->PC:X3} RA={State->Gpr[31] & 0xffc:X3}\n";

        public int HandleBreakpoint(BreakpointEntry* breakpoint)
        {
            byte flags = breakpoint->Flags;
            bool pause = breakpoint->OpType == BPOperation.Pause || (flags & (byte)BPFlags.PauseEmulator) != 0;
            bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
            switch (breakpoint->OpType)
            {
                case BPOperation.Pause:
                    break;
                case BPOperation.RegDump:
                    if (pause && CanResume(breakpoint)) return 0;
                    if (console) ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] RSP PC={State->PC:X3}\n{regDump()}");
                    return pause ? BreakPointOperation : 0;
                case BPOperation.StackTrace:
                    if (pause && CanResume(breakpoint)) return 0;
                    if (console) ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] RSP PC={State->PC:X3} Stack Trace:\n{StackTrace()}");
                    return pause ? BreakPointOperation : 0;
                case BPOperation.MemDump:
                    if (pause && CanResume(breakpoint)) return 0;
                    ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] RSP PC={State->PC:X3}\n{regDump()}");
                    return pause ? BreakPointOperation : 0;
                default:
                    return UnknownBreakPointOperation;
            }
            if (CanResume(breakpoint)) return 0;
            // Its CDP options (condition, log, hits) may let it run on.
            if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(1) == true || Withdrawn((int)(breakpoint - Breakpoints)))
            {
                BreakpointResume = null;
                return 0;
            }
            return BreakPointOperation;
        }

        // A pausing breakpoint stops once; on resume its word runs.
        private bool CanResume(BreakpointEntry* entry)
        {
            if (BreakpointResume == entry)
            {
                BreakpointResume = null;
                return true;
            }
            BreakpointResume = entry;
            return false;
        }

        // Taken away meanwhile, with its mark still here until the slice ends.
        private bool Withdrawn(int index)
        {
            bool withdrawn = false;
            foreach (var request in breakpointRequests)
                if (request.Index == index) withdrawn = request.Type == 0;
            return withdrawn;
        }

        // Marks (type 0 clears) an IMEM address; the emulation thread applies it.
        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            breakpointRequests.Enqueue(((int)((address & 0xfff) >> 2), breakType, breakFlags));
            return true;
        }

        // Emulation thread, between slices: blocks holding a changed word are withdrawn.
        internal void ApplyBreakpointRequests()
        {
            while (breakpointRequests.TryDequeue(out var request))
            {
                ref BreakpointEntry breakpoint = ref Breakpoints[request.Index];
                BreakpointCount += (request.Type != 0 ? 1 : 0) - (breakpoint.OpType != 0 ? 1 : 0);
                breakpoint.OpType = request.Type;
                breakpoint.Flags = request.Flags;
                if (BreakpointResume == Breakpoints + request.Index) BreakpointResume = null;
                JITx86_RSP.InvalidateOverlappingBlocksForWrite(instructionCache, 1024, request.Index, 1);
                ConsoleOutput.PrintLine(BPCColor, request.Type != 0
                    ? $"[BREAKPOINT] Marker Set: RSP {request.Index << 2:X3}"
                    : $"[BREAKPOINT] Marker Cleared: RSP {request.Index << 2:X3}");
            }
        }

        // A launch emptied the cache.
        internal void ResetBreakpoints()
        {
            BreakpointCount = 0;
            BreakpointResume = null;
            breakpointRequests.Clear();
        }
    }
}
