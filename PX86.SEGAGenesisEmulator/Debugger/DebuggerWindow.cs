using System.Globalization;
using System.Text;
using PX86.SEGAGenesisEmulator.Memory;
using M68000Processor = PX86.SEGAGenesisEmulator.M68000.M68000;
using Z80Processor = PX86.SEGAGenesisEmulator.Z80.Z80;

namespace PX86.SEGAGenesisEmulator
{
    // The in-process debugger's view (and the gRPC adapter's backing): the 68000 and the Z80, the
    // memories they run from, registers and breakpoints. Genesis memory holds guest-order bytes.
    public sealed unsafe partial class Program : IConsoleDebugger
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused && !running;

        string[] IConsoleDebugger.Processors() => ["68000", "Z80"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("Cartridge ROM", 0x000000u, hw?.cartridge.ROMSize ?? 0, 0),
            ("Main RAM", 0xFF0000u, RAM.SIZE_MAIN_RAM, 0),
            ("Z80 RAM", 0x0000u, RAM.SIZE_Z80_RAM, 1),
            ("VRAM", 0u, RAM.SIZE_VRAM, 0),
            ("CRAM", 0u, RAM.SIZE_CRAM, 0),
            ("VSRAM", 0u, RAM.SIZE_VSRAM, 0)
        ];

        // Regions 1-5 (the cartridge ROM, region 0, is a managed array).
        internal static byte* DebugRegion(int region, out int size)
        {
            size = region switch { 1 => RAM.SIZE_MAIN_RAM, 2 => RAM.SIZE_Z80_RAM, 3 => RAM.SIZE_VRAM, 4 => RAM.SIZE_CRAM, 5 => RAM.SIZE_VSRAM, _ => 0 };
            return region switch { 1 => RAM.MainRAM, 2 => RAM.Z80_RAM, 3 => RAM.VRAM, 4 => RAM.CRAM, 5 => RAM.VSRAM, _ => null };
        }

        ulong IConsoleDebugger.ExecutionPC(int processor) =>
            Debugger.MemoryWatches.Asking(processor, out uint pc) ? pc :
            processor == 0 && m68000 != null ? m68000.Position & 0xFFFFFF :
            processor == 1 && z80 != null ? z80.Position & 0xFFFF : ulong.MaxValue;

