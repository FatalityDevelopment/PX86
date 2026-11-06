using System.Collections.Concurrent;
using PX86;
using RspAssembly = PX86.RSP;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused;

        string[] IConsoleDebugger.Processors() => ["VR4300", "RSP", "RDP"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("RDRAM", 0x00000000u, (int)RAM.InstalledRDRAMSize, 0),
            ("RSP DMEM", 0x04000000u, RAM.SP_DMEM.Length * 4, 1),
            ("RSP IMEM", 0x04001000u, RAM.SP_IMEM.Length * 4, 1),
            ("CPU Registers", 0x00000000u, RAM.CPU_REGISTERS.Length * 8, 0),
        ];

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (length < 1 || length > 4096) return [];
            byte[] data = new byte[length];
            switch (region)
            {
                case 0:
                    if ((ulong)offset + (uint)length > RAM.InstalledRDRAMSize) return [];
                    for (int i = 0; i < length; i++) data[i] = RAM.RDRAMPtr[(offset + (uint)i) ^ 3];
                    return data;
                case 1:
                    if ((ulong)offset + (uint)length > RAM.SPMemorySize) return [];
                    for (int i = 0; i < length; i++) data[i] = RAM.SPDMEMPtr[(offset + (uint)i) ^ 3];
                    return data;
                case 2:
                    if ((ulong)offset + (uint)length > RAM.SPMemorySize) return [];
                    for (int i = 0; i < length; i++) data[i] = RAM.SPIMEMPtr[(offset + (uint)i) ^ 3];
                    return data;
                case 3:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CPU_REGISTERS.Length * 8) return [];
                    Buffer.BlockCopy(RAM.CPU_REGISTERS, (int)offset, data, 0, length);
                    return data;
                default: return [];
            }
        }

        private readonly ConcurrentQueue<(int Region, uint Offset, byte[] Data)> pendingDebuggerWrites = new();

        // UI writes are applied on the emulation thread between execution quanta.
        // This keeps live RAM editing safe for recompiler code-cache invalidation.
        private void ApplyDebuggerMemoryWrites()
        {
            while (pendingDebuggerWrites.TryDequeue(out var write))
                WriteDebuggerMemory(write.Region, write.Offset, write.Data);
        }

        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > 4096) return false;
            if (running && !paused)
            {
                var regions = ((IConsoleDebugger)this).MemoryRegions();
                if ((uint)region >= (uint)regions.Length ||
                    (ulong)offset + (uint)data.Length > (uint)regions[region].Length) return false;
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
                    if ((ulong)offset + (uint)data.Length > RAM.InstalledRDRAMSize) return false;
                    for (int i = 0; i < data.Length; i++) RAM.RDRAMPtr[(offset + (uint)i) ^ 3] = data[i];
                    if (cpu != null)
                    {
                        int first = (int)(offset >> 2);
                        int count = (int)(((offset & 3) + (uint)data.Length + 3) >> 2);
                        JITx86_VR4300.InvalidateOverlappingBlocksForWrite(cpu.CodeICache, CPU.CodeICacheEntries, first, count);
                    }
                    return true;
                case 1:
                    if ((ulong)offset + (uint)data.Length > RAM.SPMemorySize) return false;
                    for (int i = 0; i < data.Length; i++) RAM.SPDMEMPtr[(offset + (uint)i) ^ 3] = data[i];
                    return true;
                case 2:
                    if ((ulong)offset + (uint)data.Length > RAM.SPMemorySize) return false;
                    for (int i = 0; i < data.Length; i++) RAM.SPIMEMPtr[(offset + (uint)i) ^ 3] = data[i];
                    JITx86_RSP.InvalidateImemWrite(offset, (uint)data.Length);
                    if (cpu != null)
                    {
                        int first = CPU.RDRAMICacheEntries + (int)(offset >> 2);
                        int count = (int)(((offset & 3) + (uint)data.Length + 3) >> 2);
                        JITx86_VR4300.InvalidateOverlappingBlocksForWrite(cpu.CodeICache, CPU.CodeICacheEntries, first, count);
                    }
                    return true;
                case 3:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CPU_REGISTERS.Length * 8) return false;
                    Buffer.BlockCopy(data, 0, RAM.CPU_REGISTERS, (int)offset, data.Length);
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
                case 1:
                {
                    SessionFrame frame = new SessionFrame(bus.sp.Processor);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                case 2:
                {
                    SessionFrame frame = new SessionFrame(bus.dpc);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                default: return string.Empty;
            }
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (!paused || !ulong.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out ulong number)) return false;
            name = name.ToLowerInvariant();
            if (processor == 0 && cpu != null && cpu.runState != null)
            {
                if (name == "pc")
                {
                    if ((number & 3) != 0) return false;
                    cpu.runState->GlobalIndex = number >> 2;
                    cpu.runState->ExecRAM = null;
                    cpu.runState->ExecCache = null;
                    return true;
                }
                if (name == "hi") { cpu.HIlo[0].u64 = number; return true; }
                if (name == "lo") { cpu.HIlo[1].u64 = number; return true; }
                if (name == "fcr31") { if (number > uint.MaxValue) return false; cpu.runState->FCR31 = (uint)number; return true; }
                if (name.StartsWith("cp0.") && int.TryParse(name.AsSpan(4), out int cp) && (uint)cp < 32)
                { cpu.CPr[cp] = number; return true; }
                if (name.Length > 1 && name[0] == 'r' && int.TryParse(name.AsSpan(1), out int reg) && reg > 0 && reg < 32)
                { cpu.GPr[reg].u64 = number; return true; }
                if (name.Length > 1 && name[0] == 'f' && int.TryParse(name.AsSpan(1), out int f) && f >= 0 && f < 32)
                { cpu.FPU_REGISTERS[f] = number; return true; }
                return false;
            }
            if (processor == 1 && bus?.sp?.Processor != null)
            {
                var rsp = bus.sp.Processor;
                var state = rsp.State;
                if (state == null) return false;
                if (name == "pc")
                { if ((number & 3) != 0 || number > 0xFFC) return false; state->PC = (uint)number; return true; }
                if (name == "vco") { if (number > ushort.MaxValue) return false; state->Vco = (ushort)number; return true; }
                if (name == "vcc") { if (number > ushort.MaxValue) return false; state->Vcc = (ushort)number; return true; }
                if (name == "vce") { if (number > byte.MaxValue) return false; state->Vce = (byte)number; return true; }
                if (name == "divin") { state->DividerInput = (int)number; return true; }
                if (name == "divout") { state->DividerResult = (int)number; return true; }
                if (name == "divhigh") { if (number > byte.MaxValue) return false; state->DividerHigh = (byte)number; return true; }
                if (name.StartsWith("acc") && int.TryParse(name.AsSpan(3), out int lane) && lane >= 0 && lane < 8 && number <= 0xFFFFFFFFFFFFUL)
                {
                    state->AccHigh[lane] = (ushort)(number >> 32);
                    state->AccMid[lane] = (ushort)(number >> 16);
                    state->AccLow[lane] = (ushort)number;
                    return true;
                }
                if (name.Length > 1 && name[0] == 'r' && int.TryParse(name.AsSpan(1), out int reg) && reg > 0 && reg < 32 && number <= uint.MaxValue)
                { state->Gpr[reg] = (uint)number; return true; }
                if (name.StartsWith("v") && name.Contains('[') && name.EndsWith(']'))
                {
                    int bracket = name.IndexOf('[');
                    if (int.TryParse(name.AsSpan(1, bracket - 1), out int v) && int.TryParse(name.AsSpan(bracket + 1, name.Length - bracket - 2), out int vectorLane) &&
                        v >= 0 && v < 32 && vectorLane >= 0 && vectorLane < 8 && number <= ushort.MaxValue)
                    { state->Vector[v * 8 + vectorLane] = (ushort)number; return true; }
                }
                return false;
            }
            if (processor == 2 && bus?.dpc != null && name.StartsWith("tile") && number <= uint.MaxValue)
            {
                int dot = name.IndexOf('.');
                if (dot != 5 || !int.TryParse(name.AsSpan(4, 1), out int tile) || tile < 0 || tile >= bus.dpc.Tiles.Length) return false;
                switch (name[(dot + 1)..])
                {
                    case "format": bus.dpc.Tiles[tile].Format = (uint)number; return true;
                    case "size": bus.dpc.Tiles[tile].Size = (uint)number; return true;
                    case "line": bus.dpc.Tiles[tile].Line = (uint)number; return true;
                    case "tmem": bus.dpc.Tiles[tile].Tmem = (uint)number; return true;
                    case "palette": bus.dpc.Tiles[tile].Palette = (uint)number; return true;
                    case "clampt": bus.dpc.Tiles[tile].ClampT = (uint)number; return true;
                    case "mirrort": bus.dpc.Tiles[tile].MirrorT = (uint)number; return true;
                    case "maskt": bus.dpc.Tiles[tile].MaskT = (uint)number; return true;
                    case "shiftt": bus.dpc.Tiles[tile].ShiftT = (uint)number; return true;
                    case "clamps": bus.dpc.Tiles[tile].ClampS = (uint)number; return true;
                    case "mirrors": bus.dpc.Tiles[tile].MirrorS = (uint)number; return true;
                    case "masks": bus.dpc.Tiles[tile].MaskS = (uint)number; return true;
                    case "shifts": bus.dpc.Tiles[tile].ShiftS = (uint)number; return true;
                    case "uls": bus.dpc.Tiles[tile].Uls = (uint)number; return true;
                    case "ult": bus.dpc.Tiles[tile].Ult = (uint)number; return true;
                    case "lrs": bus.dpc.Tiles[tile].Lrs = (uint)number; return true;
                    case "lrt": bus.dpc.Tiles[tile].Lrt = (uint)number; return true;
                    default: return false;
                }
            }
            if (processor == 2 && bus?.dpc != null && number <= uint.MaxValue)
            {
                int register = name switch
                {
                "start" => 0,
                "end" => 1,
                "current" => 2,
                "status" => 3,
                "clock" => 4,
                "bufferbusy" => 5,
                "pipebusy" => 6,
                "tmembusy" => 7,
                "imageaddress" => 8,
                "imagewidth" => 9,
                "imagesize" => 10,
                "depthaddress" => 11,
                "textureaddress" => 12,
                "texturewidth" => 13,
                "texturesize" => 14,
                "textureformat" => 15,
                "fillcolor" => 16,
                "primitivecolor" => 17,
                "primitivelodfraction" => 18,
                "primitivedepth" => 19,
                "primitivedelta" => 20,
                "environmentcolor" => 21,
                "blendcolor" => 22,
                "fogcolor" => 23,
                "keycenter" => 24,
                "keyscale" => 25,
                "keywidthgb" => 26,
                "keywidthr" => 27,
                "convertk0" => 28,
                "convertk1" => 29,
                "convertk2" => 30,
                "convertk3" => 31,
                "convertk4" => 32,
                "convertk5" => 33,
                "combinehigh" => 34,
                "combinelow" => 35,
                "othermodeshigh" => 36,
                "othermodeslow" => 37,
                "scissorleft" => 38,
                "scissortop" => 39,
                "scissorright" => 40,
                "scissorbottom" => 41,
                    _ => -1
                };
                if (register < 0) return false;
                bus.dpc.Registers.u32[register] = (uint)number;
                return true;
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
            width = 4;
            if (offset + 4 > data.Length) return "truncated";
            uint word = ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
            if (processor == 2) return "RDP $" + word.ToString("X8");
            if (word == 0) return "nop";
            return processor == 1 ? RspAssembly.Disassemble(word) : VR4300.Disassemble(word);
        }
    }
}
