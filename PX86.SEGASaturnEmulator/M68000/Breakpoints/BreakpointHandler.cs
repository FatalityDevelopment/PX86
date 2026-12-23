using System.IO;
using System.Text;
using PX86;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.M68000
{
    public unsafe partial class M68000
    {
        /*
           Break Point Operations - Handled by the interpreter
       */
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        private uint BPCColor = 0xFF4D9D;

        // The breakpoint cache (MemoryLayout); read only while any is set.
        public BreakpointEntry* Breakpoints => (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.M68000_BREAKPOINTS);
        internal int BreakpointCount;
        // An execution trace reads this CPU (Debugger.TraceExecution): it counts in BreakpointCount.
        internal bool Traced;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // instruction instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        // The clocks of the RunX call a breakpoint stopped, up to the instruction it stopped on.
        internal long BreakpointClocks;

        // The breakpoint of the halfword a 68000 address fetches (sound RAM, mirrored); null
        // past its bus.
        internal BreakpointEntry* BreakpointAt(uint address) =>
            (address & 0xFFFFFF) >= 0x100000 || (address & 1) != 0 ? null : Breakpoints + ((address & 0x7FFFF) >> 1);

        public string regDump()
        {
            StringBuilder text = new($"PC={Position:X6} SR={*SR:X4}\r\n");
            for (int i = 0; i < 8; i++) text.Append($"D{i}={GPr[i].u32:X8}" + (i == 7 ? "\r\n" : " "));
            for (int i = 0; i < 8; i++) text.Append($"A{i}={GPr[8 + i].u32:X8}" + (i == 7 ? "\r\n" : " "));
            return text.ToString();
        }

        // The 68000 keeps no frame chain: the longwords from A7 up that point at sound RAM code.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            uint sp = GPr[A7].u32 & 0x7FFFE;
            trace.Append($"Addr={Position:X6} SP={sp:X6}\n");
            frames?.Add((0, Position, sp, 0));
            for (int depth = 0; depth < 32 && sp + 4 <= RAM.SIZE_SCSP_RAM; depth++, sp += 2)
            {
                uint value = (uint)(RAM.SCSP_RAM[sp] << 24 | RAM.SCSP_RAM[sp + 1] << 16 | RAM.SCSP_RAM[sp + 2] << 8 | RAM.SCSP_RAM[sp + 3]);
                if (value == 0 || value >= 0x80000 || (value & 1) != 0) continue;
                trace.Append($"[{sp:X6}] -> {value:X6}\n");
                frames?.Add((0, value, sp, 4));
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
                    if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(2) == true)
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X6}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\SAT_M68000_Registers_{Position:X6}.txt");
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X6} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\SAT_M68000_StackTrace_{Position:X6}.txt");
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

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X6} Memory Dump");

                        string path = TryNextFileName($"Dumps\\SAT_M68000_Registers_{Position:X6}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\SAT_M68000_StackTrace_{Position:X6}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\SAT_M68000_Dump_{Position:X6}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>(RAM.SCSP_RAM, RAM.SIZE_SCSP_RAM).ToArray());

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

        // Marks (type 0 clears) the instruction an address fetches now.
        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            BreakpointEntry* entry = BreakpointAt(address);
            return entry != null && SetPhysicalBreakpoint((int)(entry - Breakpoints), breakType, breakFlags);
        }

        // Marks (type 0 clears) an entry of the breakpoint cache.
        public bool SetPhysicalBreakpoint(int index, byte breakType, byte breakFlags)
        {
            if ((uint)index >= (uint)MemoryLayout.M68000_ICACHE_ENTRIES) return false;
            BreakpointEntry* breakpoint = Breakpoints + index;
            BreakpointCount += (breakType != 0 ? 1 : 0) - (breakpoint->OpType != 0 ? 1 : 0);
            breakpoint->OpType = breakType;
            breakpoint->Flags = breakFlags;
            if (BreakpointResume == breakpoint) BreakpointResume = null;
            ConsoleOutput.PrintLine(BPCColor, breakType != 0 ? $"[BREAKPOINT] Sound 68000 Marker Set: entry {index:X}" : $"[BREAKPOINT] Sound 68000 Marker Cleared: entry {index:X}");
            return true;
        }
    }
}
