using System.IO;
using PX86;
using PX86.SNESEmulator.Memory;
using Bus = PX86.SNESEmulator.Memory.Bus;

namespace PX86.SNESEmulator.GSU
{
    public unsafe partial class GSUProcessor
    {
        /*
           Break Point Operations - Handled by the interpreter
       */
        private uint BPCColor = 0xFF4D9D;

        // The breakpoint of the opcode at bank:address (PBR:R15, the GSU's PC), as Read_GSU maps it;
        // null outside the cartridge ROM and RAM.
        // Where the byte in the pipeline, the next instruction, was fetched from: one behind R15,
        // except in a jump's delay slot. The instruction loop follows it while it looks for the
        // debugger (BreakpointCount), a debugger step always.
        internal uint PipelineAddress = NotFollowed;
        // Not followed yet; and the NOP the chip starts with, which comes from no memory.
        internal const uint NotFollowed = uint.MaxValue, Started = uint.MaxValue - 1;
        internal uint Position => PipelineAddress < Started ? PipelineAddress
            : ((uint)programBank << 16) | (ushort)(GPr[15].u16 - 1);

        // Before the instruction in the pipeline runs: its address (as above); the next one is the
        // byte it fetches after its operands. STOP leaves the starting NOP behind.
        internal uint Follow()
        {
            uint address = PipelineAddress;
            int operands = pipeline switch { >= 0x05 and <= 0x0F or >= 0xA0 and <= 0xAF => 1, >= 0xF0 => 2, _ => 0 };
            PipelineAddress = pipeline == 0 ? Started : ((uint)programBank << 16) | (ushort)(GPr[15].u16 + operands);
            return address;
        }

        internal BreakpointEntry* BreakpointAt(uint address)
        {
            if (Breakpoints == null) return null;
            var cartridge = bus.cartridge;
            uint bank = (address >> 16) & 0xFF;
            if (bank < 0x40 && cartridge.ROMSize != 0)
                return Breakpoints + MemoryLayout.BREAKPOINT_GSU_ROM + Bus.MirrorROM((int)((bank << 15) | (address & 0x7FFF)), cartridge.ROMSize);
            if (bank <= 0x5F && cartridge.ROMSize != 0)
                return Breakpoints + MemoryLayout.BREAKPOINT_GSU_ROM + Bus.MirrorROM((int)(address & 0x1FFFFF), cartridge.ROMSize);
            if (bank >= 0x60 && cartridge.SRAMSize != 0)
                return Breakpoints + MemoryLayout.BREAKPOINT_GSU_SRAM + (int)(address & 0x1FFFFF) % cartridge.SRAMSize;
            return null;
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
                                string path = TryNextFileName($"Dumps\\GSU_Registers_{Position:X6}.txt");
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
                                string path = TryNextFileName($"Dumps\\GSU_StackTrace_{Position:X6}.txt");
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

                        string path = TryNextFileName($"Dumps\\GSU_Registers_{Position:X6}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GSU_StackTrace_{Position:X6}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\GSU_Dump_{Position:X6}.bin");
                        File.WriteAllBytes(path, bus.cartridge.SRAM.AsSpan(0, bus.cartridge.SRAMSize).ToArray());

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
            if (BreakpointCount == 0) PipelineAddress = NotFollowed;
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
