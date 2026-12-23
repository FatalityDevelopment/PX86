using System.Collections.Concurrent;
using System.Text;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        /*
            Break Point Operations - the recompiler never compiles a breakpoint address into a
            block. Arriving there misses to Recompile, which calls HandleBreakpoint and then runs
            that one instruction alone (the single-step tail), as the PS2 interpreter wrapper does.
        */
        private const uint BPCColor = 0xFF4D9D;

        // Set breakpoints by the address they were set at, for the debugger list and the launch
        // reapply: a linear address, or (bit 32 set) a physical one given as such.
        private readonly Dictionary<ulong, (uint Physical, byte Type, byte Flags)> breakpointList = new();
        private readonly ConcurrentQueue<(ulong Key, byte Type, byte Flags)> breakpointRequests = new();
        private volatile int breakpointRequestCount;
        internal bool BreakpointRequestsPending => breakpointRequestCount != 0 || Tracing != traceWanted;

        internal (int Processor, int Space, uint Address, byte Type, byte Flags)[] Breakpoints()
        {
            lock (breakpointList)
                return breakpointList.Select(b => (0, b.Key >> 32 == 0 ? 0 : b.Value.Physical >= RAM.FLASH_BASE ? 3 : 2,
                    b.Key >> 32 != 0 && b.Value.Physical >= RAM.FLASH_BASE ? b.Value.Physical - RAM.FLASH_BASE : (uint)b.Key,
                    b.Value.Type, b.Value.Flags)).ToArray();
        }

        internal BreakpointEntry* BreakpointAt(uint physical) =>
            physical < RAM.SIZE_RAM ? RAM_Breakpoints + physical :
            physical >= RAM.FLASH_BASE ? ROM_Breakpoints + (physical - RAM.FLASH_BASE) : null;

        // Read only by the recompiler while compiling.
        internal bool HasBreakpoint(uint physical)
        {
            BreakpointEntry* entry = BreakpointAt(physical);
            return entry != null && entry->OpType != 0;
        }

        // Any thread. Applied by the emulator thread (ApplyBreakpointRequests), which owns the
        // JIT cache; a type of 0 clears the breakpoint.
        public void SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            breakpointRequests.Enqueue((address, breakType, breakFlags));
            Interlocked.Increment(ref breakpointRequestCount);
        }

        // The same, at a physical address (main RAM, or the flash at FLASH_BASE), whatever maps it.
        public void SetPhysicalBreakpoint(uint physical, byte breakType, byte breakFlags)
        {
            breakpointRequests.Enqueue(((1UL << 32) | physical, breakType, breakFlags));
            Interlocked.Increment(ref breakpointRequestCount);
        }

        internal void ApplyBreakpointRequests()
        {
            while (breakpointRequests.TryDequeue(out var request))
            {
                Interlocked.Decrement(ref breakpointRequestCount);
                ApplyBreakpoint(request.Key, request.Type, request.Flags);
            }
            if (Tracing != traceWanted) ApplyTrace();
        }

        // Linear to physical by reading the guest page tables (32-bit, 4 KB and 4 MB pages):
        // no TLB fill, no fault, no guest state change. False when it is not mapped.
        internal bool BreakpointPhysical(uint address, out uint physical)
        {
            physical = address;
            if (Paging)
            {
                byte* ram = (byte*)runState->MainRAM;
                uint directory = (CR3 & 0xFFFFF000) & RAM.RAM_MASK;
                uint pde = *(uint*)(ram + directory + (address >> 22) * 4);
                if ((pde & 1) == 0) return false;
                if ((pde & 0x80) != 0 && (CR4 & 0x10) != 0)
                    physical = (pde & 0xFFC00000) | (address & 0x3FFFFF);
                else
                {
                    uint pte = *(uint*)(ram + ((pde & 0xFFFFF000) & RAM.RAM_MASK) + ((address >> 12) & 0x3FF) * 4);
                    if ((pte & 1) == 0) return false;
                    physical = (pte & 0xFFFFF000) | (address & 0xFFF);
                }
            }
            if (physical < RAM.RAM_APERTURE || physical >= 0xF0000000 && physical < 0xF8000000) physical &= RAM.RAM_MASK;
            return physical < RAM.SIZE_RAM || physical >= RAM.FLASH_BASE;
        }

        private void ApplyBreakpoint(ulong key, byte breakType, byte breakFlags)
        {
            // A clear uses the physical address the breakpoint was set at.
            uint address = (uint)key, physical;
            bool mapped;
            lock (breakpointList)
            {
                if (breakType == 0 && breakpointList.TryGetValue(key, out var set))
                {
                    physical = set.Physical;
                    mapped = true;
                }
                else if (key >> 32 != 0)
                {
                    physical = address;
                    mapped = true;
                }
                else mapped = BreakpointPhysical(address, out physical);
            }
            BreakpointEntry* breakpoint = mapped ? BreakpointAt(physical) : null;
            if (breakpoint == null)
            {
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] {address:X8} is not mapped executable memory.");
                return;
            }
            BreakpointCount += (breakType != 0 ? 1 : 0) - (breakpoint->OpType != 0 ? 1 : 0);
            breakpoint->OpType = breakType;
            breakpoint->Flags = breakFlags;
            if (BreakpointResume == breakpoint) BreakpointResume = null;
            lock (breakpointList)
            {
                if (breakType != 0) breakpointList[key] = (physical, breakType, breakFlags);
                else breakpointList.Remove(key);
            }
            // Compiled code holding the address is withdrawn; the next arrival misses to Recompile.
            JITx86_x86ia32.DropCode(physical);

            string cacheName = physical >= RAM.FLASH_BASE ? "ROM" : "RAM";
            if (breakType != 0)
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Set: {address:X8} Physical: {physical:X8} Cache: {cacheName}");
            else
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Cleared: {address:X8}");
        }

        // A debugger step is running: the breakpoint path ends the chain after its tail.
        internal bool DebugStep;

        // One instruction while paused (the emulation thread is idle). The PC is marked for this
        // arrival as a breakpoint already resumed, so the chain's entry misses to Recompile and
        // runs it alone (the single-step tail); DebugStep has the chain leave right after it.
        internal int StepInstruction(HWController.HWController hw)
        {
            if (BreakpointRequestsPending) ApplyBreakpointRequests();
            if (!BreakpointPhysical(PC, out uint physical)) return HardwareUnavailable;
            BreakpointEntry* entry = BreakpointAt(physical);
            if (entry == null) return HardwareUnavailable;
            bool marked = entry->OpType != 0;
            if (!marked)
            {
                entry->OpType = BPOperation.Pause;
                entry->Flags = (byte)BPFlags.PauseEmulator;
                BreakpointCount++;
                JITx86_x86ia32.DropCode(physical);
            }
            DebugStep = true;
            uint pc = PC;
            ulong retired = RetiredInstructions;
            int ran, tries = 0;
            // One that leaves the native code before it ran (a miss, a service) meets its own mark
            // again on the way back: it is still to run.
            do
            {
                BreakpointResume = entry;
                ran = RunSlice(1, hw);
            }
            while (ran == BreakPointOperation && PC == pc && RetiredInstructions == retired &&
                !Debugger.MemoryWatches.Stopped && ++tries < 8);
            DebugStep = false;
            if (!marked)
            {
                entry->OpType = 0;
                entry->Flags = 0;
                BreakpointCount--;
            }
            if (BreakpointResume == entry) BreakpointResume = null;
            return ran;
        }

        // A fresh launch cleared the breakpoint cache with the rest of Unified Memory.
        internal void ReapplyBreakpoints()
        {
            BreakpointCount = 0;
            BreakpointResume = null;
            lock (breakpointList)
                foreach (var breakpoint in breakpointList.Values)
                {
                    BreakpointEntry* entry = BreakpointAt(breakpoint.Physical);
                    if (entry == null) continue;
                    if (entry->OpType == 0) BreakpointCount++;
                    entry->OpType = breakpoint.Type;
                    entry->Flags = breakpoint.Flags;
                }
        }

        internal int HandleBreakpoint(uint physical)
        {
            ref BreakpointEntry breakpoint = ref *BreakpointAt(physical);
            byte flags = breakpoint.Flags;
            bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
            bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
            bool file = (flags & (byte)BPFlags.FileOutput) != 0;

            switch (breakpoint.OpType)
            {
                case BPOperation.Pause: //------------------------- System pause
                    if (CanResume(physical)) return 0;
                    // Its CDP options (condition, log, hits) may let it run on.
                    if (GameConsole.ActiveConsole?.Grpc?.BreakpointPasses(0) == true)
                    {
                        BreakpointResume = null;
                        return 0;
                    }
                    return BreakPointOperation;
                case BPOperation.RegDump: //------------------------- Register dump
                    {
                        if (pause && CanResume(physical))
                            return 0;

                        if (console || file)
                        {
                            string dump = RegDump();

                            if (console)
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={PC:X8}\n{dump}");

                            if (file)
                                File.WriteAllText(TryNextFileName($"Dumps\\XBOX_Registers_{PC:X8}.txt"), dump);
                        }

                        return pause ? BreakPointOperation : 0;
                    }
                case BPOperation.StackTrace: //------------------------- Stack trace
                    {
                        if (pause && CanResume(physical))
                            return 0;

                        if (console || file)
                        {
                            string trace = StackTrace();

                            if (console)
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={PC:X8} Stack Trace:\n{trace}");

                            if (file)
                                File.WriteAllText(TryNextFileName($"Dumps\\XBOX_StackTrace_{PC:X8}.txt"), trace);
                        }

                        return pause ? BreakPointOperation : 0;
                    }
                case BPOperation.MemDump: //------------------------- Memory dump
                    {
                        if (pause && CanResume(physical))
                            return 0;

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={PC:X8} Memory Dump");

                        string path = TryNextFileName($"Dumps\\XBOX_Registers_{PC:X8}.txt");
                        File.WriteAllText(path, RegDump());
                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\XBOX_StackTrace_{PC:X8}.txt");
                        File.WriteAllText(path, StackTrace());
                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\XBOX_Dump_{PC:X8}.bin");
                        File.WriteAllBytes(path, new ReadOnlySpan<byte>((void*)runState->MainRAM, RAM.SIZE_RAM).ToArray());
                        ConsoleOutput.PrintLine(BPCColor, $"    RAM dumped to '{path}'");

                        return pause ? BreakPointOperation : 0;
                    }
                default:
                    return UnknownBreakPointOperation;
            }
        }

        // The first arrival pauses; arriving again after the pause continues.
        private bool CanResume(uint physical)
        {
            BreakpointEntry* entry = BreakpointAt(physical);
            if (BreakpointResume == entry)
            {
                BreakpointResume = null;
                return true;
            }
            BreakpointResume = entry;
            return false;
        }

        private string RegDump() =>
            $"PC={PC:X8} EIP={EIP:X8}\n" + ReadDebugRegisters();

        // The stack from ESP, then the EBP frame chain, through the current translation.
        internal string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder text = new();
            uint esp = GPr[4], ebp = GPr[5];
            frames?.Add((0, PC, esp, 0));
            text.AppendLine($"ESP={esp:X8} EBP={ebp:X8}");
            for (int i = 0; i < 16; i++)
                if (ReadStack(esp + (uint)i * 4, out uint value)) text.AppendLine($"  [ESP+{i * 4:X2}] {value:X8}");
            text.AppendLine("Frames:");
            for (int depth = 0; depth < 32 && ebp != 0; depth++)
            {
                if (!ReadStack(ebp + 4, out uint returnAddress) || !ReadStack(ebp, out uint next)) break;
                text.AppendLine($"  #{depth} return={returnAddress:X8} frame={ebp:X8}");
                frames?.Add((0, returnAddress, ebp + 8, next > ebp ? next - ebp : 0));
                if (next <= ebp) break;
                ebp = next;
            }
            return text.ToString();
        }

        private bool ReadStack(uint address, out uint value)
        {
            value = 0;
            if (!BreakpointPhysical(address, out uint physical) || physical > RAM.SIZE_RAM - 4) return false;
            value = *(uint*)((byte*)runState->MainRAM + physical);
            return true;
        }

        private static string TryNextFileName(string fileName)
        {
            string directory = Path.GetDirectoryName(fileName) ?? "";
            if (directory.Length != 0) Directory.CreateDirectory(directory);
            if (!File.Exists(fileName)) return fileName;
            string name = Path.GetFileNameWithoutExtension(fileName), extension = Path.GetExtension(fileName);
            for (int i = 1; ; i++)
            {
                string candidate = Path.Combine(directory, $"{name}_{i}{extension}");
                if (!File.Exists(candidate)) return candidate;
            }
        }
    }
}
