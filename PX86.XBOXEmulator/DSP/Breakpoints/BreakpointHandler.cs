using System.Collections.Concurrent;
using System.IO;
using System.Text;
using PX86;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        /*
           Break Point Operations - Handled by the interpreter. The native trace compiler never
           compiles a marked word: a trace ends before one, and one at a trace head leaves the
           chain with BreakPointOperation; the scheduler runs that word in the interpreter, whose
           check pauses or (on resume) executes it.
       */
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        private uint BPCColor = 0xFF4D9D;

        // The breakpoint cache (MemoryLayout): one entry per P-memory word.
        public BreakpointEntry* Breakpoints => (BreakpointEntry*)(UnifiedMemory.Base + (Global ? MemoryLayout.GP_BREAKPOINTS : MemoryLayout.EP_BREAKPOINTS));
        internal int BreakpointCount;
        internal BreakpointEntry* BreakpointResume;
        // Requests from other threads; the emulation thread applies them (it owns the traces).
        private readonly ConcurrentQueue<(int Index, byte Type, byte Flags)> breakpointRequests = new();
        private volatile int breakpointRequestCount;
        internal bool BreakpointRequestsPending => breakpointRequestCount != 0 || Tracing != traceWanted;

        internal BreakpointEntry* BreakpointAt(uint word) => word < (uint)p.Length ? Breakpoints + word : null;

        public string regDump() => ReadDebugRegisters();

        // The hardware stack (SSH/SSL pairs), innermost first. Addresses are P words.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new($"Addr={GlobalIndex:X6} SP={runState.StackDepth}\n");
            frames?.Add((0, GlobalIndex, (uint)runState.StackDepth, 0));
            for (int depth = (int)runState.StackDepth; depth > 0; depth--)
            {
                trace.Append($"[{depth}] -> {stackPC[depth]:X6} SR={stackSR[depth]:X6}\n");
                frames?.Add((0, stackPC[depth], (uint)depth, 1));
            }
            return trace.ToString();
        }

        public int HandleBreakpoint(BreakpointEntry* breakpoint)
        {
            switch (breakpoint->OpType)
            {
                case BPOperation.Pause: //------------------------- System pause
                    if (CanResume(breakpoint)) return 0;
                    // Its CDP options (condition, log, hits) may let it run on.
                    if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(Global ? 1 : 2) == true)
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={GlobalIndex:X6}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\XBOX_{Name}_DSP_Registers_{GlobalIndex:X6}.txt");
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={GlobalIndex:X6} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\XBOX_{Name}_DSP_StackTrace_{GlobalIndex:X6}.txt");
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

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={GlobalIndex:X6} Memory Dump");

                        string path = TryNextFileName($"Dumps\\XBOX_{Name}_DSP_Registers_{GlobalIndex:X6}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\XBOX_{Name}_DSP_StackTrace_{GlobalIndex:X6}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\XBOX_{Name}_DSP_Dump_{GlobalIndex:X6}.bin");
                        File.WriteAllBytes(path, System.Runtime.InteropServices.MemoryMarshal.AsBytes(x.AsSpan()).ToArray());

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

        // Marks (type 0 clears) a P-memory word, on the emulation thread's next slice.
        public bool SetBreakpoint(uint word, byte breakType, byte breakFlags)
        {
            if (word >= (uint)p.Length) return false;
            breakpointRequests.Enqueue(((int)word, breakType, breakFlags));
            Interlocked.Increment(ref breakpointRequestCount);
            return true;
        }

        // Native traces holding a newly marked word go: the compiler ends traces before it.
        internal void ApplyBreakpointRequests()
        {
            if (Tracing != traceWanted) ApplyTrace();
            while (breakpointRequests.TryDequeue(out var request))
            {
                Interlocked.Decrement(ref breakpointRequestCount);
                BreakpointEntry* breakpoint = Breakpoints + request.Index;
                BreakpointCount += (request.Type != 0 ? 1 : 0) - (breakpoint->OpType != 0 ? 1 : 0);
                breakpoint->OpType = request.Type;
                breakpoint->Flags = request.Flags;
                if (BreakpointResume == breakpoint) BreakpointResume = null;
                if (request.Type != 0) InvalidateNative((uint)request.Index);
                ConsoleOutput.PrintLine(BPCColor, request.Type != 0 ? $"[BREAKPOINT] {Name} DSP Marker Set: {request.Index:X6}" : $"[BREAKPOINT] {Name} DSP Marker Cleared: {request.Index:X6}");
            }
        }

        // A launch emptied the cache with the rest of Unified Memory (the debugger then sets its
        // records again).
        internal void ResetBreakpoints()
        {
            BreakpointCount = Tracing ? TraceBias : 0;
            BreakpointResume = null;
            while (breakpointRequests.TryDequeue(out _)) Interlocked.Decrement(ref breakpointRequestCount);
        }
    }
}
