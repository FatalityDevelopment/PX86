using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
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
            if (breakpoint.OpType == BPOperation.Pause && GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(0) == true)
            {
                BreakpointResume = null;
                return 0;
            }

            switch (breakpoint.OpType)
            {
                case BPOperation.RegDump: //------------------------- Register dump
                    if (console) ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8}\n{regDump()}");
                    if (file) File.WriteAllText(TryNextFileName($"SH4_Registers_{Position:X8}.txt"), regDump());
                    break;
                case BPOperation.StackTrace: //------------------------- Stack trace
                    if (console) ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Stack Trace:\n{StackTrace()}");
                    if (file) File.WriteAllText(TryNextFileName($"SH4_StackTrace_{Position:X8}.txt"), StackTrace());
                    break;
                case BPOperation.MemDump: //------------------------- Memory dump
                {
                    ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Memory Dump");
                    string path = TryNextFileName($"SH4_Registers_{Position:X8}.txt");
                    File.WriteAllText(path, regDump());
                    ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");
                    path = TryNextFileName($"SH4_StackTrace_{Position:X8}.txt");
                    File.WriteAllText(path, StackTrace());
                    ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");
                    path = TryNextFileName($"SH4_Dump_{Position:X8}.bin");
                    File.WriteAllBytes(path, RAM.Bytes(RAM.MAIN_RAM));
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

        // Marks (or with type 0 clears) the opcode at a virtual address. False: nothing executes there.
        public bool SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            return ExecutionSlot(address, out int region, out int index) && SetPhysicalBreakpoint(region, index, breakType, breakFlags);
        }

        // Marks (or with type 0 clears) the halfword 'index' of a TLB region (REGION_*).
        public bool SetPhysicalBreakpoint(int region, int index, byte breakType, byte breakFlags)
        {
            if (region <= 0 || region >= RegionBreakpoints.Length || (uint)index >= (uint)RegionEntries[region])
                return false;
            BreakpointEntry* entry = RegionBreakpoints[region] + index;
            BreakpointCount += (breakType != 0 ? 1 : 0) - (entry->OpType != 0 ? 1 : 0);
            entry->OpType = breakType;
            entry->Flags = breakFlags;
            if (BreakpointResume == entry) BreakpointResume = null;
            // Blocks that hold the opcode go; decoded again, only the interpreter runs it.
            RegionCaches[region][index & ~(CachePageEntries - 1)].pageMayHoldCode = 1;
            JITx86.InvalidateOverlappingBlocksForWrite(region, index, 1);
            return true;
        }
    }
}
