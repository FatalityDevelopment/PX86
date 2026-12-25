using System;
using System.Collections.Generic;
using System.Linq;
using System.Buffers.Binary;
using PX86.Grpc;
using PX86.SEGASaturnEmulator.Memory;
using SH2Processor = PX86.SEGASaturnEmulator.SH2.SH2;

namespace PX86.SEGASaturnEmulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "saturn";
    public override string Name => "Sega Saturn";

    private static Register[] SH2Registers()
    {
        Register[] registers = new Register[Program.SH2Registers.Length];
        for (int i = 0; i < registers.Length; i++) registers[i] = new(Program.SH2Registers[i], 32, i);
        return registers;
    }

    private static Register[] M68000Registers()
    {
        List<Register> registers = new();
        for (int i = 0; i < 8; i++) registers.Add(new($"d{i}", 32, i));
        for (int i = 0; i < 8; i++) registers.Add(new($"a{i}", 32, 8 + i));
        registers.Add(new("pc", 32, 16));
        registers.Add(new("usp", 32, 17));
        registers.Add(new("ssp", 32, 18));
        registers.Add(new("sr", 16, 32, Writable: false));
        return registers.ToArray();
    }

    public override Processor[] Processors { get; } =
    [
        new("master", "Master SH-2", "sh2", 32, SH2Registers(), 0, BigEndian: true, InstructionBytes: 2),
        new("slave", "Slave SH-2", "sh2", 32, SH2Registers(), 1, BigEndian: true, InstructionBytes: 2),
        new("m68000", "Sound 68000", "m68000", 24, M68000Registers(), 2, BigEndian: true, InstructionBytes: 2)
    ];

    public override (string Console, (string Name, string Key, string? Enable)[] Files) Firmware =>
        (PX86.Menus.ConsoleSettings.SEGASaturn.Console, [("bios", "bios_file", "use_bios")]);
    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            if (!backend.paused || backend.sh2Master == null) return -1;
            var master = backend.sh2Master;
            if (master.BreakpointResume != null && master.BreakpointResume == master.BreakpointAt(master.Position)) return 0;
            var slave = backend.sh2Slave;
            if (slave.BreakpointResume != null && slave.BreakpointResume == slave.BreakpointAt(slave.Position)) return 1;
            var sound = backend.m68000;
            return sound.BreakpointResume != null && sound.BreakpointResume == sound.BreakpointAt(sound.Position) ? 2 : -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    // The SH-2 bus (master's view, read through the debugger's own code-memory reads), and the
    // memories code runs from or video reads.
    public override MemorySpace[] Spaces { get; } =
        [new("sh2", 0, 0x100000000, true), new("bios", 0, RAM.SIZE_BIOS, false, 0, false),
         new("low-ram", 0, RAM.SIZE_LOW_RAM, true, 0, false), new("high-ram", 0, RAM.SIZE_HIGH_RAM, true, 0, false),
         new("sound-ram", 2, RAM.SIZE_SCSP_RAM, true, 0, false), new("vdp1-vram", 0, RAM.SIZE_VDP1_VRAM, true, 0, false),
         new("vdp2-vram", 0, RAM.SIZE_VDP2_VRAM, true, 0, false), new("vdp2-cram", 0, RAM.SIZE_VDP2_CRAM, true, 0, false)];

    // Bus reads see only memory (BIOS, work RAM, sound RAM, the data array, the video memories):
    // never hardware registers.
    public override byte[] Read(uint address, byte length)
    {
        byte[] data = ((IConsoleDebugger)backend).ReadExecution(0, address, length);
        if (data.Length == length) return data;
        // Not code memory: a video memory.
        data = new byte[length];
        return Translate(0, address, false, out int space, out ulong offset) && ReadPhysical(space, offset, data) ? data : [];
    }

    // Work RAM and sound RAM by bus address, while stopped (all of it or nothing).
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space is >= 2 and <= 7 ? space - 1 : -1, offset);
    public override bool Write(uint address, byte[] data)
    {
        if ((!backend.paused || backend.running) && !EmulationThread.Serving || backend.sh2Master == null || data.Length == 0) return false;
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < data.Length; i++)
            {
                uint at = address + (uint)i;
                if (backend.sh2Master.tlb.table[at >> 16].region is 1) return false; // BIOS
                byte* memory = Program.SH2Code(backend.sh2Master, at);
                if (memory == null) return false;
                if (pass == 1) *memory = data[i];
            }
        return true;
    }

    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        byte* memory = Program.DebugRegion(space - 1, out int size);
        if (memory == null || offset > (ulong)size || (ulong)destination.Length > (ulong)size - offset) return false;
        new ReadOnlySpan<byte>(memory + offset, destination.Length).CopyTo(destination);
        return true;
    }

    // Both SH-2s run from the BIOS, work RAM and sound RAM; the 68000 from sound RAM.
    public override bool ExecutesFrom(int processor, int space) =>
        processor is 0 or 1 ? space is >= 1 and <= 4 : processor == 2 && space == 4;

    public override ulong PhysicalKey(int processor, uint address)
    {
        if (backend.sh2Master == null) return 0;
        if (processor == 2)
        {
            BreakpointEntry* sound = backend.m68000.BreakpointAt(address);
            return sound == null ? 0 : (5UL << 32) | (ulong)((sound - backend.m68000.Breakpoints) << 1);
        }
        if (processor is not (0 or 1)) return 0;
        SH2Processor cpu = processor == 0 ? backend.sh2Master : backend.sh2Slave;
        BreakpointEntry* entry = cpu.BreakpointAt(address);
        if (entry == null) return 0;
        long index = entry - cpu.Breakpoints;
        return index >= MemoryLayout.BREAKPOINT_VDP1_VRAM ? 0 // VDP1 VRAM and the CPU's own data array
            : index >= MemoryLayout.BREAKPOINT_SCSP_RAM ? (5UL << 32) | (ulong)((index - MemoryLayout.BREAKPOINT_SCSP_RAM) << 1)
            : index >= MemoryLayout.BREAKPOINT_HIGH_RAM ? (4UL << 32) | (ulong)((index - MemoryLayout.BREAKPOINT_HIGH_RAM) << 1)
            : index >= MemoryLayout.BREAKPOINT_LOW_RAM ? (3UL << 32) | (ulong)((index - MemoryLayout.BREAKPOINT_LOW_RAM) << 1)
            : (2UL << 32) | (ulong)(index << 1);
    }

    public override bool SupportsStack => true;
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (backend.sh2Master == null) return false;
        if (processor == 0) backend.sh2Master.StackTrace(frames);
        else if (processor == 1) backend.sh2Slave.StackTrace(frames);
        else if (processor == 2) backend.m68000.StackTrace(frames);
        else return false;
        return true;
    }

    public override bool Running => backend.running;
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;

    // Memory watches: by SH-2 bus address (each page through the master's mapping, every
    // mirror and cache area of it), or by offset in a memory; watched on every alias of those
    // bytes, for both SH-2s, the sound 68000 and the DMA engines.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        if (backend.sh2Master == null || length == 0) return false;
        List<MemoryWatches.Range> ranges = new();
        void Add(int backing, uint offset, uint bytes, ulong at)
        {
            if (ranges.Count != 0 && ranges[^1].Backing == backing && ranges[^1].Offset + ranges[^1].Length == offset)
                ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + bytes };
            else ranges.Add(new(backing, offset, bytes, at));
        }
        int[] backings = [-1, MemoryWatches.BIOS, MemoryWatches.Low, MemoryWatches.High, MemoryWatches.Sound,
            MemoryWatches.VDP1, MemoryWatches.VDP2, MemoryWatches.CRAM];
        uint[] sizes = [0, RAM.SIZE_BIOS, RAM.SIZE_LOW_RAM, RAM.SIZE_HIGH_RAM, RAM.SIZE_SCSP_RAM,
            RAM.SIZE_VDP1_VRAM, RAM.SIZE_VDP2_VRAM, RAM.SIZE_VDP2_CRAM];
        if (space is > 0 and < 8)
        {
            if (address + length > sizes[space]) return false;
            Add(backings[space], (uint)address, (uint)length, address);
        }
        else if (space == 0)
        {
            if (address + length > 1UL << 32) return false;
            for (ulong at = address, end = address + length; at < end;)
            {
                ulong next = Math.Min((at | 0xFFFF) + 1, end);
                if (!Translate(0, (uint)at, false, out int memory, out ulong offset)) return false;
                // A mirror wraps inside the 64 KiB page for the smaller memories.
                next = Math.Min(next, at + (sizes[memory] - offset));
                Add(backings[memory], (uint)offset, (uint)(next - at), at);
                at = next;
            }
        }
        else return false;
        return MemoryWatches.Add(new(id, space, address, length, read, write, ranges.ToArray()));
    }
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value) => MemoryWatches.HitValue(value);

    // Every memory an address shows, by the CPU's own page table: the cache-through area and the
    // mirrors are the same bytes. The SH-2's data array and the cartridge have no space.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = -1;
        offset = 0;
        if (backend.sh2Master == null) return false;
        if (processor == 2)
        {
            address &= 0xFFFFFF;
            if (address >= 0x100000) return false; // the SCSP's registers
            space = 4;
            offset = address & (RAM.SIZE_SCSP_RAM - 1);
            return true;
        }
        TLB tlb = (processor == 1 ? backend.sh2Slave : backend.sh2Master).tlb;
        ref TLB.MapEntry entry = ref tlb.table[address >> 16];
        int type = entry.ramType == TLB.RAM_TYPE_DBGWATCH ? tlb.watchType[address >> 16] : entry.ramType;
        uint bus = address & 0x07FFFFFF;
        if (type is TLB.RAM_TYPE_RAM or TLB.RAM_TYPE_ROM && entry.region is >= 1 and <= 4)
            (space, offset) = (entry.region, address - entry.vBase);
        else if (type == TLB.RAM_TYPE_HW && address >> 29 is 0 or 1)
            (space, offset) = bus switch
            {
                >= 0x05C00000 and < 0x05C80000 => (5, bus - 0x05C00000),
                >= 0x05E00000 and < 0x05F00000 => (6, bus & (RAM.SIZE_VDP2_VRAM - 1)),
                >= 0x05F00000 and < 0x05F80000 => (7, bus & (RAM.SIZE_VDP2_CRAM - 1)),
                _ => (-1, 0u)
            };
        return space >= 0;
    }

    public override bool SupportsTrace(int processor) => true;
    public override void TraceExecution(int processor, bool on) => Debugger.TraceExecution(processor, on);

    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        MemoryWatches.Snapshot().Select(w => (w.Id, w.Space, w.Address, w.Length, w.Read, w.Write)).ToArray();
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override string Title => System.IO.Path.GetFileNameWithoutExtension(GamePath);
    public override string GamePath => backend.gameFile ?? "";
    public override string StatePath(int slot) =>
        GamePath.Length == 0 ? "" : SidePanel.StateSlotPath(PX86.Menus.ConsoleSettings.SEGASaturn.Console, GamePath, slot);

    public override bool Step(int processor) => Debugger.CpuStep(processor);

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        if (reg.Bank != 0 || backend.sh2Master == null || writing && (!backend.paused || backend.running) && !EmulationThread.Serving) return false;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        int index = reg.Index;
        if (processor is 0 or 1)
        {
            SH2Processor cpu = processor == 0 ? backend.sh2Master : backend.sh2Slave;
            if ((uint)index >= (uint)Program.SH2Registers.Length) return false;
            if (writing)
            {
                if (index == SH2Processor.PC)
                {
                    if ((value & 1) != 0) return false;
                    cpu.Position = (uint)value;
                }
                else cpu.GPr[index].u32 = (uint)value;
            }
            else value = index == SH2Processor.PC ? cpu.Position : cpu.GPr[index].u32;
        }
        else if (processor == 2)
        {
            var cpu = backend.m68000;
            if (writing)
            {
                if (index == 16) { if ((value & 1) != 0) return false; cpu.Position = (uint)value & 0xFFFFFF; }
                else if (index is >= 0 and <= 18) cpu.GPr[index].u32 = (uint)value;
                else return false;
            }
            else value = index == 16 ? cpu.Position & 0xFFFFFF : index is >= 0 and <= 18 ? cpu.GPr[index].u32 : index == 32 ? *cpu.SR : ulong.MaxValue;
        }
        else return false;
        if (value == ulong.MaxValue) return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 2;
    public override bool Connected(int port) => backend.hw != null && (uint)port < 2 && backend.hw.smpc.PortConnected(port);
    public override Control[] Controls { get; } =
        [new("up"), new("down"), new("left"), new("right"), new("a"), new("b"), new("c"), new("start"),
         new("x"), new("y"), new("z"), new("l"), new("r")];
    private static readonly int[] ControlBits =
        [0x1000, 0x2000, 0x4000, 0x8000, 0x400, 0x100, 0x200, 0x800, 0x40, 0x20, 0x10, 0x8, 0x80];

    public override bool ReadInput(int port, Span<byte> values)
    {
        if (!Connected(port)) return false;
        int pressed = backend.hw.smpc.PortButtons(port);
        for (int i = 0; i < ControlBits.Length; i++) values[i] = (pressed & ControlBits[i]) != 0 ? (byte)255 : (byte)0;
        return true;
    }

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if ((uint)port >= 2 || backend.hw == null) return false;
        int bits = 0, pressed = 0;
        if (!release)
            for (int i = 0; i < ControlBits.Length && i < values.Length; i++)
                if ((mask & (1u << i)) != 0)
                {
                    bits |= ControlBits[i];
                    if (values[i] != 0) pressed |= ControlBits[i];
                }
        var smpc = backend.hw.smpc;
        System.Threading.Volatile.Write(ref smpc.InjectedPressed[port], pressed);
        System.Threading.Volatile.Write(ref smpc.InjectedMask[port], bits);
        return true;
    }
}
