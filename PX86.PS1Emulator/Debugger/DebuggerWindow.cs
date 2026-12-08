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

        string[] IConsoleDebugger.Processors() => ["R3000A", "GTE"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("Main RAM", 0x00000000u, RAM.MainRAM.Length * 4, 0),
            ("Scratchpad", 0x1F800000u, RAM.SCRATCHPAD.Length * 4, 0),
            ("HW Registers", 0x1F801000u, RAM.HW_REGS.Length * 4, 0),
            ("ROM0", 0x1FC00000u, RAM.ROM0.Length * 4, 0),
            ("SPU RAM", 0x00000000u, RAM.SPU_RAM.Length * 2, 0),
            ("R3000A Registers", 0x00000000u, RAM.CPU_REGISTERS.Length * 4, 0),
            ("GTE Registers", 0x00000000u, RAM.GTE_REGISTERS.Length * 4, 1),
            ("Instruction Cache", 0x00000000u, RAM.ICACHE_DATA.Length * 4, 0),
            ("Cache Tags", 0x00000000u, RAM.ICACHE_TAG.Length * 4, 0),
            ("Cache Control", 0xFFFE0130u, RAM.CACHE_CONTROL.Length * 4, 0)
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
                uint[] backing = null!;
                if (cpu.tlb.TranslateAddress((uint)(address + (ulong)done), ref baseAddress, ref offset, ref backing) < 0)
                    break;
                Buffer.BlockCopy(backing, (int)offset, data, done, 4);
            }
            if (done != data.Length)
                Array.Resize(ref data, done);
            return data;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (!initialized || length < 1 || length > 4096)
                return [];
            Array? backing = region switch
            {
                0 => RAM.MainRAM,
                1 => RAM.SCRATCHPAD,
                2 => RAM.HW_REGS,
                3 => RAM.ROM0,
                4 => RAM.SPU_RAM,
                5 => RAM.CPU_REGISTERS,
                6 => RAM.GTE_REGISTERS,
                7 => RAM.ICACHE_DATA,
                8 => RAM.ICACHE_TAG,
                9 => RAM.CACHE_CONTROL,
                _ => null
            };
            if (backing == null || (ulong)offset + (uint)length > (ulong)Buffer.ByteLength(backing))
                return [];
            byte[] data = new byte[length];
            Buffer.BlockCopy(backing, (int)offset, data, 0, length);
            return data;
        }

        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            if (!initialized || !paused || data.Length == 0 || data.Length > 4096)
                return false;
            Array? backing = region switch
            {
                0 => RAM.MainRAM,
                1 => RAM.SCRATCHPAD,
                3 => RAM.ROM0,
                4 => RAM.SPU_RAM,
                7 => RAM.ICACHE_DATA,
                8 => RAM.ICACHE_TAG,
                _ => null
            };
            if (backing == null || (ulong)offset + (uint)data.Length > (ulong)Buffer.ByteLength(backing))
                return false;
            Buffer.BlockCopy(data, 0, backing, (int)offset, data.Length);
            if (region == 0)
            {
                for (int i = (int)(offset >> 2); i <= (int)((offset + (uint)data.Length - 1) >> 2); i++)
                    cpu.InvalidateICacheWrite(i);
            }
            if (region == 3)
            {
                for (int i = (int)(offset >> 2); i <= (int)((offset + (uint)data.Length - 1) >> 2); i++)
                    cpu.CPU_ROM0_Cache[i].cacheValid = false;
            }
            return true;
        }

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (!initialized)
                return string.Empty;
            StringBuilder text = new();
            switch (processor)
            {
                case 0:
                    text.AppendLine($"pc={cpu.Position:X8}");
                    text.AppendLine($"hi={cpu.HIloSA[0].u32:X8}");
                    text.AppendLine($"lo={cpu.HIloSA[1].u32:X8}");
                    for (int i = 0; i < 32; i++)
                        text.AppendLine($"{R3000A.GetIOPRegStr(i)}={cpu.GPr[i].u32:X8}");
                    for (int i = 0; i < 32; i++)
                        text.AppendLine($"cp0.{R3000A.GetCOP0RegStr(i)}={cpu.CPr[i]:X8}");
                    break;
                case 1:
                    for (int i = 0; i < 32; i++)
                        text.AppendLine($"{GTEAsm.GetRegStr(i)}={gte.ReadData(i):X8}");
                    for (int i = 0; i < 32; i++)
                        text.AppendLine($"{GTEAsm.GetRegStr(i, true)}={gte.Control[i]:X8}");
                    break;
            }
            return text.ToString();
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (!initialized || !paused || !uint.TryParse(value, NumberStyles.HexNumber, null, out uint number))
                return false;
            name = name.ToLowerInvariant();
            switch (processor)
            {
                case 0:
                    switch (name)
                    {
                        case "pc":
                            uint baseAddress = 0, offset = 0;
                            uint[] backing = null!;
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
                        if (name.Equals("cp0." + R3000A.GetCOP0RegStr(i), StringComparison.OrdinalIgnoreCase))
                        {
                            cpu.CPr[i] = number;
                            return true;
                        }
                    }
                    break;
                case 1:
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
                    break;
            }
            return false;
        }

        (int Processor, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            lock (Debugger.Debugger.BreakPointLock)
                return Debugger.Debugger.BreakPoints[0].OrderBy(point => point.Key)
                    .Select(point => (0, point.Key, point.Value.Type, point.Value.Flags)).ToArray();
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