        // Guest bytes by CPU address, where that CPU fetches code: the cartridge (by its current
        // banking) and main RAM for the 68000, its RAM for the Z80.
        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (m68000 == null || length < 1 || length > 4096) return [];
            byte[] data = new byte[length];
            int done = 0;
            for (; done < length; done++)
            {
                uint at = (uint)address + (uint)done;
                if (processor == 0)
                {
                    if (at > 0xFFFFFF) break;
                    int type = m68000.tlb.TypeAt(at);
                    if (type == Memory.TLB.RAM_TYPE_RAM) data[done] = RAM.MainRAM[at & (RAM.SIZE_MAIN_RAM - 1)];
                    else if (type is Memory.TLB.RAM_TYPE_ROM or Memory.TLB.RAM_TYPE_CARTRIDGE) data[done] = hw.cartridge.Read(at);
                    else break;
                }
                else if (processor == 1 && at < 0x4000) data[done] = RAM.Z80_RAM[at & (RAM.SIZE_Z80_RAM - 1)];
                else break;
            }
            if (done != length) Array.Resize(ref data, done);
            return data;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (hw == null || length < 1 || length > 4096) return [];
            if (region == 0)
            {
                if ((ulong)offset + (uint)length > (ulong)hw.cartridge.ROMSize) return [];
                return hw.cartridge.ROM.AsSpan((int)offset, length).ToArray();
            }
            byte* memory = DebugRegion(region, out int size);
            if (memory == null || (ulong)offset + (uint)length > (ulong)size) return [];
            return new ReadOnlySpan<byte>(memory + offset, length).ToArray();
        }

        // RAM and video memory, while stopped (both CPUs interpret: nothing to invalidate).
        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            byte* memory = DebugRegion(region, out int size);
            if (memory == null || (!paused || running) && !EmulationThread.Serving || data == null || data.Length is < 1 or > 4096 ||
                (ulong)offset + (uint)data.Length > (ulong)size)
                return false;
            data.CopyTo(new Span<byte>(memory + offset, data.Length));
            return true;
        }

        internal static readonly string[] Z80Registers = ["af", "bc", "de", "hl", "af'", "bc'", "de'", "hl'", "ix", "iy", "sp", "pc", "ir"];

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            StringBuilder text = new();
            if (processor == 0 && m68000 != null)
            {
                text.AppendLine($"pc={m68000.Position & 0xFFFFFF:X6}");
                text.AppendLine($"sr={*m68000.SR:X4}");
                for (int i = 0; i < 8; i++) text.AppendLine($"d{i}={m68000.GPr[i].u32:X8}");
                for (int i = 0; i < 8; i++) text.AppendLine($"a{i}={m68000.GPr[8 + i].u32:X8}");
                text.AppendLine($"usp={m68000.GPr[M68000Processor.USP].u32:X8}");
                text.AppendLine($"ssp={m68000.GPr[M68000Processor.SSP].u32:X8}");
            }
            else if (processor == 1 && z80 != null)
                for (int i = 0; i < Z80Registers.Length; i++)
                    text.AppendLine($"{Z80Registers[i]}={(i == Z80Processor.PC ? z80.Position & 0xFFFF : z80.GPr[i].u16):X4}");
            return text.ToString();
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (m68000 == null || (!paused || running) && !EmulationThread.Serving || !uint.TryParse(value, NumberStyles.HexNumber, null, out uint number))
                return false;
            name = name.ToLowerInvariant();
            if (processor == 0)
            {
                if (name == "pc")
                {
                    if ((number & 1) != 0) return false;
                    m68000.Position = number & 0xFFFFFF;
                    return true;
                }
                for (int i = 0; i < 8; i++)
                {
                    if (name == $"d{i}") { m68000.GPr[i].u32 = number; return true; }
                    if (name == $"a{i}") { m68000.GPr[8 + i].u32 = number; return true; }
                }
                if (name == "usp") { m68000.GPr[M68000Processor.USP].u32 = number; return true; }
                if (name == "ssp") { m68000.GPr[M68000Processor.SSP].u32 = number; return true; }
                return false; // SR switches the stack and interrupt mask: not edited raw
            }
            if (processor != 1) return false;
            int index = Array.IndexOf(Z80Registers, name);
            if (index < 0 || number > 0xFFFF) return false;
            if (index == Z80Processor.PC) z80.Position = number;
            else z80.GPr[index].u16 = (ushort)number;
            return true;
        }

        (int Processor, int Space, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            List<(int Processor, int Space, uint Address, byte Type, byte Flags)> entries = new();
            lock (Debugger.Debugger.BreakPointLock)
                for (int cpu = 0; cpu < Debugger.Debugger.BreakPoints.Length; cpu++)
                    foreach (var point in Debugger.Debugger.BreakPoints[cpu])
                        entries.Add((cpu, (int)(point.Key >> 32), (uint)point.Key, point.Value.Type, point.Value.Flags));
            return entries.ToArray();
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, out int width)
        {
            width = processor == 0 ? 2 : 1;
            if ((uint)offset >= (uint)data.Length) return string.Empty;
            if (processor == 0)
            {
                if (offset + 2 > data.Length) return "truncated";
                if (global::PX86.M68000.Fetch((ushort)(data[offset] << 8 | data[offset + 1]), out var layout) >= 0)
                    width = Math.Max(2, (int)layout.Width);
                return global::PX86.M68000.Disassemble(data, offset);
            }
            // Z80: ignored DD/FD/ED prefixes, then the page the opcode decodes in.
            int at = offset;
            int page = global::PX86.Z80.PrefixTable[data[at]];
            while ((page == 3 || page == 4) && at < data.Length - 1 && data[at + 1] is 0xDD or 0xFD or 0xED)
                page = global::PX86.Z80.PrefixTable[data[++at]];
            int key = data[at];
            if (page != 0)
            {
                // Cut off by the end of the data: a width beyond it, so the caller reads on.
                width = at - offset + 2;
                if (at + 1 >= data.Length) return "truncated";
                key = data[at + 1];
                if (page >= 3 && key == 0xCB)
                {
                    width = at - offset + 4;
                    if (at + 3 >= data.Length) return "truncated";
                    page += 2;
                    key = data[at + 3];
                }
            }
            if (global::PX86.Z80.Fetch(page, (byte)key, out var entry) >= 0)
                width = at - offset + Math.Max(1, (int)entry.Width);
            return global::PX86.Z80.Disassemble(data, offset);
        }
    }
}
