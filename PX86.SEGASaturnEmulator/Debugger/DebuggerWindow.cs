using System.Globalization;
using System.Text;
using PX86.SEGASaturnEmulator.Memory;
using SH2Processor = PX86.SEGASaturnEmulator.SH2.SH2;
using M68000Processor = PX86.SEGASaturnEmulator.M68000.M68000;

namespace PX86.SEGASaturnEmulator
{
    // The in-process debugger's view (and the gRPC adapter's backing): both SH-2s, the sound
    // 68000, the memories they run from, registers and breakpoints. Saturn memory holds
    // guest-order bytes.
    public sealed unsafe partial class Program : IConsoleDebugger
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused && !running;

        string[] IConsoleDebugger.Processors() => ["Master SH-2", "Slave SH-2", "Sound 68000"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("BIOS", 0x00000000u, RAM.SIZE_BIOS, 0),
            ("Low Work RAM", 0x00200000u, RAM.SIZE_LOW_RAM, 0),
            ("High Work RAM", 0x06000000u, RAM.SIZE_HIGH_RAM, 0),
            ("Sound RAM", 0x00000000u, RAM.SIZE_SCSP_RAM, 2),
            ("VDP1 VRAM", 0x05C00000u, RAM.SIZE_VDP1_VRAM, 0),
            ("VDP2 VRAM", 0x05E00000u, RAM.SIZE_VDP2_VRAM, 0),
            ("VDP2 CRAM", 0x05F00000u, RAM.SIZE_VDP2_CRAM, 0)
        ];

        internal static byte* DebugRegion(int region, out int size)
        {
            size = region switch
            {
                0 => RAM.SIZE_BIOS, 1 => RAM.SIZE_LOW_RAM, 2 => RAM.SIZE_HIGH_RAM, 3 => RAM.SIZE_SCSP_RAM,
                4 => RAM.SIZE_VDP1_VRAM, 5 => RAM.SIZE_VDP2_VRAM, 6 => RAM.SIZE_VDP2_CRAM, _ => 0
            };
            return region switch
            {
                0 => RAM.BIOS, 1 => RAM.LOW_RAM, 2 => RAM.HIGH_RAM, 3 => RAM.SCSP_RAM,
                4 => RAM.VDP1_VRAM, 5 => RAM.VDP2_VRAM, 6 => RAM.VDP2_CRAM, _ => null
            };
        }

        ulong IConsoleDebugger.ExecutionPC(int processor) => sh2Master == null ? ulong.MaxValue : processor switch
        {
            0 => sh2Master.Position, 1 => sh2Slave.Position, 2 => m68000.Position & 0xFFFFFF, _ => ulong.MaxValue
        };

        // The byte an SH-2 address executes from (its decode regions: BIOS, work RAM, sound RAM,
        // VDP1 VRAM, its data array); null elsewhere.
        internal static byte* SH2Code(SH2Processor cpu, uint address)
        {
            ref Memory.TLB.MapEntry entry = ref cpu.tlb.table[address >> 16];
            int size = entry.region switch
            {
                1 => RAM.SIZE_BIOS, 2 => RAM.SIZE_LOW_RAM, 3 => RAM.SIZE_HIGH_RAM, 4 => RAM.SIZE_SCSP_RAM, 5 => RAM.SIZE_SH2_DATA_RAM, 6 => RAM.SIZE_VDP1_VRAM, _ => 0
            };
            uint offset = entry.region >= 5 ? address & (uint)(size - 1) : address - entry.vBase;
            return size == 0 || offset >= (uint)size ? null : entry.mem8 + offset;
        }

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (sh2Master == null || length < 1 || length > 4096 || address > uint.MaxValue) return [];
            byte[] data = new byte[length];
            int done = 0;
            for (; done < length; done++)
            {
                uint at = (uint)address + (uint)done;
                if (processor is 0 or 1)
                {
                    byte* code = SH2Code(processor == 0 ? sh2Master : sh2Slave, at);
                    if (code == null) break;
                    data[done] = *code;
                }
                else if (processor == 2 && (at & 0xFFFFFF) < 0x100000) data[done] = RAM.SCSP_RAM[at & (RAM.SIZE_SCSP_RAM - 1)];
                else break;
            }
            if (done != length) Array.Resize(ref data, done);
            return data;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            byte* memory = DebugRegion(region, out int size);
            if (memory == null || length < 1 || length > 4096 || (ulong)offset + (uint)length > (ulong)size) return [];
            return new ReadOnlySpan<byte>(memory + offset, length).ToArray();
        }

        // RAM and video memory, while stopped (all three CPUs interpret and re-check the words
        // they decoded: nothing to invalidate). The BIOS is ROM.
        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            byte* memory = DebugRegion(region, out int size);
            if (memory == null || region == 0 || (!paused || running) && !EmulationThread.Serving || data == null || data.Length is < 1 or > 4096 ||
                (ulong)offset + (uint)data.Length > (ulong)size)
                return false;
            data.CopyTo(new Span<byte>(memory + offset, data.Length));
            return true;
        }

        internal static readonly string[] SH2Registers =
            ["r0", "r1", "r2", "r3", "r4", "r5", "r6", "r7", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15",
             "pc", "pr", "gbr", "vbr", "mach", "macl", "sr"];

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            StringBuilder text = new();
            if (sh2Master == null) return string.Empty;
            if (processor is 0 or 1)
            {
                SH2Processor cpu = processor == 0 ? sh2Master : sh2Slave;
                for (int i = 0; i < SH2Registers.Length; i++)
                    text.AppendLine($"{SH2Registers[i]}={(i == SH2Processor.PC ? cpu.Position : cpu.GPr[i].u32):X8}");
            }
            else if (processor == 2)
            {
                text.AppendLine($"pc={m68000.Position & 0xFFFFFF:X6}");
                text.AppendLine($"sr={*m68000.SR:X4}");
                for (int i = 0; i < 8; i++) text.AppendLine($"d{i}={m68000.GPr[i].u32:X8}");
                for (int i = 0; i < 8; i++) text.AppendLine($"a{i}={m68000.GPr[8 + i].u32:X8}");
                text.AppendLine($"usp={m68000.GPr[M68000Processor.USP].u32:X8}");
                text.AppendLine($"ssp={m68000.GPr[M68000Processor.SSP].u32:X8}");
            }
            return text.ToString();
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (sh2Master == null || (!paused || running) && !EmulationThread.Serving || !uint.TryParse(value, NumberStyles.HexNumber, null, out uint number))
                return false;
            name = name.ToLowerInvariant();
            if (processor is 0 or 1)
            {
                SH2Processor cpu = processor == 0 ? sh2Master : sh2Slave;
                int index = Array.IndexOf(SH2Registers, name);
                if (index < 0) return false;
                if (index == SH2Processor.PC)
                {
                    if ((number & 1) != 0) return false;
                    cpu.Position = number;
                }
                else cpu.GPr[index].u32 = number;
                return true;
            }
            if (processor != 2) return false;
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
            width = 2;
            if (offset + 2 > data.Length) { width = 1; return string.Empty; }
            if (processor == 2)
            {
                if (global::PX86.M68000.Fetch((ushort)(data[offset] << 8 | data[offset + 1]), out var layout) >= 0)
                    width = Math.Max(2, (int)layout.Width);
                return global::PX86.M68000.Disassemble(data, offset);
            }
            return global::PX86.SH2.Disassemble((ushort)(data[offset] << 8 | data[offset + 1]));
        }
    }
}
