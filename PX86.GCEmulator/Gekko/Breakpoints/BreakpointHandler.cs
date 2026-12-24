using System.Collections.Concurrent;
using System.IO;
using System.Text;
using PX86;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        /*
           Break Point Operations - handled by the interpreter. The recompiler compiles no
           marked word into a block: arriving at one, ChainRecompile runs it in the interpreter.
       */
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        private uint BPCColor = 0xFF4D9D;

        // One entry per instruction word, by the instruction cache's index (main RAM, IPL,
        // locked cache); read only while any is set.
        public readonly BreakpointEntry* Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_BREAKPOINTS);
        internal int BreakpointCount;
        // The breakpoint the CPU paused at (null = none): arriving there again on resume runs its
        // instruction instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        // Set from any thread; applied by the emulation thread, which owns the recompiler's caches.
        private readonly ConcurrentQueue<(int Index, byte Type, byte Flags)> breakpointRequests = new();
        internal bool BreakpointRequestsPending => !breakpointRequests.IsEmpty;

        // An execution trace of this CPU (the debugger's Executed): while on, it runs here in the
        // interpreter, and BreakpointCount holds one more so that the breakpoint side is taken.
        internal bool Traced;
        private volatile bool traceWanted;
        // From any thread; applied with the breakpoint requests.
        internal void RequestTrace(bool on)
        {
            traceWanted = on;
            breakpointRequests.Enqueue((-1, 0, 0));
        }
        // The traced instruction that stopped before it was done (a memory watch, an EFB read under
        // way): it runs again, as the same one. 1: none.
        private uint traceRepeat = 1;

        // The breakpoint-cache index of the word an address fetches now; -1 where none. The
        // translation leaves the guest's exception state as it was.
        internal int BreakpointIndex(uint address)
        {
            uint cause = runState->ExceptionCause;
            int translated = tlb.Translate(address & ~3u, false, true, out TLB.MapEntry mapping, out _);
            runState->ExceptionCause = cause;
            if (translated != 0 || mapping.ramType > TLB.RAM_TYPE_CACHED || (uint)mapping.backingIndex >= (uint)RegionFirstWords.Length ||
                RegionFirstWords[mapping.backingIndex] < 0)
                return -1;
            uint index = ((address & ~3u) - mapping.vBase) >> 2;
            if (index >= tlb.tableHandles[mapping.backingIndex].words) return -1;
            return RegionFirstWords[mapping.backingIndex] + (int)index;
        }

        public string regDump()
        {
            StringBuilder text = new($"PC={runState->BaseAddress + (runState->GlobalIndex << 2):X8} MSR={*MSR:X8} CR={*CR:X8} LR={SPr[LR]:X8} CTR={SPr[CTR]:X8}\r\n");
            for (int i = 0; i < 32; i++)
                text.Append($"r{i,-2}={GPr[i].u32:X8}" + ((i & 3) == 3 ? "\r\n" : "  "));
            return text.ToString();
        }

        // The PowerPC back chain: each frame's first word is the caller's SP, and the word after
        // the caller's frame head holds the LR it saved.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            uint pc = runState->BaseAddress + (runState->GlobalIndex << 2), sp = GPr[1].u32;
            trace.Append($"Addr={pc:X8} SP={sp:X8} LR={SPr[LR]:X8}\n");
            frames?.Add((0, pc, sp, 0));
            for (int depth = 0; depth < 64; depth++)
            {
                if (!StackWord(sp, out uint next) || next <= sp || !StackWord(next + 4, out uint saved)) break;
                trace.Append($"[{next:X8}] -> {saved:X8}\n");
                frames?.Add((0, saved, next, next - sp));
                sp = next;
            }
            return trace.ToString();
        }

        // A main RAM word by its cached (0x8...) or uncached (0xC...) address (RAM holds words).
        private static bool StackWord(uint address, out uint value)
        {
            value = 0;
            uint physical = address & 0x3FFFFFFFu;
            if ((address & 0x80000000u) == 0 || (address & 3) != 0 || physical + 4 > RAM.SIZE_MAIN_RAM) return false;
            value = RAM.MAIN_RAM[physical >> 2];
            return true;
        }

        public int HandleBreakpoint(BreakpointEntry* breakpoint)
        {
            switch (breakpoint->OpType)
            {
                case BPOperation.Pause: //------------------------- System pause
                    if (CanResume(breakpoint)) return 0;
                    // Its CDP options (condition, log, hits) may let it run on.
                    if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(0) == true)
                    {
                        BreakpointResume = null;
                        return 0;
                    }
                    return BreakPointOperation;
                case BPOperation.RegDump: //------------------------- Register dump
                    {
                        byte flags = breakpoint->Flags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
                        bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
                        bool file = (flags & (byte)BPFlags.FileOutput) != 0;

                        if (pause && CanResume(breakpoint))
                            return 0;

                        if (console || file)
                        {
                            string dump = regDump();

                            if (console)
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={runState->BaseAddress + (runState->GlobalIndex << 2):X8}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GC_Registers_{runState->BaseAddress + (runState->GlobalIndex << 2):X8}.txt");
                                System.IO.File.WriteAllText(path, dump);
                            }
                        }

                        return pause ? BreakPointOperation : 0;
                    }
                case BPOperation.StackTrace: //------------------------- Stack trace
                    {
                        byte flags = breakpoint->Flags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
                        bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
                        bool file = (flags & (byte)BPFlags.FileOutput) != 0;

                        if (pause && CanResume(breakpoint))
                            return 0;

                        if (console || file)
                        {
                            string trace = StackTrace();

                            if (console)
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={runState->BaseAddress + (runState->GlobalIndex << 2):X8} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GC_StackTrace_{runState->BaseAddress + (runState->GlobalIndex << 2):X8}.txt");
                                System.IO.File.WriteAllText(path, trace);
                            }
                        }

                        return pause ? BreakPointOperation : 0;
                    }
                case BPOperation.MemDump: //------------------------- Memory dump
                    {
                        byte flags = breakpoint->Flags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;

                        if (pause && CanResume(breakpoint))
                            return 0;

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={runState->BaseAddress + (runState->GlobalIndex << 2):X8} Memory Dump");

                        string path = TryNextFileName($"Dumps\\GC_Registers_{runState->BaseAddress + (runState->GlobalIndex << 2):X8}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GC_StackTrace_{runState->BaseAddress + (runState->GlobalIndex << 2):X8}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GC_Dump_{runState->BaseAddress + (runState->GlobalIndex << 2):X8}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>(RAM.MAIN_RAM, (int)RAM.SIZE_MAIN_RAM).ToArray());

                        ConsoleOutput.PrintLine(BPCColor, $"    RAM dumped to '{path}'");


                        return pause ? BreakPointOperation : 0;
                    }
                default:
                    return UnknownBreakPointOperation;
            }
        }

        // A pausing breakpoint stops once; on resume its opcode runs.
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

        private string TryNextFileName(string fileName)
        {
            string directory = Path.GetDirectoryName(fileName) ?? "";
            if (directory.Length != 0) Directory.CreateDirectory(directory);
            if (!System.IO.File.Exists(fileName))
                return fileName;

            string name = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);

            int index = 1;
            string nextFileName;

            do { nextFileName = Path.Combine(directory, $"{name}_{index++}{extension}"); }
            while (System.IO.File.Exists(nextFileName));

            return nextFileName;
        }

        // Marks (type 0 clears) the word an address fetches now; applied by the emulation thread.
        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            int index = BreakpointIndex(address);
            return index >= 0 && SetPhysicalBreakpoint(index, breakType, breakFlags);
        }

        // Marks (type 0 clears) an entry of the breakpoint cache.
        public bool SetPhysicalBreakpoint(int index, byte breakType, byte breakFlags)
        {
            if ((uint)index >= (uint)MemoryLayout.GEKKO_ICACHE_ENTRIES) return false;
            breakpointRequests.Enqueue((index, breakType, breakFlags));
            return true;
        }

        // Emulation thread, between slices: blocks holding a changed word are withdrawn so the
        // next arrival comes to ChainRecompile.
        internal void ApplyBreakpointRequests()
        {
            const int ROM = (int)ROM_FIRST, LOCKED = (int)LOCKED_FIRST;
            MemoryLayout.CommitBreakpoints();
            while (breakpointRequests.TryDequeue(out var request))
            {
                if (request.Index < 0)
                {
                    bool on = traceWanted;
                    BreakpointCount += (on ? 1 : 0) - (Traced ? 1 : 0);
                    Traced = on;
                    SetInterpreterCaches(!Recompile || on); // a traced Gekko is interpreted meanwhile
                    continue;
                }
                ref BreakpointEntry breakpoint = ref Breakpoints[request.Index];
                BreakpointCount += (request.Type != 0 ? 1 : 0) - (breakpoint.OpType != 0 ? 1 : 0);
                breakpoint.OpType = request.Type;
                breakpoint.Flags = request.Flags;
                if (BreakpointResume == Breakpoints + request.Index) BreakpointResume = null;
                (int backing, int word) = request.Index >= LOCKED ? (4, request.Index - LOCKED)
                    : request.Index >= ROM ? (1, request.Index - ROM) : (0, request.Index);
                if (RunX86Chain != null) JITx86_Gekko.InvalidateCodeWrite(backing, (uint)word << 2, 4);
                ConsoleOutput.PrintLine(BPCColor, request.Type != 0
                    ? $"[BREAKPOINT] Marker Set: backing {backing} +{(uint)word << 2:X8}"
                    : $"[BREAKPOINT] Marker Cleared: backing {backing} +{(uint)word << 2:X8}");
            }
        }

        // A launch emptied the cache.
        internal void ResetBreakpoints()
        {
            BreakpointCount = 0;
            BreakpointResume = null;
            breakpointRequests.Clear();
            Traced = false;
            if (traceWanted) breakpointRequests.Enqueue((-1, 0, 0));
        }
    }
}
