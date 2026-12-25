using System.Globalization;
using System.Text;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator
{
    // The in-process debugger's view (and the gRPC adapter's backing): both processors, the
    // memories they execute from, their registers and breakpoints.
    public sealed unsafe partial class Program : IConsoleDebugger
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused && !running;

        string[] IConsoleDebugger.Processors() => ["ARM9", "ARM7"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("Main RAM", 0x02000000u, RAM.SIZE_MAIN_RAM, 0),
            ("Shared WRAM", 0x03000000u, RAM.SIZE_SHARED_WRAM, 0),
            ("ITCM", 0x00000000u, RAM.SIZE_ITCM, 0),
            ("ARM9 BIOS", 0xFFFF0000u, RAM.SIZE_ARM9_BIOS, 0),
            ("ARM7 WRAM", 0x03800000u, RAM.SIZE_ARM7_WRAM, 1),
            ("ARM7 BIOS", 0x00000000u, RAM.SIZE_ARM7_BIOS, 1),
            // By their own offsets (VRAM: banks A-I in order).
            ("DTCM", 0x00000000u, RAM.SIZE_DTCM, 0),
            ("VRAM", 0x00000000u, RAM.SIZE_VRAM, 0),
            ("Palette", 0x05000000u, RAM.SIZE_PALETTE, 0),
            ("OAM", 0x07000000u, RAM.SIZE_OAM, 0)
        ];

        // A region's backing; the interpreters compare every fetched word with their decode,
        // so edits need no invalidation.
        internal static Span<byte> DebugRegion(int region) => region switch
        {
            0 => new Span<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM),
            1 => new Span<byte>(RAM.SharedWRAM, RAM.SIZE_SHARED_WRAM),
            2 => new Span<byte>(RAM.ITCM, RAM.SIZE_ITCM),
            3 => new Span<byte>(RAM.ARM9_BIOS, RAM.SIZE_ARM9_BIOS),
            4 => new Span<byte>(RAM.ARM7_WRAM, RAM.SIZE_ARM7_WRAM),
            5 => new Span<byte>(RAM.ARM7_BIOS, RAM.SIZE_ARM7_BIOS),
            6 => new Span<byte>(RAM.DTCM, RAM.SIZE_DTCM),
            7 => new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM),
            8 => new Span<byte>(RAM.Palette, RAM.SIZE_PALETTE),
            9 => new Span<byte>(RAM.OAM, RAM.SIZE_OAM),
            _ => default
        };

        ulong IConsoleDebugger.ExecutionPC(int processor) => arm9 == null || arm9.runState == null ? ulong.MaxValue
            : processor == 0 ? arm9.Position : processor == 1 ? arm7.Position : ulong.MaxValue;

        // Executable bytes by PC, through the processor's own fetch map.
        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (arm9 == null || (uint)processor > 1 || address > uint.MaxValue || length < 1 || length > 4096) return [];
            TLB tlb = processor == 0 ? arm9.tlb : arm7.tlb;
            byte[] data = new byte[length];
            int done = 0;
            for (; done < length && address + (ulong)done <= uint.MaxValue; done++)
            {
                uint at = (uint)address + (uint)done;
                ref TLB.MapEntry entry = ref tlb.fetchTable[at >> 12];
                if (entry.mem8 == null || entry.ramType is not (TLB.RAM_TYPE_CACHED or TLB.RAM_TYPE_ROM or TLB.RAM_TYPE_DBGWATCH)) break;
                data[done] = entry.mem8[at - entry.vBase];
            }
            if (done != length) Array.Resize(ref data, done);
            return data;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            Span<byte> backing = DebugRegion(region);
            if (arm9 == null || length < 1 || length > 4096 || (ulong)offset + (uint)length > (ulong)backing.Length) return [];
            return backing.Slice((int)offset, length).ToArray();
        }

        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            Span<byte> backing = DebugRegion(region);
            if (arm9 == null || (!paused || running) && !EmulationThread.Serving || region is 3 or 5 || data == null || data.Length is < 1 or > 4096 ||
                (ulong)offset + (uint)data.Length > (ulong)backing.Length)
                return false;
            data.CopyTo(backing[(int)offset..]);
            return true;
        }

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (arm9 == null || (uint)processor > 1) return string.Empty;
            StringBuilder text = new();
            text.AppendLine($"pc={(processor == 0 ? arm9.Position : arm7.Position):X8}");
            for (int i = 0; i < 15; i++) text.AppendLine($"r{i}={(processor == 0 ? arm9.GPr[i].u32 : arm7.GPr[i].u32):X8}");
            text.AppendLine($"cpsr={(processor == 0 ? *arm9.CPSR : *arm7.CPSR):X8}");
            return text.ToString();
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (arm9 == null || (!paused || running) && !EmulationThread.Serving || (uint)processor > 1 ||
                !uint.TryParse(value, NumberStyles.HexNumber, null, out uint number))
                return false;
            name = name.ToLowerInvariant();
            if (name == "pc")
            {
                if (processor == 0) arm9.Position = number & ~1u; else arm7.Position = number & ~1u;
                return true;
            }
            if (name == "cpsr")
            {
                if (processor == 0) arm9.SetStatus(number); else arm7.SetStatus(number);
                return true;
            }
            for (int i = 0; i < 15; i++)
                if (name == $"r{i}")
                {
                    if (processor == 0) arm9.GPr[i].u32 = number; else arm7.GPr[i].u32 = number;
                    return true;
                }
            return false;
        }

        (int Processor, int Space, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            List<(int Processor, int Space, uint Address, byte Type, byte Flags)> entries = new();
            lock (Debugger.Debugger.BreakPointLock)
                for (int i = 0; i < Debugger.Debugger.BreakPoints.Length; i++)
                    foreach (var point in Debugger.Debugger.BreakPoints[i])
                        entries.Add((i, (int)(point.Key >> 32), (uint)point.Key, point.Value.Type, point.Value.Flags));
            return entries.ToArray();
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, out int width)
        {
            width = 4;
            if (offset + 4 > data.Length) { width = 1; return string.Empty; }
            uint word = BitConverter.ToUInt32(data, offset);
            return processor == 0 ? PX86.ARM946ES.Disassemble(word) : PX86.ARM7TDMI.Disassemble(word);
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, uint address, string isa, out int width)
        {
            width = isa == "thumb" ? 2 : 4;
            if (offset < 0 || offset + width > data.Length) return string.Empty;
            if (width == 4) return ((IConsoleDebugger)this).Disassemble(processor, data, offset, out _);
            ushort half = BitConverter.ToUInt16(data, offset);
            return processor == 0 ? PX86.ARM946ES.DisassembleThumb(half) : PX86.ARM7TDMI.DisassembleThumb(half);
        }
    }
}
