using System.IO;
using System.Text;
using PX86;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        /*
           Break Point Operations - Handled by the interpreter
       */
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        private uint BPCColor = 0xFF4D9D;

        // The breakpoint of the halfword a CPU address fetches now; null where nothing executes.
        internal BreakpointEntry* BreakpointAt(uint address)
        {
            if (RegionBreakpoints == null) return null;
            ref TLB.MapEntry entry = ref tlb.fetchTable[address >> 12];
            if (entry.ramType != TLB.RAM_TYPE_CACHED && entry.ramType != TLB.RAM_TYPE_ROM) return null;
            BreakpointEntry* region = (uint)entry.region < (uint)RegionBreakpoints.Length ? RegionBreakpoints[entry.region] : null;
            uint index = ((address & ~1u) - entry.vBase) >> 1;
            return region == null || index >= (uint)RegionEntries[entry.region] ? null : region + index;
        }

        public string regDump()
        {
            StringBuilder text = new($"PC={Position:X8} CPSR={*CPSR:X8}\r\n");
            for (int i = 0; i < 16; i++)
                text.Append($"R{i,-2}={GPr[i].u32:X8}" + ((i & 3) == 3 ? "\r\n" : "  "));
            return text.ToString();
        }

        // ARM code keeps no frame chain: LR, then the words from SP up that point at executable
        // memory (candidate saved return addresses).
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null) =>
            StackTrace(Position, GPr[13].u32, GPr[14].u32, frames);

        // The same from any context, such as a thread's saved one.
        internal string StackTrace(uint pc, uint sp, uint lr, List<(uint Entry, uint PC, uint SP, uint Size)>? frames)
        {
            StringBuilder trace = new();
            trace.Append($"Addr={pc:X8} SP={sp:X8} LR={lr:X8}\n");
            frames?.Add((0, pc, sp, 0));
            frames?.Add((0, lr & ~1u, sp, 0));
            for (int depth = 0; depth < 64; depth++, sp += 4)
            {
                // The data map: stacks are often in DTCM, which instruction fetches do not see.
                ref TLB.MapEntry entry = ref tlb.table[sp >> 12];
                if (entry.mem8 == null || entry.ramType is not (TLB.RAM_TYPE_CACHED or TLB.RAM_TYPE_DBGWATCH)) break;
                uint word = *(uint*)(entry.mem8 + ((sp & ~3u) - entry.vBase));
                if (BreakpointAt(word & ~1u) == null) continue;
                trace.Append($"[{sp:X8}] -> {word & ~1u:X8}\n");
                frames?.Add((0, word & ~1u, sp, 4));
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\NDS_ARM9_Registers_{Position:X8}.txt");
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
                                string path = TryNextFileName($"Dumps\\NDS_ARM9_StackTrace_{Position:X8}.txt");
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

                        string path = TryNextFileName($"Dumps\\NDS_ARM9_Registers_{Position:X8}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\NDS_ARM9_StackTrace_{Position:X8}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\NDS_ARM9_Dump_{Position:X8}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM).ToArray());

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

        // Marks (type 0 clears) the halfword a CPU address fetches now.
        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            BreakpointEntry* entry = BreakpointAt(address);
            return entry != null && SetBreakpointEntry(entry, breakType, breakFlags);
        }

        // Marks (type 0 clears) the halfword 'index' of a region (RegionCaches order).
        public bool SetPhysicalBreakpoint(int region, int index, byte breakType, byte breakFlags)
        {
            if ((uint)region >= (uint)RegionBreakpoints.Length || RegionBreakpoints[region] == null || (uint)index >= (uint)RegionEntries[region])
                return false;
            return SetBreakpointEntry(RegionBreakpoints[region] + index, breakType, breakFlags);
        }

        private bool SetBreakpointEntry(BreakpointEntry* entry, byte breakType, byte breakFlags)
        {
            BreakpointCount += (breakType != 0 ? 1 : 0) - (entry->OpType != 0 ? 1 : 0);
            entry->OpType = breakType;
            entry->Flags = breakFlags;
            if (BreakpointResume == entry) BreakpointResume = null;
            ConsoleOutput.PrintLine(BPCColor, breakType != 0 ? $"[BREAKPOINT] ARM9 Marker Set" : $"[BREAKPOINT] ARM9 Marker Cleared");
            return true;
        }

        // A launch emptied the cache. A trace goes on.
        internal void ResetBreakpoints()
        {
            BreakpointCount = tracing ? TraceBias : 0;
            BreakpointResume = null;
        }
    }
}
