using System.Collections.Concurrent;
using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused;

        string[] IConsoleDebugger.Processors() => ["ARM7TDMI"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("BIOS", 0x00000000u, RAM.BIOS.Length * 1, 0),
            ("EWRAM", 0x02000000u, RAM.SIZE_EWRAM, 0),
            ("IWRAM", 0x03000000u, RAM.SIZE_IWRAM, 0),
            ("Palette", 0x05000000u, RAM.SIZE_Palette, 0),
            ("VRAM", 0x06000000u, RAM.SIZE_VRAM, 0),
            ("OAM", 0x07000000u, RAM.SIZE_OAM, 0),
            ("CPU Registers", 0x00000000u, RAM.CPU_REGISTERS.Length * 1, 0),
            ("Save", 0x0E000000u, bus.cartridge.Save.Length, 0),
        ];

        ulong IConsoleDebugger.ExecutionPC(int processor) =>
            processor != 0 || cpu == null || cpu.runState == null ? ulong.MaxValue
                : Debugger.MemoryWatches.Asking(out uint pc) ? pc : cpu.Position;

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (processor != 0 || cpu == null || cpu.runState == null || bus == null ||
                address > uint.MaxValue || length < 1 || length > 4096) return [];
            byte[] bytes = new byte[length];
            int count = 0;
            for (uint at = (uint)address; count < length; at++)
            {
                if (at >= 0x08000000u && at < 0x0E000000u)
                {
                    uint index = at & 0x1FFFFFFu;
                    if (index >= (uint)bus.cartridge.ROMSize) break;
                    bytes[count++] = bus.cartridge.ROM[(int)index];
                    continue;
                }
                if (at >= 0x10000000u) break;
                ref var entry = ref bus.table[at >> 12];
                if (entry.mem8 == null || entry.ramType == Memory.Bus.Hardware ||
                    entry.ramType == Memory.Bus.SaveRAM || entry.ramType == Memory.Bus.Unmapped) break;
                bytes[count++] = entry.mem8[entry.pBase + (int)(at & 0xFFFu)];
            }
            if (count != bytes.Length) Array.Resize(ref bytes, count);
            return bytes;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (length < 1 || length > 4096) return [];
            byte[] data = new byte[length];
            switch (region)
            {
                case 0:
                    if ((ulong)offset + (uint)length > (ulong)RAM.BIOS.Length * 1) return [];
                    Buffer.BlockCopy(RAM.BIOS, (int)offset, data, 0, length);
                    return data;
                case 1:
                    if ((ulong)offset + (uint)length > (ulong)RAM.SIZE_EWRAM) return [];
                    new ReadOnlySpan<byte>(RAM.EWRAM + (int)offset, length).CopyTo(data);
                    return data;
                case 2:
                    if ((ulong)offset + (uint)length > (ulong)RAM.SIZE_IWRAM) return [];
                    new ReadOnlySpan<byte>(RAM.IWRAM + (int)offset, length).CopyTo(data);
                    return data;
                case 3:
                    if ((ulong)offset + (uint)length > (ulong)RAM.SIZE_Palette) return [];
                    new ReadOnlySpan<byte>(RAM.Palette + (int)offset, length).CopyTo(data);
                    return data;
                case 4:
                    if ((ulong)offset + (uint)length > (ulong)RAM.SIZE_VRAM) return [];
                    new ReadOnlySpan<byte>(RAM.VRAM + (int)offset, length).CopyTo(data);
                    return data;
                case 5:
                    if ((ulong)offset + (uint)length > (ulong)RAM.SIZE_OAM) return [];
                    new ReadOnlySpan<byte>(RAM.OAM + (int)offset, length).CopyTo(data);
                    return data;
                case 6:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CPU_REGISTERS.Length * 1) return [];
                    Buffer.BlockCopy(RAM.CPU_REGISTERS, (int)offset, data, 0, length);
                    return data;
                case 7:
                    if ((ulong)offset + (uint)length > (ulong)bus.cartridge.Save.Length) return [];
                    Buffer.BlockCopy(bus.cartridge.Save, (int)offset, data, 0, length);
                    return data;
                default: return [];
            }
        }

        private readonly ConcurrentQueue<(int Region, uint Offset, byte[] Data)> pendingDebuggerWrites = new();

        private void ApplyDebuggerMemoryWrites()
        {
            while (pendingDebuggerWrites.TryDequeue(out var write))
                WriteDebuggerMemory(write.Region, write.Offset, write.Data);
        }

        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > 4096) return false;
            var regions = ((IConsoleDebugger)this).MemoryRegions();
            if ((uint)region >= (uint)regions.Length ||
                (ulong)offset + (uint)data.Length > (uint)regions[region].Length) return false;
            if (running && !paused)
            {
                pendingDebuggerWrites.Enqueue((region, offset, (byte[])data.Clone()));
                return true;
            }
            return WriteDebuggerMemory(region, offset, data);
        }

        private bool WriteDebuggerMemory(int region, uint offset, byte[] data)
        {
            switch (region)
            {
                case 0:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.BIOS.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.BIOS, (int)offset, data.Length);
                    return true;
                case 1:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.SIZE_EWRAM) return false;
                    data.CopyTo(new Span<byte>(RAM.EWRAM + (int)offset, data.Length));
                    return true;
                case 2:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.SIZE_IWRAM) return false;
                    data.CopyTo(new Span<byte>(RAM.IWRAM + (int)offset, data.Length));
                    return true;
                case 3:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.SIZE_Palette) return false;
                    data.CopyTo(new Span<byte>(RAM.Palette + (int)offset, data.Length));
                    return true;
                case 4:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.SIZE_VRAM) return false;
                    data.CopyTo(new Span<byte>(RAM.VRAM + (int)offset, data.Length));
                    return true;
                case 5:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.SIZE_OAM) return false;
                    data.CopyTo(new Span<byte>(RAM.OAM + (int)offset, data.Length));
                    return true;
                case 6:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CPU_REGISTERS.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.CPU_REGISTERS, (int)offset, data.Length);
                    return true;
                case 7:
                    if ((ulong)offset + (uint)data.Length > (ulong)bus.cartridge.Save.Length) return false;
                    Buffer.BlockCopy(data, 0, bus.cartridge.Save, (int)offset, data.Length);
                    bus.cartridge.Dirty = true;
                    return true;
                default: return false;
            }
        }

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (bus == null || cpu == null) return string.Empty;
            switch (processor)
            {
                case 0:
                {
                    SessionFrame frame = new SessionFrame(cpu);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                default: return string.Empty;
            }
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (!paused || processor != 0 || cpu == null || cpu.runState == null || cpu.GPr == null || cpu.CPSR == null ||
                !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint number)) return false;
            name = name.ToLowerInvariant();
            if (name == "pc" || name == "r15")
            {
                uint alignment = (*cpu.CPSR & CPU.CPU.T) != 0 ? 1u : 3u;
                if ((number & alignment) != 0) return false;
                cpu.Position = number;
                cpu.runState->GlobalIndex = uint.MaxValue;
                cpu.runState->Sequential = false;
                return true;
            }
            if (name == "cpsr")
            {
                if ((number & 31) is not (0x10 or 0x11 or 0x12 or 0x13 or 0x17 or 0x1B or 0x1F)) return false;
                cpu.SetStatus(number);
                cpu.runState->GlobalIndex = uint.MaxValue;
                cpu.runState->Sequential = false;
                return true;
            }
            if (name == "spsr") { if (cpu.SPSR == null) return false; *cpu.SPSR = number; return true; }
            if (name.Length >= 2 && name[0] == 'r' && int.TryParse(name.AsSpan(1), out int index) && (uint)index < 15)
            { cpu.GPr[index].u32 = number; return true; }
            return false;
        }

        (int Processor, int Space, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            List<(int Processor, int Space, uint Address, byte Type, byte Flags)> entries = new();
            lock (Debugger.Debugger.BreakPointLock)
            {
                for (int i = 0; i < Debugger.Debugger.BreakPoints.Length; i++)
                    foreach (var point in Debugger.Debugger.BreakPoints[i])
                        entries.Add((i, (int)(point.Key >> 32), (uint)point.Key, point.Value.Type, point.Value.Flags));
            }
            entries.Sort((a, b) => a.Processor != b.Processor ? a.Processor.CompareTo(b.Processor) : a.Address.CompareTo(b.Address));
            return entries.ToArray();
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, out int width)
        {
            width = 1;
            if ((uint)offset >= (uint)data.Length) return string.Empty;
            if (cpu != null && (*cpu.CPSR & CPU.CPU.T) != 0)
            {
                width = 2;
                if (offset + 2 > data.Length) return "truncated";
                return ARM7TDMI.DisassembleThumb((ushort)(data[offset] | data[offset + 1] << 8));
            }
            width = 4;
            if (offset + 4 > data.Length) return "truncated";
            uint word = (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24);
            return ARM7TDMI.Disassemble(word);
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, uint address, string isa, out int width)
        {
            width = isa == "thumb" ? 2 : 4;
            if (offset < 0 || offset + width > data.Length) return "truncated";
            return width == 2 ? ARM7TDMI.DisassembleThumb(BitConverter.ToUInt16(data, offset)) : ARM7TDMI.Disassemble(BitConverter.ToUInt32(data, offset));
        }
    }
}
