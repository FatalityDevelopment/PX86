using System.Collections.Concurrent;
using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused;

        string[] IConsoleDebugger.Processors() => ["SM83"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("WRAM", 0xC000u, Memory.RAM.SIZE_WRAM, 0),
            ("VRAM", 0x8000u, Memory.RAM.SIZE_VRAM, 0),
            ("OAM", 0xFE00u, Memory.RAM.SIZE_OAM, 0),
            ("HRAM", 0xFF80u, Memory.RAM.SIZE_HRAM, 0),
            ("Palette", 0x0000u, Memory.RAM.SIZE_Palette, 0),
            ("BIOS", 0x0000u, bus.ram.BIOS.Length * 1, 0),
            ("CPU Registers", 0x00000000u, bus.ram.CPU_REGISTERS.Length * 1, 0),
            ("Save RAM", 0xA000u, bus.cartridge.SaveSize, 0),
        ];

        ulong IConsoleDebugger.ExecutionPC(int processor) =>
            processor != 0 || cpu == null || cpu.runState == null ? ulong.MaxValue
                : Debugger.MemoryWatches.Asking(out uint pc) ? pc : cpu.Position;

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (processor != 0 || cpu == null || cpu.runState == null || bus == null ||
                address > ushort.MaxValue || length < 1 || length > 4096) return [];
            byte[] bytes = new byte[length];
            for (int i = 0; i < length; i++) bytes[i] = bus.Read((ushort)(address + (uint)i), true);
            return bytes;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (length < 1 || length > 4096) return [];
            byte[] data = new byte[length];
            switch (region)
            {
                case 0:
                    if ((ulong)offset + (uint)length > (ulong)Memory.RAM.SIZE_WRAM) return [];
                    new ReadOnlySpan<byte>(bus.ram.WRAM + (int)offset, length).CopyTo(data);
                    return data;
                case 1:
                    if ((ulong)offset + (uint)length > (ulong)Memory.RAM.SIZE_VRAM) return [];
                    new ReadOnlySpan<byte>(bus.ram.VRAM + (int)offset, length).CopyTo(data);
                    return data;
                case 2:
                    if ((ulong)offset + (uint)length > (ulong)Memory.RAM.SIZE_OAM) return [];
                    new ReadOnlySpan<byte>(bus.ram.OAM + (int)offset, length).CopyTo(data);
                    return data;
                case 3:
                    if ((ulong)offset + (uint)length > (ulong)Memory.RAM.SIZE_HRAM) return [];
                    new ReadOnlySpan<byte>(bus.ram.HRAM + (int)offset, length).CopyTo(data);
                    return data;
                case 4:
                    if ((ulong)offset + (uint)length > (ulong)Memory.RAM.SIZE_Palette) return [];
                    new ReadOnlySpan<byte>(bus.ram.Palette + (int)offset, length).CopyTo(data);
                    return data;
                case 5:
                    if ((ulong)offset + (uint)length > (ulong)bus.ram.BIOS.Length * 1) return [];
                    Buffer.BlockCopy(bus.ram.BIOS, (int)offset, data, 0, length);
                    return data;
                case 6:
                    if ((ulong)offset + (uint)length > (ulong)bus.ram.CPU_REGISTERS.Length * 1) return [];
                    Buffer.BlockCopy(bus.ram.CPU_REGISTERS, (int)offset, data, 0, length);
                    return data;
                case 7:
                    if ((ulong)offset + (uint)length > (ulong)bus.cartridge.SaveSize) return [];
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
                    if ((ulong)offset + (uint)data.Length > (ulong)Memory.RAM.SIZE_WRAM) return false;
                    data.CopyTo(new Span<byte>(bus.ram.WRAM + (int)offset, data.Length));
                    return true;
                case 1:
                    if ((ulong)offset + (uint)data.Length > (ulong)Memory.RAM.SIZE_VRAM) return false;
                    data.CopyTo(new Span<byte>(bus.ram.VRAM + (int)offset, data.Length));
                    return true;
                case 2:
                    if ((ulong)offset + (uint)data.Length > (ulong)Memory.RAM.SIZE_OAM) return false;
                    data.CopyTo(new Span<byte>(bus.ram.OAM + (int)offset, data.Length));
                    return true;
                case 3:
                    if ((ulong)offset + (uint)data.Length > (ulong)Memory.RAM.SIZE_HRAM) return false;
                    data.CopyTo(new Span<byte>(bus.ram.HRAM + (int)offset, data.Length));
                    return true;
                case 4:
                    if ((ulong)offset + (uint)data.Length > (ulong)Memory.RAM.SIZE_Palette) return false;
                    data.CopyTo(new Span<byte>(bus.ram.Palette + (int)offset, data.Length));
                    return true;
                case 5:
                    if ((ulong)offset + (uint)data.Length > (ulong)bus.ram.BIOS.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, bus.ram.BIOS, (int)offset, data.Length);
                    return true;
                case 6:
                    if ((ulong)offset + (uint)data.Length > (ulong)bus.ram.CPU_REGISTERS.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, bus.ram.CPU_REGISTERS, (int)offset, data.Length);
                    return true;
                case 7:
                    if ((ulong)offset + (uint)data.Length > (ulong)bus.cartridge.SaveSize) return false;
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
            if (!paused || processor != 0 || cpu == null || cpu.runState == null || cpu.GPr == null ||
                !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint number)) return false;
            name = name.ToLowerInvariant();
            if (name == "pc")
            {
                if (number > ushort.MaxValue) return false;
                cpu.Position = (ushort)number;
                cpu.runState->GlobalIndex = cpu.Position;
                cpu.HaltBug = false;
                return true;
            }
            if (name == "sp") { if (number > ushort.MaxValue) return false; cpu.SP = (ushort)number; return true; }
            if (number > byte.MaxValue) return false;
            int index = name switch
            {
                "a" => CPU.CPU.A, "f" => CPU.CPU.F, "b" => CPU.CPU.B, "c" => CPU.CPU.C,
                "d" => CPU.CPU.D, "e" => CPU.CPU.E, "h" => CPU.CPU.H, "l" => CPU.CPU.L, _ => -1
            };
            if (index < 0) return false;
            cpu.GPr[index] = index == CPU.CPU.F ? (byte)(number & 0xF0) : (byte)number;
            return true;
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
            byte next = offset + 1 < data.Length ? data[offset + 1] : (byte)0;
            if (SM83.Fetch(data[offset], next, out SM83.DecodeEntry layout) < 0) return "illegal";
            width = Math.Max(1, (int)layout.Width);
            return SM83.Disassemble(data, offset);
        }
    }
}
