using System.IO;
using System.Text;
using PX86;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.M68000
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
        public readonly BreakpointEntry* Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.M68000_BREAKPOINTS);
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // instruction instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        internal HWController.Cartridge? cartridge;

        // The breakpoint of the halfword a 68000 address fetches now (cartridge ROM by its current
        // banking, or main RAM); null elsewhere.
        internal BreakpointEntry* BreakpointAt(uint address)
        {
            address &= 0xFFFFFE;
            int type = tlb.TypeAt(address);
            if (type == TLB.RAM_TYPE_RAM)
                return Breakpoints + MemoryLayout.BREAKPOINT_MAIN_RAM + ((address & (RAM.SIZE_MAIN_RAM - 1)) >> 1);
            if (type is not (TLB.RAM_TYPE_ROM or TLB.RAM_TYPE_CARTRIDGE) || cartridge == null) return null;
            int offset = cartridge.RomOffset(address);
            return offset < 0 || offset >= 0x1000000 ? null : Breakpoints + MemoryLayout.BREAKPOINT_ROM + (offset >> 1);
        }

        public string regDump()
        {
            StringBuilder text = new($"PC={Position:X6} SR={*SR:X4}\r\n");
            for (int i = 0; i < 8; i++) text.Append($"D{i}={GPr[i].u32:X8}" + (i == 7 ? "\r\n" : " "));
            for (int i = 0; i < 8; i++) text.Append($"A{i}={GPr[8 + i].u32:X8}" + (i == 7 ? "\r\n" : " "));
            return text.ToString();
        }

        // The 68000 keeps no frame chain: the longwords from A7 up that point at executable memory.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            uint sp = GPr[A7].u32 & 0xFFFFFE;
            trace.Append($"Addr={Position:X6} SP={sp:X6}\n");
            frames?.Add((0, Position, sp, 0));
            for (int depth = 0; depth < 32 && (sp & 0xFF0000) == 0xFF0000; depth++, sp += 2)
            {
                uint offset = sp & (RAM.SIZE_MAIN_RAM - 1);
                if (offset + 4 > RAM.SIZE_MAIN_RAM) break;
                uint value = (uint)(RAM.MainRAM[offset] << 24 | RAM.MainRAM[offset + 1] << 16 | RAM.MainRAM[offset + 2] << 8 | RAM.MainRAM[offset + 3]);
                if ((value & 1) != 0 || value > 0xFFFFFF || BreakpointAt(value) == null) continue;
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X6}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\GEN_M68000_Registers_{Position:X6}.txt");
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
                                string path = TryNextFileName($"Dumps\\GEN_M68000_StackTrace_{Position:X6}.txt");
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

                        string path = TryNextFileName($"Dumps\\GEN_M68000_Registers_{Position:X6}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GEN_M68000_StackTrace_{Position:X6}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GEN_M68000_Dump_{Position:X6}.bin");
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

        // Marks (type 0 clears) the instruction an address fetches now.
        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            BreakpointEntry* entry = BreakpointAt(address);
            return entry != null && SetPhysicalBreakpoint((int)(entry - Breakpoints), breakType, breakFlags);
        }

        // Marks (type 0 clears) an entry of the breakpoint cache.
        public bool SetPhysicalBreakpoint(int index, byte breakType, byte breakFlags)
        {
            if ((uint)index >= (uint)MemoryLayout.BREAKPOINT_M68000_ENTRIES) return false;
            ref BreakpointEntry breakpoint = ref Breakpoints[index];
            BreakpointCount += (breakType != 0 ? 1 : 0) - (breakpoint.OpType != 0 ? 1 : 0);
            breakpoint.OpType = breakType;
            breakpoint.Flags = breakFlags;
            if (BreakpointResume == Breakpoints + index) BreakpointResume = null;
            ConsoleOutput.PrintLine(BPCColor, breakType != 0 ? $"[BREAKPOINT] M68000 Marker Set: entry {index:X}" : $"[BREAKPOINT] M68000 Marker Cleared: entry {index:X}");
            return true;
        }
    }
}
