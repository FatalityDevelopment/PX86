using PX86;
using PX86.PS1Emulator.Memory;
using System;
using System.IO;

namespace PX86.PS1Emulator.CPU
{
    public unsafe partial class CPU
    {
        /*
           Break Point Operations - Handled by the interpreter
       */
        private uint BPCColor = 0xFF4D9D;

        public int HandleBreakpoint()
        {
            ref BreakpointEntry breakpoint = ref Breakpoints[runState->GlobalIndex];

            switch (breakpoint.OpType)
            {
                case BPOperation.Pause: //------------------------- System pause
                    if (CanResume()) return 0;
                    // Its CDP options (condition, log, hits) may let it run on.
                    if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(0) == true)
                    {
                        BreakpointResume = null;
                        return 0;
                    }
                    return BreakPointOperation;
                case BPOperation.RegDump: //------------------------- Register dump
                    {
                        byte flags = breakpoint.Flags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
                        bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
                        bool file = (flags & (byte)BPFlags.FileOutput) != 0;

                        if (pause && CanResume())
                            return 0;

                        if (console || file)
                        {
                            string dump = regDump();

                            if (console)
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\PS1_Registers_{Position:X8}.txt");
                                System.IO.File.WriteAllText(path, dump);
                            }
                        }

                        return pause ? BreakPointOperation : 0;
                    }
                case BPOperation.StackTrace: //------------------------- Stack trace
                    {
                        byte flags = breakpoint.Flags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
                        bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
                        bool file = (flags & (byte)BPFlags.FileOutput) != 0;

                        if (pause && CanResume())
                            return 0;

                        if (console || file)
                        {
                            string trace = StackTrace();

                            if (console)
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\PS1_StackTrace_{Position:X8}.txt");
                                System.IO.File.WriteAllText(path, trace);
                            }
                        }

                        return pause ? BreakPointOperation : 0;
                    }
                case BPOperation.MemDump: //------------------------- Memory dump
                    {
                        byte flags = breakpoint.Flags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
                        bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
                        bool file = (flags & (byte)BPFlags.FileOutput) != 0;

                        if (pause && CanResume())
                            return 0;

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Memory Dump");

                        string path = TryNextFileName($"Dumps\\PS1_Registers_{Position:X8}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\PS1_StackTrace_{Position:X8}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\PS1_Dump_{Position:X8}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>(RAM.MainRAM, (int)RAM.SIZE_RAM).ToArray());

                        ConsoleOutput.PrintLine(BPCColor, $"    RAM dumped to '{path}'");


                        return pause ? BreakPointOperation : 0;
                    }
                case 0x05: //------------------------- 

                case 0x06: //------------------------- 
                case 0x07: //------------------------- 
                default:
                    return UnknownBreakPointOperation;
            }
        }
        private bool CanResume()
        {
            // A pausing breakpoint stops once; on resume its opcode runs.
            BreakpointEntry* entry = Breakpoints + runState->GlobalIndex;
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
            if (!System.IO.File.Exists(fileName))
                return fileName;

            string directory = Path.GetDirectoryName(fileName) ?? "";
            string name = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);

            int index = 1;
            string nextFileName;

            do { nextFileName = Path.Combine(directory, $"{name}_{index++}{extension}"); }
            while (System.IO.File.Exists(nextFileName));

            return nextFileName;
        }

        // A launch emptied the cache.
        internal void ResetBreakpoints()
        {
            BreakpointCount = tracing ? TraceBias : 0;
            BreakpointResume = null;
        }

        public void SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            uint bAddr = 0, pAddr = 0;
            uint* backing = null;

            if (tlb.TranslateAddress(address, ref bAddr, ref pAddr, ref backing) != 0)
                return;
            SetPhysicalBreakpoint(backing, pAddr, breakType, breakFlags);
        }

        // The breakpoint at a byte offset of executable memory (main RAM, the BIOS).
        public void SetPhysicalBreakpoint(uint* backing, uint pAddr, byte breakType, byte breakFlags)
        {
            BreakpointEntry* breakpoints;
            string cacheName;
            if (backing == RAM.MainRAM)
            {
                breakpoints = CPU_RAM_Breakpoints;
                cacheName = "RAM";
            }
            else if (backing == RAM.ROM0)
            {
                breakpoints = CPU_ROM0_Breakpoints;
                cacheName = "ROM0";
            }
            else
                return;

            int index = (int)(pAddr >> 2);
            if ((uint)index >= (uint)ExecWords(backing))
                return;

            ref BreakpointEntry breakpoint = ref breakpoints[index];
            BreakpointCount += (breakType != 0 ? 1 : 0) - (breakpoint.OpType != 0 ? 1 : 0);
            breakpoint.OpType = breakType;
            breakpoint.Flags = breakFlags;
            if (BreakpointResume == breakpoints + index) BreakpointResume = null;

            if (breakType != 0)
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Set: {cacheName}+{pAddr:X8}");
            else
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Cleared: {cacheName}+{pAddr:X8}");
        }
    }
}
