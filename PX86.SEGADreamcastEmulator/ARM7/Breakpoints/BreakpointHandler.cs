using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        /*
            Break Point Operations - Handled by the interpreter to not mess up the JIT recompiler
        */

        private const uint BPCColor = 0xFF4D9D;

        // The marked opcode at GlobalIndex is about to run: 0 runs it, BreakPointOperation stops
        // before it.
        public int HandleBreakpoint()
        {
            ref BreakpointEntry breakpoint = ref Breakpoints[runState->GlobalIndex];
            if (breakpoint.OpType is 0 or > BPOperation.MemDump) return UnknownBreakPointOperation;
            byte flags = breakpoint.Flags;
            bool pause = breakpoint.OpType == BPOperation.Pause || (flags & (byte)BPFlags.PauseEmulator) != 0;
            bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
            bool file = (flags & (byte)BPFlags.FileOutput) != 0;
            if (pause && CanResume()) return 0;
            // Its CDP options (condition, log, hits) may let it run on.
            if (breakpoint.OpType == BPOperation.Pause && GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(1) == true)
            {
                BreakpointResume = null;
                return 0;
            }

            switch (breakpoint.OpType)
            {
                case BPOperation.RegDump: //------------------------- Register dump
                    if (console) ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8}\n{regDump()}");
                    if (file) File.WriteAllText(TryNextFileName($"ARM7_Registers_{Position:X8}.txt"), regDump());
                    break;
                case BPOperation.StackTrace: //------------------------- Stack trace
                    if (console) ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Stack Trace:\n{StackTrace()}");
                    if (file) File.WriteAllText(TryNextFileName($"ARM7_StackTrace_{Position:X8}.txt"), StackTrace());
                    break;
                case BPOperation.MemDump: //------------------------- Memory dump
                {
                    ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Memory Dump");
                    string path = TryNextFileName($"ARM7_Registers_{Position:X8}.txt");
                    File.WriteAllText(path, regDump());
                    ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");
                    path = TryNextFileName($"ARM7_StackTrace_{Position:X8}.txt");
                    File.WriteAllText(path, StackTrace());
                    ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");
                    path = TryNextFileName($"ARM7_Dump_{Position:X8}.bin");
                    File.WriteAllBytes(path, RAM.Bytes(RAM.AICA_RAM));
                    ConsoleOutput.PrintLine(BPCColor, $"    RAM dumped to '{path}'");
                    break;
                }
            }
            return pause ? BreakPointOperation : 0;
        }

        // A pausing breakpoint stops once, then lets its opcode run.
        private bool CanResume()
        {
            BreakpointEntry* entry = Breakpoints + runState->GlobalIndex;
            if (BreakpointResume == entry)
            {
                BreakpointResume = null;
                return true;
            }
            BreakpointResume = entry;
            return false;
        }

        private static string TryNextFileName(string name)
        {
            Directory.CreateDirectory("Dumps");
            string fileName = Path.Combine("Dumps", name);
            for (int index = 1; File.Exists(fileName); index++)
                fileName = Path.Combine("Dumps", $"{Path.GetFileNameWithoutExtension(name)}_{index}{Path.GetExtension(name)}");
            return fileName;
        }

        // Marks (or with type 0 clears) the opcode at an address. False: nothing executes there.
        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            if ((address & 3) != 0 || address >= 0x00800000u)
                return false;
            int index = (int)((address & (RAM.SIZE_AICA_RAM - 1)) >> 2);
            BreakpointEntry* entry = Breakpoints + index;
            BreakpointCount += (breakType != 0 ? 1 : 0) - (entry->OpType != 0 ? 1 : 0);
            entry->OpType = breakType;
            entry->Flags = breakFlags;
            if (BreakpointResume == entry) BreakpointResume = null;
            // Blocks that hold the opcode go; decoded again, only the interpreter runs it.
            InvalidateCacheRange((uint)index << 2, 4);
            ICache[index].cacheValid = false;
            return true;
        }
    }
}
