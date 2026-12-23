using System.IO;
using PX86;
using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        /*
           Break Point Operations - Handled by the interpreter
       */
        private uint BPCColor = 0xFF4D9D;

        // The breakpoint of the code at a CPU address (one per halfword); null where nothing is
        // cached (I/O, video memory, the save chip, past the ROM).
        internal BreakpointEntry* BreakpointAt(uint address)
        {
            if (Breakpoints == null) return null;
            switch (address >> 24)
            {
                case 0: return address < 0x4000 ? Breakpoints + MemoryLayout.BREAKPOINT_BIOS + (address >> 1) : null;
                case 2: return Breakpoints + MemoryLayout.BREAKPOINT_EWRAM + ((address & 0x3FFFF) >> 1);
                case 3: return Breakpoints + MemoryLayout.BREAKPOINT_IWRAM + ((address & 0x7FFF) >> 1);
                case >= 8 and <= 0xD:
                    uint offset = address & 0x1FFFFFF;
                    return offset < (uint)bus.cartridge.ROMSize ? Breakpoints + MemoryLayout.BREAKPOINT_ROM + (offset >> 1) : null;
                default: return null;
            }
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={runState->Address:X8}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GBA_Registers_{runState->Address:X8}.txt");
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={runState->Address:X8} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GBA_StackTrace_{runState->Address:X8}.txt");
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

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={runState->Address:X8} Memory Dump");

                        string path = TryNextFileName($"Dumps\\GBA_Registers_{runState->Address:X8}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GBA_StackTrace_{runState->Address:X8}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GBA_Dump_{runState->Address:X8}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>(RAM.EWRAM, RAM.SIZE_EWRAM).ToArray());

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

        // Marks (type 0 clears) the code at a CPU address, where it is mapped now.
        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            BreakpointEntry* breakpoint = BreakpointAt(address);
            return breakpoint != null && SetPhysicalBreakpoint((int)(breakpoint - Breakpoints), breakType, breakFlags);
        }

        // Marks (type 0 clears) an entry of the breakpoint cache (MemoryLayout.BREAKPOINT_*).
        public bool SetPhysicalBreakpoint(int index, byte breakType, byte breakFlags)
        {
            if (Breakpoints == null || (uint)index >= MemoryLayout.BREAKPOINT_ENTRIES)
                return false;
            ref BreakpointEntry breakpoint = ref Breakpoints[index];
            BreakpointCount += (breakType != 0 ? 1 : 0) - (breakpoint.OpType != 0 ? 1 : 0);
            breakpoint.OpType = breakType;
            breakpoint.Flags = breakFlags;
            if (BreakpointResume == Breakpoints + index) BreakpointResume = null;

            if (breakType != 0)
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Set: entry {index:X6}");
            else
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Cleared: entry {index:X6}");
            return true;
        }
    }
}
