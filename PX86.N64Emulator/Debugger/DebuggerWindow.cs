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
            ("RSP DMEM", 0x04000000u, (int)RAM.SPMemorySize, 1),
            ("RSP IMEM", 0x04001000u, (int)RAM.SPMemorySize, 1),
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

        ulong IConsoleDebugger.ExecutionPC(int processor)
        {
            if (processor == 0 && cpu != null && cpu.runState != null)
                return cpu.runState->GlobalIndex << 2;
            if (processor == 1 && bus != null && bus.sp != null && bus.sp.Processor != null && bus.sp.Processor.State != null)
                return bus.sp.Processor.State->PC & 0xFFCu;
            return ulong.MaxValue;
        }

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (length < 4 || length > 4096 || (address & 3) != 0) return [];
            if (processor == 1)
            {
                if ((bus == null || bus.sp == null || bus.sp.Processor == null || bus.sp.Processor.State == null) || address > 0xFFCu) return [];
                int words = Math.Min(length / 4, (int)((0x1000UL - address) / 4));
                byte[] data = new byte[words * 4];
                for (int i = 0; i < words; i++)
                {
                    uint value = RAM.SP_IMEM[(int)(address >> 2) + i];
                    int pos = i * 4;
                    data[pos] = (byte)(value >> 24);
                    data[pos + 1] = (byte)(value >> 16);
                    data[pos + 2] = (byte)(value >> 8);
                    data[pos + 3] = (byte)value;
                }
                return data;
            }
            if (processor != 0 || cpu == null || cpu.runState == null) return [];

            // Use the selected execution page where possible. The host page map is
            // the same indexed mapping used by the CPU for neighboring instructions.
            // This read neither changes PC nor raises guest TLB exceptions.
            byte[] bytes = new byte[(length / 4) * 4];
            int done = 0;
            for (; done < bytes.Length; done += 4)
            {
                ulong position = address + (uint)done;
                ulong index = position >> 2;
                uint word;
                if (cpu.runState->ExecRAM != null && cpu.runState->ExecPage == (index >> 10))
                    word = cpu.runState->ExecRAM[(uint)index & 1023];
                else
                {
                    uint low = (uint)position;
                    if (position != low && position != unchecked((ulong)(long)(int)low)) break;
                    ref var page = ref cpu.tlb.table[low >> 12];
                    if ((page.Flags & 3) != 3 || (page.Access & *cpu.tlb.Mode) == 0 || page.Memory == null) break;
                    word = ((uint*)page.Memory)[(low & 0xFFF) >> 2];
                }
                bytes[done] = (byte)(word >> 24);
                bytes[done + 1] = (byte)(word >> 16);
                bytes[done + 2] = (byte)(word >> 8);
                bytes[done + 3] = (byte)word;
            }
            if (done != bytes.Length) Array.Resize(ref bytes, done);
            return bytes;
        }

        private readonly ConcurrentQueue<(int Region, uint Offset, byte[] Data)> pendingDebuggerWrites = new();
        // Set after each enqueue, cleared before draining: the emulation loop tests this
        // flag every iteration instead of the queue's IsEmpty.
        private volatile bool debuggerWritesQueued;

        // UI writes are applied on the emulation thread between execution quanta.
        // This keeps live RAM editing safe for recompiler code-cache invalidation.
        private void ApplyDebuggerMemoryWrites()
        {
            debuggerWritesQueued = false;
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
                debuggerWritesQueued = true;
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

        private static readonly string[] VR4300GprNames =
        [
            "zero", "at", "v0", "v1", "a0", "a1", "a2", "a3",
            "t0", "t1", "t2", "t3", "t4", "t5", "t6", "t7",
            "s0", "s1", "s2", "s3", "s4", "s5", "s6", "s7",
            "t8", "t9", "k0", "k1", "gp", "sp", "fp", "ra"
        ];

        // Unimplemented/reserved COP0 indices are not CPU registers to edit.
        private static readonly string?[] VR4300Cop0Names =
        [
            "index", "random", "entrylo0", "entrylo1", "context", "pagemask", "wired", null,
            "badvaddr", "count", "entryhi", "compare", "status", "cause", "epc", "prid",
            "config", "lladdr", "watchlo", "watchhi", "xcontext", null, null, null,
            null, null, "parityerr", "cacheerr", "taglo", "taghi", "errorepc", null
        ];

        // Only the live debugger presentation changes. SessionFrame's encoded names
        // are retained for save states and recorded frame deltas.
        private static string FormatVR4300Registers(string raw)
        {
            StringBuilder output = new StringBuilder(raw.Length);
            foreach (string entry in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = entry.IndexOf('=');
                if (equals <= 0) continue;
                string name = entry[..equals];
                if (name.Length > 1 && name[0] == 'r' && int.TryParse(name.AsSpan(1), out int gpr) && (uint)gpr < 32)
                    name = VR4300GprNames[gpr];
                else if (name.StartsWith("cp0.", StringComparison.Ordinal) &&
                    int.TryParse(name.AsSpan(4), out int cp0) && (uint)cp0 < 32)
                {
                    string? register = VR4300Cop0Names[cp0];
                    if (register == null) continue;
                    name = register;
                }
                if ((name is "pc" or "epc" or "errorepc" or "badvaddr") &&
                    ulong.TryParse(entry.AsSpan(equals + 1), System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out ulong address))
                    output.Append(name).Append('=').Append(((uint)address).ToString("X8")).Append('\n');
                else
                    output.Append(name).Append(entry.AsSpan(equals)).Append('\n');
            }
            return output.ToString();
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
                    return FormatVR4300Registers(frame.ToString());
                }
                case 1:
                {
                    SessionFrame frame = new SessionFrame(bus.sp.Processor);
                    frame.CaptureFrame();
                    return FormatVR4300Registers(frame.ToString());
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
                int cp = Array.IndexOf(VR4300Cop0Names, name);
                if (cp < 0 && name.StartsWith("cp0.") && int.TryParse(name.AsSpan(4), out int numericCp) && (uint)numericCp < 32)
                    cp = numericCp;
                if (cp >= 0) { cpu.CPr[cp] = number; return true; }
                int reg = Array.IndexOf(VR4300GprNames, name);
                if (reg < 0 && name.Length > 1 && name[0] == 'r' && int.TryParse(name.AsSpan(1), out int numericReg) && (uint)numericReg < 32)
                    reg = numericReg;
                if (reg > 0) { cpu.GPr[reg].u64 = number; return true; }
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
                int gpr = Array.IndexOf(VR4300GprNames, name);
                if (gpr < 0 && name.Length > 1 && name[0] == 'r' && int.TryParse(name.AsSpan(1), out int numericGpr) && (uint)numericGpr < 32)
                    gpr = numericGpr;
                if (gpr > 0 && number <= uint.MaxValue)
                { state->Gpr[gpr] = (uint)number; return true; }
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
            width = 4;
            if (offset + 4 > data.Length) return "truncated";
            uint word = ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
            if (processor == 2) return "RDP $" + word.ToString("X8");
            if (word == 0) return "nop";
            return processor == 1 ? RspAssembly.Disassemble(word) : VR4300.Disassemble(word);
        }
    }
}
