using System.Globalization;
using System.Text;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator
{
    // The in-process debugger's view (and the gRPC adapter's backing): the Gekko, the memories it
    // executes from, its registers and breakpoints. GameCube memory holds host-order words: a
    // guest byte lives at (offset ^ 3).
    public sealed unsafe partial class Program : IConsoleDebugger
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused && !running;

        string[] IConsoleDebugger.Processors() => ["Gekko", "DSP"];

        // The DSP addresses 16-bit words.
        int IConsoleDebugger.AddressUnit(int processor) => processor == 1 ? 2 : 1;

        // DSP memories (regions 3-5) are host-order words, shown in the DSP's big-endian order.
        internal static ushort[]? DspRegion(int region) => region switch
        {
            3 => RAM.DSP_IRAM, 4 => RAM.DSP_IROM, 5 => RAM.DSP_DRAM, _ => null
        };

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("Main RAM", 0x80000000u, (int)RAM.SIZE_MAIN_RAM, 0),
            ("IPL", 0xFFF00000u, (int)RAM.SIZE_IPL, 0),
            ("Locked Cache", 0xE0000000u, (int)RAM.SIZE_LOCKED_CACHE, 0),
            ("DSP IRAM", 0x0000u, (int)RAM.SIZE_DSP_IRAM, 1),
            ("DSP IROM", 0x8000u, (int)RAM.SIZE_DSP_IROM, 1),
            ("DSP DRAM", 0x0000u, (int)RAM.SIZE_DSP_DRAM, 1)
        ];

        internal static uint* DebugRegion(int region, out uint size)
        {
            size = region switch { 0 => RAM.SIZE_MAIN_RAM, 1 => RAM.SIZE_IPL, 2 => RAM.SIZE_LOCKED_CACHE, _ => 0 };
            return region switch { 0 => RAM.MAIN_RAM, 1 => RAM.IPL, 2 => RAM.LOCKED_CACHE, _ => null };
        }

        ulong IConsoleDebugger.ExecutionPC(int processor) =>
            processor == 1 ? (dsp == null || dsp.runState == null ? ulong.MaxValue : dsp.PC) :
            processor != 0 || gekko == null || gekko.runState == null
            ? ulong.MaxValue : gekko.runState->BaseAddress + (gekko.runState->GlobalIndex << 2);

        // Guest bytes by effective address, through the instruction translation.
        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (processor == 1)
            {
                // From a DSP word address: IRAM at 0, IROM at 0x8000 (each 4K words).
                if (length < 1 || length > 4096) return [];
                ushort[]? words = address < 0x1000 ? RAM.DSP_IRAM : address is >= 0x8000 and < 0x9000 ? RAM.DSP_IROM : null;
                if (words == null) return [];
                int first = (int)(address & 0xFFF);
                int count = Math.Min(length, (words.Length - first) * 2);
                byte[] code = new byte[count];
                for (int i = 0; i < count; i++) code[i] = (byte)(words[first + (i >> 1)] >> ((i & 1) == 0 ? 8 : 0));
                return code;
            }
            if (processor != 0 || gekko == null || address > uint.MaxValue || length < 1 || length > 4096) return [];
            byte[] data = new byte[length];
            int done = 0;
            for (; done < length && address + (ulong)done <= uint.MaxValue; done++)
            {
                int index = gekko.BreakpointIndex((uint)address + (uint)done);
                if (index < 0) break;
                // The breakpoint index is the instruction word's index over all three memories.
                uint byteOffset = ((uint)index << 2) | (((uint)address + (uint)done) & 3);
                int region = byteOffset < RAM.SIZE_MAIN_RAM ? 0 : byteOffset < RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL ? 1 : 2;
                uint offset = region == 0 ? byteOffset : region == 1 ? byteOffset - RAM.SIZE_MAIN_RAM : byteOffset - RAM.SIZE_MAIN_RAM - RAM.SIZE_IPL;
                data[done] = ((byte*)DebugRegion(region, out _))[offset ^ 3];
            }
            if (done != length) Array.Resize(ref data, done);
            return data;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (DspRegion(region) is { } dspWords)
            {
                if (length < 1 || length > 4096 || (ulong)offset + (uint)length > (ulong)dspWords.Length * 2) return [];
                byte[] bytes = new byte[length];
                for (int i = 0; i < length; i++)
                {
                    uint at = offset + (uint)i;
                    bytes[i] = (byte)(dspWords[at >> 1] >> ((at & 1) == 0 ? 8 : 0));
                }
                return bytes;
            }
            byte* memory = (byte*)DebugRegion(region, out uint size);
            if (memory == null || length < 1 || length > 4096 || (ulong)offset + (uint)length > size) return [];
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++) data[i] = memory[(offset + (uint)i) ^ 3];
            return data;
        }

        // Main RAM and the locked cache, while stopped; compiled code of the bytes goes.
        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            if (DspRegion(region) is { } dspWords)
            {
                // IRAM and DRAM, while stopped; compiled DSP code of changed IRAM words goes.
                if (region == 4 || (!paused || running) && !EmulationThread.Serving || data == null || data.Length is < 1 or > 4096 ||
                    (ulong)offset + (uint)data.Length > (ulong)dspWords.Length * 2)
                    return false;
                for (int i = 0; i < data.Length; i++)
                {
                    uint at = offset + (uint)i;
                    int shift = (at & 1) == 0 ? 8 : 0;
                    dspWords[at >> 1] = (ushort)((dspWords[at >> 1] & ~(0xFF << shift)) | (data[i] << shift));
                }
                if (region == 3 && dsp != null)
                    DSP.JITx86_DSP.InvalidateInstructionWrite(dsp, 0, (int)(offset >> 1), (int)((offset + (uint)data.Length + 1) >> 1) - (int)(offset >> 1));
                return true;
            }
            byte* memory = (byte*)DebugRegion(region, out uint size);
            if (memory == null || region == 1 || (!paused || running) && !EmulationThread.Serving || data == null || data.Length is < 1 or > 4096 ||
                (ulong)offset + (uint)data.Length > size)
                return false;
            for (int i = 0; i < data.Length; i++) memory[(offset + (uint)i) ^ 3] = data[i];
            if (gekko.RunX86Chain != null) Gekko.JITx86_Gekko.InvalidateCodeWrite(region == 0 ? 0 : 4, offset, (uint)data.Length);
            return true;
        }

        private static readonly string[] SpecialRegisters = ["lr", "ctr", "xer", "srr0", "srr1", "dsisr", "dar", "dec"];
        private static readonly int[] SpecialIndexes =
            [Gekko.Gekko.LR, Gekko.Gekko.CTR, Gekko.Gekko.XER, Gekko.Gekko.SRR0, Gekko.Gekko.SRR1, Gekko.Gekko.DSISR, Gekko.Gekko.DAR, Gekko.Gekko.DEC];

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (processor == 1)
            {
                if (dsp == null) return string.Empty;
                StringBuilder dspText = new();
                dspText.AppendLine($"pc={dsp.PC:X4}");
                for (int i = 0; i < DSP.DSP.RegisterNames.Length; i++) dspText.AppendLine($"{DSP.DSP.RegisterNames[i]}={dsp.R[i]:X4}");
                return dspText.ToString();
            }
            if (processor != 0 || gekko == null) return string.Empty;
            StringBuilder text = new();
            text.AppendLine($"pc={gekko.runState->BaseAddress + (gekko.runState->GlobalIndex << 2):X8}");
            for (int i = 0; i < 32; i++) text.AppendLine($"r{i}={gekko.GPr[i].u32:X8}");
            text.AppendLine($"cr={*gekko.CR:X8}");
            text.AppendLine($"msr={*gekko.MSR:X8}");
            for (int i = 0; i < SpecialRegisters.Length; i++) text.AppendLine($"{SpecialRegisters[i]}={gekko.SPr[SpecialIndexes[i]]:X8}");
            return text.ToString();
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (processor == 1)
            {
                if (dsp == null || (!paused || running) && !EmulationThread.Serving || !ushort.TryParse(value, NumberStyles.HexNumber, null, out ushort word)) return false;
                name = name.ToLowerInvariant();
                if (name == "pc")
                {
                    dsp.SetExecutionAddress(word);
                    return true;
                }
                int index = Array.IndexOf(DSP.DSP.RegisterNames, name);
                // The stack tops (st0-st3) move with their stacks: not edited raw.
                if (index < 0 || index is >= 12 and <= 15) return false;
                dsp.R[index] = word;
                return true;
            }
            if (processor != 0 || gekko == null || (!paused || running) && !EmulationThread.Serving ||
                !uint.TryParse(value, NumberStyles.HexNumber, null, out uint number))
                return false;
            name = name.ToLowerInvariant();
            if (name == "pc")
            {
                if ((number & 3) != 0) return false;
                gekko.runState->BaseAddress = number;
                gekko.runState->GlobalIndex = 0;
                gekko.runState->MappingValid = false;
                gekko.runState->PC = number;
                return true;
            }
            if (name == "cr") { *gekko.CR = number; return true; }
            for (int i = 0; i < 32; i++)
                if (name == $"r{i}") { gekko.GPr[i].u32 = number; return true; }
            for (int i = 0; i < SpecialRegisters.Length; i++)
                if (name == SpecialRegisters[i]) { gekko.SPr[SpecialIndexes[i]] = number; return true; }
            return false; // MSR changes the translation and interrupt state: not edited raw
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
            if (processor == 1)
            {
                width = 2;
                if (offset + 2 > data.Length) return string.Empty;
                ushort[] words = new ushort[2];
                words[0] = (ushort)(data[offset] << 8 | data[offset + 1]);
                if (offset + 4 <= data.Length) words[1] = (ushort)(data[offset + 2] << 8 | data[offset + 3]);
                width = Math.Max(1, (int)global::PX86.DSP16.WidthTable[words[0]]) * 2;
                return global::PX86.DSP16.Disassemble(words, 0);
            }
            width = 4;
            if (offset + 4 > data.Length) { width = 1; return string.Empty; }
            uint word = (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]);
            return global::PX86.Gekko.Disassemble(word);
        }
    }
}
