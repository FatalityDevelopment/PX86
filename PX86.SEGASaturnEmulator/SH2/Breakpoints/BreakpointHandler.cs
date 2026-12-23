using System.IO;
using System.Text;
using PX86;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        /*
           Break Point Operations - Handled by the interpreter
       */
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        private uint BPCColor = 0xFF4D9D;

        // The breakpoint cache (MemoryLayout); read only while any is set.
        public BreakpointEntry* Breakpoints => (BreakpointEntry*)(UnifiedMemory.Base + (slave ? MemoryLayout.SH2_SLAVE_BREAKPOINTS : MemoryLayout.SH2_MASTER_BREAKPOINTS));
        internal int BreakpointCount;
        // An execution trace reads this CPU (Debugger.TraceExecution): it counts in BreakpointCount.
        internal bool Traced;
        // The traced instruction a memory watch stopped before its access (1 = none): it runs
        // again on resume, and is recorded once.
        internal uint TraceStop = 1;

        private void TraceInstruction()
        {
            uint pc = Position;
            if (pc != TraceStop) Program.instance?.Grpc.Executed(slave ? 1 : 0, pc);
            TraceStop = 1;
        }
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // instruction instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        // The clocks of the RunX call a breakpoint stopped, up to the instruction it stopped on.
        internal long BreakpointClocks;

        // The breakpoint of the halfword an SH-2 address fetches now (the decode entry it runs
        // from); null where it executes from nothing cached (registers, expansion RAM).
        internal BreakpointEntry* BreakpointAt(uint address)
        {
            if ((address & 1) != 0 || RegionCaches.Length == 0) return null;
            ref TLB.MapEntry entry = ref tlb.table[address >> 16];
            int region = entry.region;
            if (region == 0) return null;
            uint offset = region >= 5 ? address & (uint)(RegionEntries[region] * 2 - 1) : address - entry.vBase;
            if ((offset >> 1) >= (uint)RegionEntries[region]) return null;
            return Breakpoints + (RegionCaches[region] - SH2_BIOS_Cache) + (offset >> 1);
        }

        public string regDump() => FaultRegisters() + $"\r\nPC={Position:X8}\r\n";

        // The SH-2 keeps no frame chain: PR, then the longwords from R15 up that point at code.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            uint sp = GPr[R15].u32;
            trace.Append($"Addr={Position:X8} SP={sp:X8} PR={GPr[PR].u32:X8}\n");
            frames?.Add((0, Position, sp, 0));
            if (BreakpointAt(GPr[PR].u32 & ~1u) != null) frames?.Add((0, GPr[PR].u32, sp, 0));
            for (int depth = 0; depth < 64 && frames != null && frames.Count < 32; depth++, sp += 4)
            {
                if ((sp & 3) != 0 || tlb.table[sp >> 16].region is not (2 or 3)) break;
                if (tlb.TLB_Read(sp, 32, out uint value) < 0) break;
                if ((value & 1) != 0 || BreakpointAt(value) == null) continue;
                trace.Append($"[{sp:X8}] -> {value:X8}\n");
                frames.Add((0, value, sp, 4));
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
                    if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(slave ? 1 : 0) == true)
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\SAT_SH2_Registers_{Position:X8}.txt");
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\SAT_SH2_StackTrace_{Position:X8}.txt");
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

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Memory Dump");

                        string path = TryNextFileName($"Dumps\\SAT_SH2_Registers_{Position:X8}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\SAT_SH2_StackTrace_{Position:X8}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\SAT_SH2_Dump_{Position:X8}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>(RAM.HIGH_RAM, RAM.SIZE_HIGH_RAM).ToArray());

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
            if ((uint)index >= (uint)MemoryLayout.SH2_ICACHE_ENTRIES) return false;
            BreakpointEntry* breakpoint = Breakpoints + index;
            BreakpointCount += (breakType != 0 ? 1 : 0) - (breakpoint->OpType != 0 ? 1 : 0);
            breakpoint->OpType = breakType;
            breakpoint->Flags = breakFlags;
            if (BreakpointResume == breakpoint) BreakpointResume = null;
            ConsoleOutput.PrintLine(BPCColor, breakType != 0 ? $"[BREAKPOINT] {(slave ? "Slave" : "Master")} SH2 Marker Set: entry {index:X}" : $"[BREAKPOINT] {(slave ? "Slave" : "Master")} SH2 Marker Cleared: entry {index:X}");
            return true;
        }
    }
}
