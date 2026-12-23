using System.Globalization;
using System.Text;
using PX86.SEGADreamcastEmulator.Memory;
using SH4P = PX86.SEGADreamcastEmulator.SH4.SH4;
using ARM7P = PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused;

        string[] IConsoleDebugger.Processors() => ["SH4", "ARM7 (AICA)"];

        // Region order is the Memory tab order; texture memory is the 64-bit path image.
        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("Main RAM", 0x0C000000u, RAM.SIZE_MAIN_RAM, 0),
            ("BIOS", 0x00000000u, RAM.SIZE_BIOS, 0),
            ("Flash", 0x00200000u, RAM.SIZE_FLASH, 0),
            ("Texture Memory (64-bit path)", 0x04000000u, RAM.SIZE_PVR_VRAM, 0),
            ("Wave Memory", 0x00800000u, RAM.SIZE_AICA_RAM, 0),
            ("SH4 Registers", 0x00000000u, RAM.CPU_REGISTERS_SH4.Length * 4, 0),
            ("Wave Memory (ARM7)", 0x00000000u, RAM.SIZE_AICA_RAM, 1),
            ("ARM7 Registers", 0x00000000u, RAM.CPU_REGISTERS_ARM7.Length * 4, 1)
        ];

        private static Span<byte> DebugRegion(int region) => region switch
        {
            0 => RAM.Bytes(RAM.MAIN_RAM),
            1 => RAM.Bytes(RAM.BIOS),
            2 => RAM.Bytes(RAM.FLASH),
            3 => RAM.Bytes(RAM.PVR_VRAM),
            4 or 6 => RAM.Bytes(RAM.AICA_RAM),
            5 => RAM.Bytes(RAM.CPU_REGISTERS_SH4),
            7 => RAM.Bytes(RAM.CPU_REGISTERS_ARM7),
            _ => []
        };

        ulong IConsoleDebugger.ExecutionPC(int processor) => !initialized ? ulong.MaxValue
            : processor == 0 ? sh4.Position : processor == 1 ? arm7.Position : ulong.MaxValue;

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (!initialized || (uint)processor > 1 || address > uint.MaxValue || length < 2 || length > 4096)
                return [];
            int unit = processor == 0 ? 2 : 4;
            if ((address & (ulong)(unit - 1)) != 0)
                return [];
            byte[] data = new byte[length & ~(unit - 1)];
            int done = 0;
            for (; done < data.Length; done += unit)
            {
                ulong at = address + (ulong)done;
                if (at > uint.MaxValue)
                    break;
                uint value;
                if (processor == 1)
                {
                    if (at >= 0x00800000u) break;
                    value = RAM.AICA_RAM[(at & (RAM.SIZE_AICA_RAM - 1)) >> 2];
                    BitConverter.TryWriteBytes(data.AsSpan(done), value);
                    continue;
                }
                ref TLB.MapEntry entry = ref sh4.tlb.table[(uint)at >> 12];
                if (entry.region == 0)
                    break;
                value = entry.mem16[((uint)at - entry.vBase) >> 1];
                BitConverter.TryWriteBytes(data.AsSpan(done), (ushort)value);
            }
            if (done != data.Length)
                Array.Resize(ref data, done);
            return data;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            Span<byte> backing = DebugRegion(region);
            if (!initialized || length < 1 || length > 4096 || (ulong)offset + (uint)length > (ulong)backing.Length)
                return [];
            return backing.Slice((int)offset, length).ToArray();
        }

        private readonly System.Collections.Concurrent.ConcurrentQueue<(int Region, uint Offset, byte[] Data)> pendingDebuggerWrites = new();

        // Memory edits made while the machine runs, at a slice boundary.
        private void ApplyDebuggerMemoryWrites()
        {
            while (pendingDebuggerWrites.TryDequeue(out var write))
                WriteDebuggerMemory(write.Region, write.Offset, write.Data);
        }

        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            Span<byte> backing = DebugRegion(region);
            if (!initialized || region is 1 or 5 or 7 || data == null || data.Length == 0 || data.Length > 4096 ||
                (ulong)offset + (uint)data.Length > (ulong)backing.Length)
                return false;
            if (running && !paused)
            {
                pendingDebuggerWrites.Enqueue((region, offset, (byte[])data.Clone()));
                return true;
            }
            return paused && WriteDebuggerMemory(region, offset, data);
        }

        private bool WriteDebuggerMemory(int region, uint offset, byte[] data)
        {
            if (region == 3)
            {
                // Texture memory goes through the PVR so the GPU copy follows.
                for (int i = 0; i < data.Length; i++)
                    hw.pvr.WriteVRAM(0x04000000u + offset + (uint)i, 8, data[i]);
                return true;
            }
            data.CopyTo(DebugRegion(region)[(int)offset..]);
            // Compiled code of the edited bytes goes.
            if (region == 0) sh4.InvalidateCacheRange(TLB.REGION_MAIN_RAM, offset, data.Length);
            else if (region is 4 or 6) arm7.InvalidateCacheRange(offset, (uint)data.Length);
            return true;
        }

        private static readonly (string Name, int Index)[] DebugSH4Registers = BuildSH4RegisterNames();

        private static (string, int)[] BuildSH4RegisterNames()
        {
            List<(string, int)> names = [];
            for (int i = 0; i < 16; i++) names.Add(($"r{i}", SH4P.R0 + i));
            for (int i = 0; i < 8; i++) names.Add(($"r{i}_bank", SH4P.R0_BANK + i));
            names.AddRange([("pr", SH4P.PR), ("gbr", SH4P.GBR), ("vbr", SH4P.VBR), ("mach", SH4P.MACH), ("macl", SH4P.MACL),
                ("sr", SH4P.SR), ("ssr", SH4P.SSR), ("spc", SH4P.SPC), ("sgr", SH4P.SGR), ("dbr", SH4P.DBR),
                ("fpul", SH4P.FPUL), ("fpscr", SH4P.FPSCR)]);
            for (int i = 0; i < 16; i++) names.Add(($"fr{i}", SH4P.FR0 + i));
            for (int i = 0; i < 16; i++) names.Add(($"xf{i}", SH4P.XF0 + i));
            return names.ToArray();
        }

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (!initialized || (uint)processor > 1)
                return string.Empty;
            StringBuilder text = new();
            if (processor == 0)
            {
                text.AppendLine($"pc={sh4.Position:X8}");
                foreach (var (name, index) in DebugSH4Registers)
                    text.AppendLine($"{name}={sh4.GPr[index].u32:X8}");
                return text.ToString();
            }
            text.AppendLine($"pc={arm7.Position:X8}");
            for (int i = 0; i < 15; i++)
                text.AppendLine($"r{i}={arm7.GPr[i].u32:X8}");
            text.AppendLine($"cpsr={*arm7.CPSR:X8}");
            text.AppendLine($"spsr={arm7.SavedStatus:X8}");
            return text.ToString();
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (!initialized || !paused || (uint)processor > 1 || !uint.TryParse(value, NumberStyles.HexNumber, null, out uint number))
                return false;
            name = name.ToLowerInvariant();
            if (processor == 1)
            {
                if (name == "pc")
                {
                    if ((number & 3) != 0 || number >= 0x00800000u) return false;
                    arm7.runState->GlobalIndex = (int)(number >> 2);
                    arm7.GPr[ARM7P.PC].u32 = number;
                    return true;
                }
                if (name == "cpsr") { arm7.SetStatus(number); return true; }
                if (name == "spsr") return arm7.SetSavedStatus(number);
                for (int i = 0; i < 15; i++)
                    if (name == $"r{i}") { arm7.GPr[i].u32 = number; return true; }
                return false;
            }
            switch (name)
            {
                case "pc":
                    if ((number & 1) != 0) return false;
                    sh4.Position = number;
                    sh4.runState->isBranching = SH4P.BranchNone;
                    sh4.runState->InDelay = 0;
                    return true;
                case "sr":
                    sh4.SetSR(number & SH4P.SR_MASK);
                    return true;
                case "fpscr":
                    sh4.SetFPSCR(number & SH4P.FPSCR_MASK);
                    return true;
            }
            foreach (var (registerName, index) in DebugSH4Registers)
            {
                if (registerName != name) continue;
                sh4.GPr[index].u32 = number;
                return true;
            }
            return false;
        }

        (int Processor, int Space, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            lock (Debugger.Debugger.BreakPointLock)
                return Debugger.Debugger.BreakPoints[0].Select(point => (0, (int)(point.Key >> 32), (uint)point.Key, point.Value.Type, point.Value.Flags))
                    .Concat(Debugger.Debugger.BreakPoints[1].Select(point => (1, (int)(point.Key >> 32), (uint)point.Key, point.Value.Type, point.Value.Flags)))
                    .OrderBy(point => point.Item1).ThenBy(point => point.Item3).ToArray();
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, out int width)
        {
            width = processor == 0 ? 2 : 4;
            if (offset < 0 || offset > data.Length - width)
                return string.Empty;
            if (processor == 0)
                return PX86.SH4.Disassemble(BitConverter.ToUInt16(data, offset));
            uint word = BitConverter.ToUInt32(data, offset);
            return PX86.ARMv3.FetchARM(word) >= 0 ? PX86.ARMv3.Disassemble(word) : $".word {word:X8}";
        }
    }
}
