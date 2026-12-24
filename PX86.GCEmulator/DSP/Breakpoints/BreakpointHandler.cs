using System.Collections.Concurrent;
using System.IO;
using System.Text;
using PX86;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        /*
           Break Point Operations - Handled by the interpreter. The native chain never compiles a
           marked word: it leaves with BreakPointOperation at one, and the scheduler runs that
           word in the interpreter, whose check pauses or (on resume) executes it.
       */
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        private uint BPCColor = 0xFF4D9D;

        // The breakpoint cache (MemoryLayout): IRAM words, then IROM words.
        public readonly BreakpointEntry* Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.DSP_BREAKPOINTS);
        internal int BreakpointCount;
        internal BreakpointEntry* BreakpointResume;
        // Requests from other threads; the emulation thread applies them (it owns the chain).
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

        internal static readonly string[] RegisterNames =
            ["ar0", "ar1", "ar2", "ar3", "ix0", "ix1", "ix2", "ix3", "wr0", "wr1", "wr2", "wr3",
             "st0", "st1", "st2", "st3", "ac0h", "ac1h", "cr", "sr", "prodl", "prodm1", "prodh", "prodm2",
             "ax0l", "ax1l", "ax0h", "ax1h", "ac0l", "ac1l", "ac0m", "ac1m"];

        internal ushort PC => unchecked((ushort)(runState->BaseAddress + runState->GlobalIndex));

        // The breakpoint of an instruction address: IRAM below 0x1000, IROM at 0x8000; null
        // elsewhere (nothing executes there).
        internal BreakpointEntry* BreakpointAt(uint address) =>
            address < 0x1000 ? Breakpoints + address : address is >= 0x8000 and < 0x9000 ? Breakpoints + 4096 + (address - 0x8000) : null;

        public string regDump()
        {
            StringBuilder text = new($"PC={PC:X4}\r\n");
            for (int i = 0; i < RegisterNames.Length; i++)
                text.Append($"{RegisterNames[i]}={R[i]:X4}" + ((i & 7) == 7 ? "\r\n" : " "));
            return text.ToString();
        }

        // The DSP's hardware call stack (st0), innermost first.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new($"Addr={PC:X4}\n");
            frames?.Add((0, PC, RAM.DSP_STACK_DEPTH[0], 0));
            // st0 reads as the top; the stack memory holds the entries below it.
            int count = RAM.DSP_STACK_DEPTH[0];
            for (int k = 0; k < count; k++)
            {
                uint value = k == 0 ? R[12] : RAM.DSP_STACKS[count - k];
                trace.Append($"[{k}] -> {value:X4}\n");
                frames?.Add((0, value, (uint)k, 1));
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
                    if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(1) == true)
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={PC:X4}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GC_DSP_Registers_{PC:X4}.txt");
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={PC:X4} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GC_DSP_StackTrace_{PC:X4}.txt");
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

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={PC:X4} Memory Dump");

                        string path = TryNextFileName($"Dumps\\GC_DSP_Registers_{PC:X4}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GC_DSP_StackTrace_{PC:X4}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GC_DSP_Dump_{PC:X4}.bin");
                        File.WriteAllBytes(path, System.Runtime.InteropServices.MemoryMarshal.AsBytes(RAM.DSP_DRAM.AsSpan()).ToArray());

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

        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            BreakpointEntry* entry = BreakpointAt(address);
            return entry != null && SetPhysicalBreakpoint((int)(entry - Breakpoints), breakType, breakFlags);
        }

        // Marks (type 0 clears) an entry, on the emulation thread's next slice.
        public bool SetPhysicalBreakpoint(int index, byte breakType, byte breakFlags)
        {
            if ((uint)index >= (uint)MemoryLayout.DSP_BREAKPOINT_ENTRIES) return false;
            breakpointRequests.Enqueue((index, breakType, breakFlags));
            return true;
        }

        // Compiled code holding a newly marked word goes: the compiler ends blocks before it.
        internal void ApplyBreakpointRequests()
        {
            MemoryLayout.CommitBreakpoints();
            while (breakpointRequests.TryDequeue(out var request))
            {
                if (request.Index < 0)
                {
                    bool on = traceWanted;
                    BreakpointCount += (on ? 1 : 0) - (Traced ? 1 : 0);
                    Traced = on;
                    continue;
                }
                ref BreakpointEntry breakpoint = ref Breakpoints[request.Index];
                BreakpointCount += (request.Type != 0 ? 1 : 0) - (breakpoint.OpType != 0 ? 1 : 0);
                breakpoint.OpType = request.Type;
                breakpoint.Flags = request.Flags;
                if (BreakpointResume == Breakpoints + request.Index) BreakpointResume = null;
                if (request.Type != 0) JITx86_DSP.InvalidateInstructionWrite(this, request.Index >> 12, request.Index & 4095, 1);
                ConsoleOutput.PrintLine(BPCColor, request.Type != 0 ? $"[BREAKPOINT] DSP Marker Set: entry {request.Index:X}" : $"[BREAKPOINT] DSP Marker Cleared: entry {request.Index:X}");
            }
        }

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
