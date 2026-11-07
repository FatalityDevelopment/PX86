using System.Collections.Concurrent;
using PX86;
using GSUAssembly = PX86.GSU;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused;

        string[] IConsoleDebugger.Processors() => ["S-CPU", "SMP", "GSU"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("WRAM", 0x7E0000u, RAM.WRAM.Length * 1, 0),
            ("ARAM", 0x0000u, RAM.ARAM.Length * 1, 1),
            ("VRAM", 0x0000u, RAM.VRAM.Length * 1, 0),
            ("CGRAM", 0x0000u, RAM.CGRAM.Length * 1, 0),
            ("OAM", 0x0000u, RAM.OAM.Length * 1, 0),
            ("S-CPU Registers", 0x00000000u, RAM.CPU_REGISTERS_SCPU.Length * 1, 0),
            ("SMP Registers", 0x00000000u, RAM.CPU_REGISTERS_SMP.Length * 1, 1),
            ("GSU Registers", 0x00000000u, RAM.CPU_REGISTERS_GSU.Length * 1, 2),
        ];

        ulong IConsoleDebugger.ExecutionPC(int processor) => processor switch
        {
            0 when scpu != null && scpu.runState != null => ((uint)*scpu.PBR << 16) | scpu.GPr[SCPU.SCPU.PC].u16,
            1 when smp != null && smp.runState != null => smp.GPr[SMP.SMP.PC].u16,
            2 when bus != null && bus.gsu != null && bus.gsu.GPr != null =>
                ((uint)bus.gsu.programBank << 16) | bus.gsu.GPr[15].u16,
            _ => ulong.MaxValue
        };

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (bus == null || address > 0xFFFFFF || length < 1 || length > 4096) return [];
            byte[] bytes = new byte[length];
            int count = 0;
            for (; count < length;)
            {
                uint at = processor == 1 ? (ushort)((ushort)address + count)
                    : ((uint)address & 0xFF0000u) | (ushort)((ushort)address + count);
                if (processor == 0)
                {
                    if (scpu == null || scpu.runState == null || at > 0xFFFFFF) break;
                    ref var entry = ref bus.table[at >> 12];
                    if (entry.mem8 == null) break;
                    int offset = entry.pBase + (int)(at & 0xFFF);
                    bytes[count++] = entry.mem8[offset < entry.size ? offset : offset % entry.size];
                }
                else if (processor == 1)
                {
                    if (smp == null || smp.runState == null || at > 0xFFFF) break;
                    bytes[count++] = bus.AudioIPL && at >= 0xFFC0
                        ? SMP.SMP.IPLROM[at & 63] : RAM.ARAM[at];
                }
                else if (processor == 2)
                {
                    if (bus.gsu == null || bus.gsu.GPr == null || at > 0xFFFFFF) break;
                    int bank = (int)((at >> 16) & 0x7F);
                    ushort position = (ushort)at;
                    int cached = (ushort)(position - bus.gsu.cacheBase);
                    if (cached < 512 && bus.gsu.cacheValid[cached >> 4])
                    {
                        bytes[count++] = bus.gsu.cache[cached];
                        continue;
                    }
                    int physical;
                    if (bank < 0x40) physical = bank << 15 | (position & 0x7FFF);
                    else if (bank <= 0x5F) physical = (int)(at & 0x1FFFFF);
                    else if (bank < 0x60 || bank > 0x7F) break;
                    else
                    {
                        if (bus.cartridge.SRAMSize == 0) break;
                        bytes[count++] = bus.cartridge.SRAM[(int)(at & 0x1FFFFF) % bus.cartridge.SRAMSize];
                        continue;
                    }
                    int size = bus.cartridge.ROMSize;
                    if (size == 0) break;
                    int origin = 0;
                    int bit = 1 << 23;
                    int remain = size;
                    while (physical >= remain)
                    {
                        while ((physical & bit) == 0) bit >>= 1;
                        physical -= bit;
                        if (remain > bit) { remain -= bit; origin += bit; }
                    }
                    bytes[count++] = bus.cartridge.ROM[origin + physical];
                }
                else break;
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
                    if ((ulong)offset + (uint)length > (ulong)RAM.WRAM.Length * 1) return [];
                    Buffer.BlockCopy(RAM.WRAM, (int)offset, data, 0, length);
                    return data;
                case 1:
                    if ((ulong)offset + (uint)length > (ulong)RAM.ARAM.Length * 1) return [];
                    Buffer.BlockCopy(RAM.ARAM, (int)offset, data, 0, length);
                    return data;
                case 2:
                    if ((ulong)offset + (uint)length > (ulong)RAM.VRAM.Length * 1) return [];
                    Buffer.BlockCopy(RAM.VRAM, (int)offset, data, 0, length);
                    return data;
                case 3:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CGRAM.Length * 1) return [];
                    Buffer.BlockCopy(RAM.CGRAM, (int)offset, data, 0, length);
                    return data;
                case 4:
                    if ((ulong)offset + (uint)length > (ulong)RAM.OAM.Length * 1) return [];
                    Buffer.BlockCopy(RAM.OAM, (int)offset, data, 0, length);
                    return data;
                case 5:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CPU_REGISTERS_SCPU.Length * 1) return [];
                    Buffer.BlockCopy(RAM.CPU_REGISTERS_SCPU, (int)offset, data, 0, length);
                    return data;
                case 6:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CPU_REGISTERS_SMP.Length * 1) return [];
                    Buffer.BlockCopy(RAM.CPU_REGISTERS_SMP, (int)offset, data, 0, length);
                    return data;
                case 7:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CPU_REGISTERS_GSU.Length * 1) return [];
                    Buffer.BlockCopy(RAM.CPU_REGISTERS_GSU, (int)offset, data, 0, length);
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
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.WRAM.Length) return false;
                    Buffer.BlockCopy(data, 0, RAM.WRAM, (int)offset, data.Length);
                    return true;
                case 1:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.ARAM.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.ARAM, (int)offset, data.Length);
                    return true;
                case 2:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.VRAM.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.VRAM, (int)offset, data.Length);
                    return true;
                case 3:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CGRAM.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.CGRAM, (int)offset, data.Length);
                    return true;
                case 4:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.OAM.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.OAM, (int)offset, data.Length);
                    return true;
                case 5:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CPU_REGISTERS_SCPU.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.CPU_REGISTERS_SCPU, (int)offset, data.Length);
                    return true;
                case 6:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CPU_REGISTERS_SMP.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.CPU_REGISTERS_SMP, (int)offset, data.Length);
                    return true;
                case 7:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CPU_REGISTERS_GSU.Length * 1) return false;
                    Buffer.BlockCopy(data, 0, RAM.CPU_REGISTERS_GSU, (int)offset, data.Length);
                    return true;
                default: return false;
            }
        }

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (bus == null || scpu == null || smp == null) return string.Empty;
            switch (processor)
            {
                case 0:
                {
                    SessionFrame frame = new SessionFrame(scpu);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                case 1:
                {
                    SessionFrame frame = new SessionFrame(smp);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                case 2:
                {
                    SessionFrame frame = new SessionFrame(bus.gsu);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                default: return string.Empty;
            }
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (!paused || !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint number)) return false;
            name = name.ToLowerInvariant();
            if (processor == 0 && scpu != null && scpu.runState != null)
            {
                if (name == "pc") { scpu.Position = number; scpu.runState->GlobalIndex = uint.MaxValue; return true; }
                int index = name switch { "a" => SCPU.SCPU.A, "x" => SCPU.SCPU.X, "y" => SCPU.SCPU.Y,
                    "s" => SCPU.SCPU.S, "d" => SCPU.SCPU.D, _ => -1 };
                if (index >= 0 && number <= ushort.MaxValue)
                {
                    scpu.GPr[index].u16 = (ushort)number;
                    if (index == SCPU.SCPU.S && scpu.runState->Emulation)
                        scpu.GPr[index].u16 = (ushort)(0x100 | (byte)number);
                    if ((index == SCPU.SCPU.X || index == SCPU.SCPU.Y) && (*scpu.P & SCPU.SCPU.FLAG_X) != 0)
                        scpu.GPr[index].u8H = 0;
                    scpu.runState->GlobalIndex = uint.MaxValue;
                    return true;
                }
                if (number > byte.MaxValue) return false;
                switch (name)
                {
                    case "p":
                        *scpu.P = (byte)number;
                        if (scpu.runState->Emulation) *scpu.P |= SCPU.SCPU.FLAG_M | SCPU.SCPU.FLAG_X;
                        if ((*scpu.P & SCPU.SCPU.FLAG_X) != 0)
                        { scpu.GPr[SCPU.SCPU.X].u8H = 0; scpu.GPr[SCPU.SCPU.Y].u8H = 0; }
                        break;
                    case "pbr": *scpu.PBR = (byte)number; break;
                    case "dbr": *scpu.DBR = (byte)number; break;
                    default: return false;
                }
                scpu.runState->GlobalIndex = uint.MaxValue;
                return true;
            }
            if (processor == 1 && smp != null && smp.runState != null)
            {
                if (name == "pc")
                { if (number > ushort.MaxValue) return false; smp.GPr[SMP.SMP.PC].u16 = (ushort)number; }
                else if (name == "p")
                { if (number > byte.MaxValue) return false; *smp.P = (byte)number; }
                else
                {
                    int index = name switch { "a" => SMP.SMP.A, "x" => SMP.SMP.X, "y" => SMP.SMP.Y, "sp" => SMP.SMP.SP, _ => -1 };
                    if (index < 0 || number > byte.MaxValue) return false;
                    smp.GPr[index].u8 = (byte)number;
                }
                smp.runState->GlobalIndex = smp.GPr[SMP.SMP.PC].u16;
                return true;
            }
            if (processor == 2 && bus?.gsu != null)
            {
                var gsu = bus.gsu;
                if (name == "pc") { if (number > 0xFFFFFF) return false; gsu.programBank = (byte)(number >> 16); gsu.WriteR(15, (ushort)number); return true; }
                if (name.StartsWith("r") && int.TryParse(name.AsSpan(1), out int index) && index >= 0 && index < 16 && number <= ushort.MaxValue)
                { gsu.WriteR(index, (int)number); return true; }
                if (number > ushort.MaxValue) return false;
                switch (name)
                {
                    case "sfr": gsu.status = (ushort)number; return true;
                    case "cbr": gsu.cacheBase = (ushort)number; return true;
                }
                if (number > byte.MaxValue) return false;
                switch (name)
                {
                    case "pbr": gsu.programBank = (byte)number; return true;
                    case "rombr": gsu.romBank = (byte)number; return true;
                    case "rambr": gsu.ramBank = (byte)number; return true;
                    case "scbr": gsu.screenBase = (byte)number; return true;
                    case "scmr": gsu.screenMode = (byte)number; return true;
                    case "colr": gsu.color = (byte)number; return true;
                    case "por": gsu.plotOptions = (byte)number; return true;
                    case "cfgr": gsu.config = (byte)number; return true;
                    case "clsr": gsu.clockSelect = (byte)number; return true;
                    default: return false;
                }
            }
            return false;
        }

        (int Processor, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            List<(int Processor, uint Address, byte Type, byte Flags)> entries = new();
            lock (Debugger.Debugger.BreakPointLock)
            {
                for (int i = 0; i < Debugger.Debugger.BreakPoints.Length; i++)
                    foreach (var point in Debugger.Debugger.BreakPoints[i])
                        entries.Add((i, point.Key, point.Value.Type, point.Value.Flags));
            }
            entries.Sort((a, b) => a.Processor != b.Processor ? a.Processor.CompareTo(b.Processor) : a.Address.CompareTo(b.Address));
            return entries.ToArray();
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, out int width)
        {
            width = 1;
            if ((uint)offset >= (uint)data.Length) return string.Empty;
            if (processor == 1)
            {
                width = Math.Max(1, (int)SPC700.DecodeTable[data[offset]].Width);
                return SPC700.Disassemble(data, offset);
            }
            if (processor == 2)
            {
                byte alt = (byte)((bus.gsu.status >> 8) & 3);
                byte withFlag = (byte)((bus.gsu.status >> 12) & 1);
                width = Math.Max(1, (int)GSUAssembly.DecodeTable[((withFlag & 1) << 10) | ((alt & 3) << 8) | data[offset]].Width);
                return GSUAssembly.Disassemble(data, offset, alt, withFlag);
            }
            byte opcode = data[offset];
            width = Math.Max(1, (int)W65C816.DecodeTable[opcode].Width);
            switch (opcode)
            {
                case 0x09: case 0x29: case 0x49: case 0x69:
                case 0x89: case 0xA9: case 0xC9: case 0xE9:
                    width = (*scpu.P & SCPU.SCPU.FLAG_M) != 0 ? 2 : 3;
                    break;
                case 0xA0: case 0xA2: case 0xC0: case 0xE0:
                    width = (*scpu.P & SCPU.SCPU.FLAG_X) != 0 ? 2 : 3;
                    break;
            }
            return W65C816.Disassemble(data, offset);
        }
    }
}
