using System.Collections.Concurrent;
using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.NESEmulator.Memory;

namespace PX86.NESEmulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused;

        string[] IConsoleDebugger.Processors() => ["NES CPU"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("WRAM", 0x0000u, Memory.RAM.SIZE_WRAM, 0),
            ("VRAM", 0x2000u, Memory.RAM.SIZE_VRAM, 0),
            ("OAM", 0x0000u, Memory.RAM.SIZE_OAM, 0),
            ("Palette", 0x3F00u, Memory.RAM.SIZE_Palette, 0),
            ("PRG RAM", 0x6000u, bus.cartridge.SaveRAM.Length * 1, 0),
            ("CHR RAM", 0x0000u, bus.cartridge.CHR.Length * 1, 0),
        ];

        ulong IConsoleDebugger.ExecutionPC(int processor) =>
            processor != 0 || cpu == null || cpu.runState == null ? ulong.MaxValue
                : Debugger.MemoryWatches.Asking(out uint pc) ? pc : cpu.PC;

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (processor != 0 || cpu == null || cpu.runState == null || bus == null ||
                address > ushort.MaxValue || length < 1 || length > 4096) return [];
            byte[] bytes = new byte[length];
            for (int i = 0; i < length; i++)
            {
                int at = (ushort)(address + (uint)i);
                if (at < 0x2000) bytes[i] = bus.ram.WRAM[at & 0x7FF];
                else if (at >= 0x4020) bytes[i] = bus.cartridge.ReadCPU(at);
                else return [];
            }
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
                    if ((ulong)offset + (uint)length > (ulong)Memory.RAM.SIZE_Palette) return [];
                    new ReadOnlySpan<byte>(bus.ram.Palette + (int)offset, length).CopyTo(data);
                    return data;
                case 4:
                    if ((ulong)offset + (uint)length > (ulong)bus.cartridge.SaveRAM.Length * 1) return [];
                    Buffer.BlockCopy(bus.cartridge.SaveRAM, (int)offset, data, 0, length);
                    return data;
                case 5:
                    if ((ulong)offset + (uint)length > (ulong)bus.cartridge.CHR.Length * 1) return [];
                    Buffer.BlockCopy(bus.cartridge.CHR, (int)offset, data, 0, length);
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
                    if ((ulong)offset + (uint)data.Length > (ulong)Memory.RAM.SIZE_Palette) return false;
                    data.CopyTo(new Span<byte>(bus.ram.Palette + (int)offset, data.Length));
                    return true;
                case 4:
                    if ((ulong)offset + (uint)data.Length > (ulong)bus.cartridge.SaveRAM.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, bus.cartridge.SaveRAM, (int)offset, data.Length);
                    return true;
                case 5:
                    if ((ulong)offset + (uint)data.Length > (ulong)bus.cartridge.CHR.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, bus.cartridge.CHR, (int)offset, data.Length);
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
            if (!paused || processor != 0 || cpu == null || cpu.runState == null ||
                !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint number)) return false;
            name = name.ToLowerInvariant();
            if (name == "pc")
            {
                if (number > ushort.MaxValue) return false;
                cpu.PC = (ushort)number;
                cpu.runState->GlobalIndex = number;
                return true;
            }
            if (number > byte.MaxValue) return false;
            switch (name)
            {
                case "a": cpu.A = (byte)number; return true;
                case "x": cpu.X = (byte)number; return true;
                case "y": cpu.Y = (byte)number; return true;
                case "sp": cpu.SP = (byte)number; return true;
                case "p": cpu.P = (byte)number; return true;
                default: return false;
            }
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
            int index = M6502.Fetch(data[offset]);
            if (index < 0) return "illegal";
            M6502.ICacheEntry entry = default;
            if (M6502.FetchRegs(data, offset, index, &entry) < 0) return "truncated";
            width = Math.Max(1, (int)entry.Width);
            return M6502.Disassemble(data, offset);
        }
    }
}
