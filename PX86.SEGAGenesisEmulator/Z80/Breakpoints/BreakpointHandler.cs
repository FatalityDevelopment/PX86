using System.IO;
using System.Text;
using PX86;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.Z80
{
    public unsafe partial class Z80
    {
        /*
           Break Point Operations - Handled by the interpreter
       */
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        private uint BPCColor = 0xFF4D9D;

        // The breakpoint cache (MemoryLayout); read only while any is set.
        public readonly BreakpointEntry* Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.Z80_BREAKPOINTS);
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // instruction instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        internal HWController.Cartridge? cartridge;

        // The breakpoint of the byte a Z80 address fetches now: its RAM (mirrored below 0x4000);
        // code run through the 68000 bank window has none.
        internal BreakpointEntry* BreakpointAt(uint address) =>
            (address & 0xFFFF) < 0x4000 ? Breakpoints + (address & (RAM.SIZE_Z80_RAM - 1)) : null;

        public string regDump() =>
            $"PC={Position:X4} AF={GPr[AF].u16:X4} BC={GPr[BC].u16:X4} DE={GPr[DE].u16:X4} HL={GPr[HL].u16:X4} " +
            $"IX={GPr[IX].u16:X4} IY={GPr[IY].u16:X4} SP={GPr[SP].u16:X4}\r\n";

        // The Z80 keeps no frames: the words from SP up, read as return addresses.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            uint sp = GPr[SP].u16;
            trace.Append($"Addr={Position:X4} SP={sp:X4}\n");
            frames?.Add((0, Position, sp, 0));
            for (int depth = 0; depth < 16 && sp + 1 < 0x4000; depth++, sp += 2)
            {
                uint value = (uint)(RAM.Z80_RAM[sp & 0x1FFF] | RAM.Z80_RAM[(sp + 1) & 0x1FFF] << 8);
                trace.Append($"[{sp:X4}] -> {value:X4}\n");
                frames?.Add((0, value, sp, 2));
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X4}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GEN_Z80_Registers_{Position:X4}.txt");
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X4} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GEN_Z80_StackTrace_{Position:X4}.txt");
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

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X4} Memory Dump");

                        string path = TryNextFileName($"Dumps\\GEN_Z80_Registers_{Position:X4}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GEN_Z80_StackTrace_{Position:X4}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GEN_Z80_Dump_{Position:X4}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>(RAM.Z80_RAM, RAM.SIZE_Z80_RAM).ToArray());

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
            if ((uint)index >= (uint)RAM.SIZE_Z80_RAM) return false;
            ref BreakpointEntry breakpoint = ref Breakpoints[index];
            BreakpointCount += (breakType != 0 ? 1 : 0) - (breakpoint.OpType != 0 ? 1 : 0);
            breakpoint.OpType = breakType;
            breakpoint.Flags = breakFlags;
            if (BreakpointResume == Breakpoints + index) BreakpointResume = null;
            ConsoleOutput.PrintLine(BPCColor, breakType != 0 ? $"[BREAKPOINT] Z80 Marker Set: entry {index:X}" : $"[BREAKPOINT] Z80 Marker Cleared: entry {index:X}");
            return true;
        }
    }
}
