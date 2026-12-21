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
        public const byte BP_Pause      = 0x01;
        public const byte BP_RegDump    = 0x02;
        public const byte BP_StackTrace = 0x03;
        public const byte BP_MemDump    = 0x04;

        // Set breakpoints by the address they were set at (linear, or physical when no
        // paging translation was given), for the debugger list and the launch reapply.
        private readonly Dictionary<uint, (uint Physical, byte Type, byte Flags)> breakpointList = new();
        private readonly ConcurrentQueue<(uint Address, byte Type, byte Flags)> breakpointRequests = new();
        private volatile int breakpointRequestCount;
        internal bool BreakpointRequestsPending => breakpointRequestCount != 0;

        internal (int Processor, uint Address, byte Type, byte Flags)[] Breakpoints()
        {
            lock (breakpointList)
                return breakpointList.Select(b => (0, b.Key, b.Value.Type, b.Value.Flags)).ToArray();
        }

        private BreakpointEntry* BreakpointAt(uint physical) =>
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

        internal void ApplyBreakpointRequests()
        {
            while (breakpointRequests.TryDequeue(out var request))
            {
                Interlocked.Decrement(ref breakpointRequestCount);
                ApplyBreakpoint(request.Address, request.Type, request.Flags);
            }
        }

        // Linear to physical by reading the guest page tables (32-bit, 4 KB and 4 MB pages):
        // no TLB fill, no fault, no guest state change. False when it is not mapped.
        private bool BreakpointPhysical(uint address, out uint physical)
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

        private void ApplyBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            // A clear uses the physical address the breakpoint was set at.
            uint physical;
            bool mapped;
            lock (breakpointList)
            {
                if (breakType == 0 && breakpointList.TryGetValue(address, out var set))
                {
                    physical = set.Physical;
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
            if (BreakpointResume == physical + 1) BreakpointResume = 0;
            lock (breakpointList)
            {
                if (breakType != 0) breakpointList[address] = (physical, breakType, breakFlags);
                else breakpointList.Remove(address);
            }
            // Compiled code holding the address is withdrawn; the next arrival misses to Recompile.
            JITx86_x86ia32.DropCode(physical);

            string cacheName = physical >= RAM.FLASH_BASE ? "ROM" : "RAM";
            if (breakType != 0)
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Set: {address:X8} Physical: {physical:X8} Cache: {cacheName}");
            else
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Cleared: {address:X8}");
        }

        // A fresh launch cleared the breakpoint cache with the rest of Unified Memory.
        internal void ReapplyBreakpoints()
        {
            BreakpointCount = 0;
            BreakpointResume = 0;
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
                case BP_Pause: //------------------------- System pause
                    if (CanResume(physical)) return 0;
                    return BreakPointOperation;
                case BP_RegDump: //------------------------- Register dump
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
                case BP_StackTrace: //------------------------- Stack trace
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
                case BP_MemDump: //------------------------- Memory dump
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
            if (BreakpointResume == physical + 1)
            {
                BreakpointResume = 0;
                return true;
            }
            BreakpointResume = physical + 1;
            return false;
        }

        private string RegDump() =>
            $"PC={PC:X8} EIP={EIP:X8}\n" + ReadDebugRegisters();

        // The stack from ESP, then the EBP frame chain, through the current translation.
        private string StackTrace()
        {
            StringBuilder text = new();
            uint esp = GPr[4], ebp = GPr[5];
            text.AppendLine($"ESP={esp:X8} EBP={ebp:X8}");
            for (int i = 0; i < 16; i++)
                if (ReadStack(esp + (uint)i * 4, out uint value)) text.AppendLine($"  [ESP+{i * 4:X2}] {value:X8}");
            text.AppendLine("Frames:");
            for (int depth = 0; depth < 32 && ebp != 0; depth++)
            {
                if (!ReadStack(ebp + 4, out uint returnAddress) || !ReadStack(ebp, out uint next)) break;
                text.AppendLine($"  #{depth} return={returnAddress:X8} frame={ebp:X8}");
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
