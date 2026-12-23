using System.Collections.Concurrent;
using System.IO;
using PX86;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        /*
           Break Point Operations - the recompiler compiles around a marked word and runs it
           alone after HandleBreakpoint (JITx86_VR4300 ChainRecompile).
       */
        private uint BPCColor = 0xFF4D9D;
        // Set from any thread; applied by the emulation thread, which owns the recompiler's caches.
        private readonly ConcurrentQueue<(int Index, byte Type, byte Flags)> breakpointRequests = new();
        internal bool BreakpointRequestsPending => !breakpointRequests.IsEmpty;

        // The breakpoint-cache index of the word a virtual address fetches now (RDRAM or the SP
        // memories); -1 where there is none.
        internal int BreakpointIndex(ulong address)
        {
            if (!tlb.Peek(address, out uint physical)) return -1;
            if (physical < RAM.RDRAMSize) return (int)(physical >> 2);
            if (physical >= SPPhysicalBase && physical < SPPhysicalBase + (uint)(SPICacheEntries << 2))
                return RDRAMICacheEntries + (int)((physical - SPPhysicalBase) >> 2);
            return -1;
        }

        public int HandleBreakpoint(BreakpointEntry* breakpoint)
        {
            switch (breakpoint->OpType)
            {
                case BPOperation.Pause: //------------------------- System pause
                    if (CanResume(breakpoint)) return 0;
                    // Its CDP options (condition, log, hits) may let it run on.
                    if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(0) == true || Withdrawn((int)(breakpoint - Breakpoints)))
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={(ulong)runState->GlobalIndex << 2:X16}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\N64_Registers_{(ulong)runState->GlobalIndex << 2:X16}.txt");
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
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={(ulong)runState->GlobalIndex << 2:X16} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\N64_StackTrace_{(ulong)runState->GlobalIndex << 2:X16}.txt");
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

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={(ulong)runState->GlobalIndex << 2:X16} Memory Dump");

                        string path = TryNextFileName($"Dumps\\N64_Registers_{(ulong)runState->GlobalIndex << 2:X16}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\N64_StackTrace_{(ulong)runState->GlobalIndex << 2:X16}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\N64_Dump_{(ulong)runState->GlobalIndex << 2:X16}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>(RAM.RDRAMPtr, (int)RAM.InstalledRDRAMSize).ToArray());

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

        // Taken away meanwhile, with its mark still here until the slice ends.
        private bool Withdrawn(int index)
        {
            bool withdrawn = false;
            foreach (var request in breakpointRequests)
                if (request.Index == index) withdrawn = request.Type == 0;
            return withdrawn;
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

        // Marks (type 0 clears) the word a virtual address fetches now.
        public bool SetBreakpoint(ulong address, byte breakType, byte breakFlags)
        {
            int index = BreakpointIndex(address);
            return index >= 0 && SetPhysicalBreakpoint(index, breakType, breakFlags);
        }

        // Marks (type 0 clears) an entry of the breakpoint cache; the emulation thread applies it.
        public bool SetPhysicalBreakpoint(int index, byte breakType, byte breakFlags)
        {
            if ((uint)index >= (uint)CodeICacheEntries)
                return false;
            breakpointRequests.Enqueue((index, breakType, breakFlags));
            return true;
        }

        // Emulation thread, between slices: blocks holding a changed word are withdrawn so the
        // next arrival compiles around it.
        internal void ApplyBreakpointRequests()
        {
            while (breakpointRequests.TryDequeue(out var request))
            {
                ref BreakpointEntry breakpoint = ref Breakpoints[request.Index];
                BreakpointCount += (request.Type != 0 ? 1 : 0) - (breakpoint.OpType != 0 ? 1 : 0);
                breakpoint.OpType = request.Type;
                breakpoint.Flags = request.Flags;
                if (BreakpointResume == Breakpoints + request.Index) BreakpointResume = null;
                JITx86_VR4300.InvalidateOverlappingBlocksForWrite(CodeICache, CodeICacheEntries, request.Index, 1);

                uint physical = request.Index < RDRAMICacheEntries ? (uint)request.Index << 2
                    : SPPhysicalBase + ((uint)(request.Index - RDRAMICacheEntries) << 2);
                ConsoleOutput.PrintLine(BPCColor, request.Type != 0
                    ? $"[BREAKPOINT] Marker Set: physical {physical:X8}"
                    : $"[BREAKPOINT] Marker Cleared: physical {physical:X8}");
            }
        }
    }
}
