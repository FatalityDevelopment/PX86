using System.Globalization;
using System.Text;
using PX86.XBOXEmulator.Memory;
using DSPProcessor = PX86.XBOXEmulator.DSP.DSP;

namespace PX86.XBOXEmulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused && !running;
        string[] IConsoleDebugger.Processors() => ["IA-32", "GP DSP", "EP DSP"];

        // DSP backing uses 32-bit slots containing 24-bit words. The shared
        // debugger uses byte offsets; DSP execution addresses are word PC * 4.
        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("Main RAM", 0u, RAM.SIZE_RAM, 0),
            ("BIOS / MCPX", RAM.FLASH_BASE, RAM.FLASH_SIZE, 0),
            ("GP P RAM", 0u, 4096 * 4, 1),
            ("GP X RAM", 0u, 4096 * 4, 1),
            ("GP Y RAM", 0u, 2048 * 4, 1),
            ("EP P RAM", 0u, 4096 * 4, 2),
            ("EP X RAM", 0u, 3072 * 4, 2),
            ("EP Y RAM", 0u, 256 * 4, 2),
            ("NV2A PRAMIN", 0xFD700000u, 0x100000, 0)
        ];

        ulong IConsoleDebugger.ExecutionPC(int processor) => !initialized ? ulong.MaxValue : processor switch
        {
            0 => cpu.PC,
            1 => (ulong)hw.apu.gp.GlobalIndex * 4,
            2 => (ulong)hw.apu.ep.GlobalIndex * 4,
            _ => ulong.MaxValue
        };

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (!initialized || address > uint.MaxValue || length < 1 || length > 4096) return [];
            if (processor is 1 or 2)
            {
                if ((address & 3) != 0) return [];
                return (processor == 1 ? hw.apu.gp : hw.apu.ep).ReadDebugMemory(2, (uint)address, length, truncate: true);
            }
            if (processor != 0) return [];
            byte[] data = new byte[length];
            int n = 0;
            for (; n < length && address + (uint)n <= uint.MaxValue; n++)
                if (cpu.memory.ReadDebug((uint)(address + (uint)n), out data[n]) < 0) break;
            if (n != length) Array.Resize(ref data, n);
            return data;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (!initialized || length < 1 || length > 4096) return [];
            if (region == 0 && (ulong)offset + (uint)length <= RAM.SIZE_RAM)
                return cpu.memory.ram.MainRAM.Slice((int)offset, length).ToArray();
            if (region == 1 && cpu.memory.ram.ROMReady && (ulong)offset + (uint)length <= RAM.FLASH_SIZE)
                return RAM.Flash.Slice((int)offset, length).ToArray();
            if (region == 8) return hw.gpu.ReadDebugPRAMIN(offset, length);
            if (region is < 2 or > 7) return [];
            DSPProcessor dsp = region < 5 ? hw.apu.gp : hw.apu.ep;
            int space = (region - 2) % 3;
            return dsp.ReadDebugMemory(space == 0 ? 2 : space - 1, offset, length);
        }

        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            if (!initialized || (!paused || running) && !EmulationThread.Serving || data.Length is < 1 or > 4096) return false;
            if (region == 0 && (ulong)offset + (uint)data.Length <= RAM.SIZE_RAM)
            {
                // Same physical backing and instruction ownership as CPU/DMA writes.
                // The debugger may also edit page tables: discard cached translations.
                if (cpu.runState->BusPending != 0 || cpu.runState->PortPending != 0) return false;
                data.AsSpan().CopyTo(cpu.memory.ram.MainRAM.Slice((int)offset, data.Length));
                cpu.memory.ram.NotifyDMAWrite(offset, data.Length);
                cpu.memory.InvalidateTranslations();
                cpu.runState->MappingValid = 0;
                return true;
            }
            if (region is < 2 or > 7) return false; // physical firmware is read-only
            DSPProcessor dsp = region < 5 ? hw.apu.gp : hw.apu.ep;
            int space = (region - 2) % 3;
            return dsp.WriteDebugMemory(space == 0 ? 2 : space - 1, offset, data);
        }

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (!initialized) return string.Empty;
            if (processor is 1 or 2) return (processor == 1 ? hw.apu.gp : hw.apu.ep).ReadDebugRegisters();
            if (processor != 0) return string.Empty;
            StringBuilder text = new();
            text.AppendLine($"pc={cpu.PC:X8}");
            text.AppendLine($"eip={cpu.EIP:X8}");
            for (int i = 0; i < 8; i++) text.AppendLine($"{x86ia32.GetRegStr(i)}={cpu.GPr[i]:X8}");
            text.AppendLine($"eflags={cpu.EFLAGS:X8}");
            text.AppendLine($"cr0={cpu.CR0:X8}");
            text.AppendLine($"cr2={cpu.runState->CR2:X8}");
            text.AppendLine($"cr3={cpu.CR3:X8}");
            text.AppendLine($"cr4={cpu.CR4:X8}");
            string[] segments = ["es", "cs", "ss", "ds", "fs", "gs", "ldtr", "tr"];
            for (int i = 0; i < segments.Length; i++)
            {
                text.AppendLine($"{segments[i]}={cpu.runState->Segment[i * 4]:X4}");
                text.AppendLine($"{segments[i]}.base={cpu.runState->Segment[i * 4 + 1]:X8}");
                text.AppendLine($"{segments[i]}.limit={cpu.runState->Segment[i * 4 + 2]:X8}");
                text.AppendLine($"{segments[i]}.attr={cpu.runState->Segment[i * 4 + 3]:X8}");
            }
            text.AppendLine($"gdtr.base={cpu.runState->GDTRBase:X8}");
            text.AppendLine($"gdtr.limit={cpu.runState->GDTRLimit:X8}");
            text.AppendLine($"idtr.base={cpu.runState->IDTRBase:X8}");
            text.AppendLine($"idtr.limit={cpu.runState->IDTRLimit:X8}");
            for (int i = 0; i < 8; i++) text.AppendLine($"dr{i}={cpu.runState->DR[i]:X8}");
            // FXSAVE is already the native execution engine's saved guest image.
            byte* fp = (byte*)cpu.runState->GuestFP;
            text.AppendLine($"fcw={*(ushort*)fp:X4}");
            text.AppendLine($"fsw={*(ushort*)(fp + 2):X4}");
            text.AppendLine($"ftw={fp[4]:X2}");
            text.AppendLine($"mxcsr={*(uint*)(fp + 24):X8}");
            for (int i = 0; i < 8; i++)
            {
                byte* st = fp + 32 + i * 16;
                byte* xmm = fp + 160 + i * 16;
                text.AppendLine($"st{i}={*(ushort*)(st + 8):X4}{*(ulong*)st:X16}");
                text.AppendLine($"xmm{i}={*(ulong*)(xmm + 8):X16}{*(ulong*)xmm:X16}");
            }
            return text.ToString();
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (!initialized || (!paused || running) && !EmulationThread.Serving || !uint.TryParse(value, NumberStyles.HexNumber, null, out uint number)) return false;
            if (processor is 1 or 2) return (processor == 1 ? hw.apu.gp : hw.apu.ep).WriteDebugRegister(name, number);
            if (processor != 0 || cpu.runState->BusPending != 0 || cpu.runState->PortPending != 0) return false;
            int index = x86ia32.GetRegVal(name);
            if (index >= 0) { cpu.GPr[index] = number; return true; }
            switch (name.ToLowerInvariant())
            {
                case "pc":
                case "eip":
                    uint linear = name.Equals("eip", StringComparison.OrdinalIgnoreCase) ? unchecked(cpu.CSBase + number) : number;
                    if (unchecked(linear - cpu.CSBase) > cpu.CSLimit || cpu.memory.ReadDebug(linear, out _) < 0) return false;
                    cpu.PC = linear;
                    return true;
                case "eflags": cpu.EFLAGS = number; return true;
                default: return false; // descriptor/control/FP state cannot be raw-edited safely
            }
        }

        (int Processor, int Space, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            if (!initialized) return [];
            List<(int Processor, int Space, uint Address, byte Type, byte Flags)> entries = new(cpu.Breakpoints());
            lock (Debugger.Debugger.BreakPointLock)
                for (int dsp = 1; dsp <= 2; dsp++)
                    foreach (var point in Debugger.Debugger.BreakPoints[dsp])
                        entries.Add((dsp, (int)(point.Key >> 32), (uint)point.Key, point.Value.Type, point.Value.Flags));
            return entries.ToArray();
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, out int width) =>
            DisassembleDebug(processor, data, offset, (uint)Math.Max(0, offset), out width);
        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, uint address, out int width) =>
            DisassembleDebug(processor, data, offset, address, out width);

        private string DisassembleDebug(int processor, byte[] data, int offset, uint address, out int width)
        {
            width = 1;
            if (!initialized || offset < 0 || offset >= data.Length) return string.Empty;
            if (processor == 0)
            {
                fixed (byte* bytes = data)
                    return x86ia32.Disassemble(bytes + offset, Math.Min(15, data.Length - offset), address,
                        cpu.Code32, cpu.Code32, out width);
            }
            if (processor is not (1 or 2) || (address & 3) != 0 || data.Length - offset < 4) return string.Empty;
            fixed (byte* bytes = data)
            {
                uint word = *(uint*)(bytes + offset) & 0xFFFFFF;
                uint extension = data.Length - offset >= 8 ? *(uint*)(bytes + offset + 4) & 0xFFFFFF : 0;
                DSP56300.ICacheEntry entry = default;
                width = 4;
                if (DSP56300.Decode(word, extension, ref entry) < 0) return $"DC ${word:X6}";
                if (entry.Width == 2)
                {
                    width = 8;
                    if (data.Length - offset < 8) return "TRUNCATED";
                }
                return DSP56300.Disassemble(word, extension);
            }
        }
    }
}
