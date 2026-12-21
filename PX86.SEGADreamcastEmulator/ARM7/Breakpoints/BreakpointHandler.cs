using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        /*
            Break Point Operations - Handled by the interpreter to not mess up the JIT recompiler
        */
        [Flags]
        public enum BPFlags : byte
        {
            None = 0,
            PauseEmulator = 1 << 0,
            ConsoleOutput = 1 << 1,
            FileOutput = 1 << 2
        }

        private const uint BPCColor = 0xFF4D9D;
        public const byte BP_Pause = 0x01;
        public const byte BP_RegDump = 0x02;
        public const byte BP_StackTrace = 0x03;
        public const byte BP_MemDump = 0x04;

        // The marked opcode at GlobalIndex is about to run: 0 runs it, BreakPointOperation stops
        // before it.
        public int HandleBreakpoint()
        {
            ref XCacheEntry xcache = ref XCache[runState->GlobalIndex];
            if (xcache.breakPointOpType is 0 or > BP_MemDump) return UnknownBreakPointOperation;
            byte flags = xcache.breakPointFlags;
            bool pause = xcache.breakPointOpType == BP_Pause || (flags & (byte)BPFlags.PauseEmulator) != 0;
            bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
            bool file = (flags & (byte)BPFlags.FileOutput) != 0;
            if (pause && CanResume()) return 0;

            switch (xcache.breakPointOpType)
            {
                case BP_RegDump: //------------------------- Register dump
                    if (console) ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8}\n{regDump()}");
                    if (file) File.WriteAllText(TryNextFileName($"ARM7_Registers_{Position:X8}.txt"), regDump());
                    break;
                case BP_StackTrace: //------------------------- Stack trace
                    if (console) ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Stack Trace:\n{StackTrace()}");
                    if (file) File.WriteAllText(TryNextFileName($"ARM7_StackTrace_{Position:X8}.txt"), StackTrace());
                    break;
                case BP_MemDump: //------------------------- Memory dump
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
            ref XCacheEntry xcache = ref XCache[runState->GlobalIndex];
            xcache.breakPointResume = (byte)(1 - xcache.breakPointResume);
            return xcache.breakPointResume == 0;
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
            ref XCacheEntry xcache = ref XCache[index];
            xcache.breakPointOpType = breakType;
            xcache.breakPointFlags = breakFlags;
            xcache.breakPointResume = 0;
            // Blocks that hold the opcode go; decoded again, only the interpreter runs it.
            decodedPages[index / CachePageEntries] = 1;
            InvalidateCacheRange((uint)index << 2, 4);
            ICache[index].cacheValid = false;
            return true;
        }
    }
}
