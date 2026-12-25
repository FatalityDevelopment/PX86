using System.Globalization;
using System.Text;
using PX86.PS1Emulator.Memory;
using GTEAsm = PX86.GTE;

namespace PX86.PS1Emulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused;

        string[] IConsoleDebugger.Processors() => ["R3000A"];

        private static readonly string[] DebugCop0Names =
        [
            "0", "1", "2", "BPC", "4", "BDA", "JUMPDEST", "DCIC",
            "BadVAddr", "BDAM", "10", "BPCM", "Status", "Cause", "EPC", "PRId",
            "16", "17", "18", "19", "20", "21", "22", "23",
            "24", "25", "26", "27", "28", "29", "30", "31"
        ];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("Main RAM", 0x00000000u, (int)RAM.SIZE_RAM, 0),
            ("Scratchpad", 0x1F800000u, (int)RAM.SIZE_SCRATCHPAD, 0),
            ("HW Registers", 0x1F801000u, (int)RAM.SIZE_HW_REGS, 0),
            ("ROM0", 0x1FC00000u, (int)RAM.SIZE_ROM0, 0),
            ("SPU RAM", 0x00000000u, RAM.SIZE_SPU_RAM, 0),
            ("R3000A Registers", 0x00000000u, RAM.CPU_REGISTERS.Length * 4, 0),
            ("GTE Registers", 0x00000000u, RAM.GTE_REGISTERS.Length * 4, 0)
        ];

        ulong IConsoleDebugger.ExecutionPC(int processor) => processor == 0 && initialized ? (uint)cpu.Position : ulong.MaxValue;

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (!initialized || processor != 0 || address > uint.MaxValue || length < 4 || length > 4096 || (address & 3) != 0)
                return [];
            byte[] data = new byte[length & ~3];
            int done = 0;
            for (; done < data.Length; done += 4)
            {
                if (address + (ulong)done > uint.MaxValue)
                    break;
                uint baseAddress = 0, offset = 0;
                uint* backing = null;
                if (cpu.tlb.TranslateAddress((uint)(address + (ulong)done), ref baseAddress, ref offset, ref backing) < 0)
                    break;
                new ReadOnlySpan<byte>((byte*)backing + offset, 4).CopyTo(data.AsSpan(done));
            }
            if (done != data.Length)
                Array.Resize(ref data, done);
            return data;
        }

        // Indexes of IConsoleDebugger.MemoryRegions.
        private static Span<byte> DebuggerRegion(int region) => region switch
        {
            0 => new(RAM.MainRAM, (int)RAM.SIZE_RAM),
            1 => new(RAM.SCRATCHPAD, (int)RAM.SIZE_SCRATCHPAD),
            2 => new(RAM.HW_REGS, (int)RAM.SIZE_HW_REGS),
            3 => new(RAM.ROM0, (int)RAM.SIZE_ROM0),
            4 => new(RAM.SPU_RAM, RAM.SIZE_SPU_RAM),
            5 => System.Runtime.InteropServices.MemoryMarshal.AsBytes(RAM.CPU_REGISTERS.AsSpan()),
            6 => System.Runtime.InteropServices.MemoryMarshal.AsBytes(RAM.GTE_REGISTERS.AsSpan()),
            _ => []
        };

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (!initialized || length < 1 || length > 4096)
                return [];
            Span<byte> backing = DebuggerRegion(region);
            return (ulong)offset + (uint)length > (ulong)backing.Length ? [] : backing.Slice((int)offset, length).ToArray();
        }

        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            if (!initialized || !paused && !EmulationThread.Serving || data.Length == 0 || data.Length > 4096)
                return false;
            Span<byte> backing = region is 0 or 1 or 3 or 4 ? DebuggerRegion(region) : [];
            if ((ulong)offset + (uint)data.Length > (ulong)backing.Length)
                return false;
            data.CopyTo(backing[(int)offset..]);
            if (region == 0)
            {
                for (int i = (int)(offset >> 2); i <= (int)((offset + (uint)data.Length - 1) >> 2); i++)
                    cpu.InvalidateICacheWrite(i);
            }
            if (region == 3)
            {
                for (int i = (int)(offset >> 2); i <= (int)((offset + (uint)data.Length - 1) >> 2); i++)
                    CPU.CPU.CPU_ROM0_Cache[i].cacheValid = false;
            }
            return true;
        }

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (!initialized || processor != 0)
                return string.Empty;
            StringBuilder text = new();
            text.AppendLine($"pc={cpu.Position:X8}");
            for (int i = 0; i < 32; i++)
                text.AppendLine($"{R3000A.GetIOPRegStr(i)}={cpu.GPr[i].u32:X8}");
            text.AppendLine($"hi={cpu.HIloSA[0].u32:X8}");
            text.AppendLine($"lo={cpu.HIloSA[1].u32:X8}");
            for (int i = 0; i < 32; i++)
                text.AppendLine($"cp0.{DebugCop0Names[i]}={cpu.CPr[i]:X8}");
            for (int i = 0; i < 32; i++)
                text.AppendLine($"{GTEAsm.GetRegStr(i)}={gte.ReadData(i):X8}");
            for (int i = 0; i < 32; i++)
                text.AppendLine($"{GTEAsm.GetRegStr(i, true)}={gte.Control[i]:X8}");
            return text.ToString();
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (!initialized || !paused && !EmulationThread.Serving || processor != 0 || !uint.TryParse(value, NumberStyles.HexNumber, null, out uint number))
                return false;
            name = name.ToLowerInvariant();
            switch (name)
            {
                case "pc":
                    uint baseAddress = 0, offset = 0;
                    uint* backing = null;
                    if (cpu.tlb.TranslateAddress(number, ref baseAddress, ref offset, ref backing) < 0)
                        return false;
                    cpu.Position = (int)number;
                    cpu.runState->isBranching = 0;
                    return true;
                case "hi":
                    cpu.HIloSA[0].u32 = number;
                    return true;
                case "lo":
                    cpu.HIloSA[1].u32 = number;
                    return true;
            }
            for (int i = 0; i < 32; i++)
            {
                if (i != 0 && name.Equals(R3000A.GetIOPRegStr(i), StringComparison.OrdinalIgnoreCase))
                {
                    cpu.GPr[i].u32 = number;
                    return true;
                }
                if (name.Equals("cp0." + DebugCop0Names[i], StringComparison.OrdinalIgnoreCase))
                {
                    cpu.CPr[i] = number;
                    return true;
                }
            }
            int data = GTEAsm.GetRegVal(name);
            if (data >= 0)
            {
                gte.WriteData(data, number);
                return true;
            }
            int control = GTEAsm.GetRegVal(name, true);
            if (control >= 0)
            {
                gte.WriteControl(control, number);
                return true;
            }
            return false;
        }

        (int Processor, int Space, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            lock (Debugger.Debugger.BreakPointLock)
                return Debugger.Debugger.BreakPoints[0].OrderBy(point => point.Key)
                    .Select(point => (0, (int)(point.Key >> 32), (uint)point.Key, point.Value.Type, point.Value.Flags)).ToArray();
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, out int width)
        {
            width = 4;
            if (offset < 0 || offset > data.Length - 4)
                return string.Empty;
            uint word;
            fixed (byte* p = data)
                word = *(uint*)(p + offset);
            if (word == 0)
                return "nop";
            if (R3000A.Fetch(word) >= 0)
                return R3000A.Disassemble(word);
            if (GTEAsm.Fetch(word) >= 0)
                return GTEAsm.Disassemble(word);
            return $".word {word:X8}";
        }
    }
}
