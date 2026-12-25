using System;
using System.Collections.Generic;
using System.Linq;
using System.Buffers.Binary;
using PX86.Grpc;
using PX86.SEGAGenesisEmulator.Memory;
using Pad = PX86.SEGAGenesisEmulator.HWController.Controller;

namespace PX86.SEGAGenesisEmulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "genesis";
    public override string Name => "Sega Genesis";

    private static Register[] M68000Registers()
    {
        List<Register> registers = new();
        for (int i = 0; i < 8; i++) registers.Add(new($"d{i}", 32, i));
        for (int i = 0; i < 8; i++) registers.Add(new($"a{i}", 32, 8 + i));
        registers.Add(new("pc", 32, 16));
        registers.Add(new("usp", 32, 17));
        registers.Add(new("ssp", 32, 18));
        registers.Add(new("sr", 16, 32));
        return registers.ToArray();
    }

    private static Register[] Z80Registers()
    {
        Register[] registers = new Register[Program.Z80Registers.Length];
        for (int i = 0; i < registers.Length; i++) registers[i] = new(Program.Z80Registers[i], 16, i);
        return registers;
    }

    public override Processor[] Processors { get; } =
    [
        new("m68000", "68000", "m68000", 24, M68000Registers(), BigEndian: true, InstructionBytes: 2),
        new("z80", "Z80", "z80", 16, Z80Registers(), 1, InstructionBytes: 1)
    ];

    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            if (!backend.paused || backend.m68000 == null) return -1;
            var m68000 = backend.m68000;
            if (m68000.BreakpointResume != null && m68000.BreakpointResume == m68000.BreakpointAt(m68000.Position)) return 0;
            var z80 = backend.z80;
            return z80.BreakpointResume != null && z80.BreakpointResume == z80.BreakpointAt(z80.Position) ? 1 : -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    // Each CPU's bus (through the debugger's own reads), and the memories code runs from.
    public override MemorySpace[] Spaces { get; } =
        [new("m68000", 0, 0x1000000, true), new("rom", 0, 0x1000000, false, 0, false),
         new("main-ram", 0, RAM.SIZE_MAIN_RAM, true, 0, false), new("z80-ram", 1, RAM.SIZE_Z80_RAM, true, 0, false),
         new("vram", 0, RAM.SIZE_VRAM, true, 0, false), new("cram", 0, RAM.SIZE_CRAM, true, 0, false),
         new("vsram", 0, RAM.SIZE_VSRAM, true, 0, false), new("z80", 1, 0x10000, true, Z80Bus)];
    // The Z80 bus follows the 68000's 24-bit one in the bus address range.
    private const uint Z80Bus = 0x1000000;

    // Memory watches: by 68000 or Z80 bus address (each byte through its mapping as it stands:
    // main RAM, Z80 RAM, the cartridge ROM by its banking), or by offset in a memory (ROM, RAM,
    // VRAM, CRAM, VSRAM); watched on every alias of those bytes, for both CPUs and the VDP.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        if (backend.m68000 == null || backend.hw == null || length == 0) return false;
        List<MemoryWatches.Range> ranges = new();
        void Add(int backing, uint offset, ulong at)
        {
            if (ranges.Count != 0 && ranges[^1].Backing == backing && ranges[^1].Offset + ranges[^1].Length == offset)
                ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + 1 };
            else ranges.Add(new(backing, offset, 1, at));
        }
        // A byte of the 68000's bus (false: not memory).
        bool Bus68000(uint at, ulong watchAddress)
        {
            at &= 0xFFFFFF;
            switch (backend.m68000.tlb.TypeAt(at))
            {
                case TLB.RAM_TYPE_RAM: Add(MemoryWatches.Main, at & (RAM.SIZE_MAIN_RAM - 1), watchAddress); return true;
                case TLB.RAM_TYPE_ROM:
                case TLB.RAM_TYPE_CARTRIDGE:
                    int rom = backend.hw.cartridge.RomOffset(at);
                    if (rom < 0) return false;
                    Add(MemoryWatches.ROM, (uint)rom, watchAddress);
                    return true;
                case TLB.RAM_TYPE_Z80_BUS:
                    if ((at & 0xFFFF) >= 0x4000) return false;
                    Add(MemoryWatches.Z80, at & (RAM.SIZE_Z80_RAM - 1), watchAddress);
                    return true;
                default: return false;
            }
        }
        (int Backing, uint Size) memory = space switch
        {
            1 => (MemoryWatches.ROM, (uint)backend.hw.cartridge.ROMSize), 2 => (MemoryWatches.Main, RAM.SIZE_MAIN_RAM),
            3 => (MemoryWatches.Z80, RAM.SIZE_Z80_RAM), 4 => (MemoryWatches.VRAM, RAM.SIZE_VRAM),
            5 => (MemoryWatches.CRAM, RAM.SIZE_CRAM), 6 => (MemoryWatches.VSRAM, RAM.SIZE_VSRAM), _ => (-1, 0)
        };
        if (memory.Backing >= 0)
        {
            if (address + length > memory.Size) return false;
            ranges.Add(new(memory.Backing, (uint)address, (uint)length, address));
        }
        else if (space == 0)
        {
            if (address + length > 0x1000000) return false;
            for (ulong at = address; at < address + length; at++)
                if (!Bus68000((uint)at, at)) return false;
        }
        else if (space == 7)
        {
            if (address + length > 0x10000) return false;
            for (ulong at = address; at < address + length; at++)
            {
                if (at < 0x4000) Add(MemoryWatches.Z80, (uint)at & (RAM.SIZE_Z80_RAM - 1), at);
                else if (at < 0x8000 || !Bus68000(backend.hw.cpuio.Z80Bank | ((uint)at - 0x8000), at)) return false;
            }
        }
        else return false;
        return MemoryWatches.Add(new(id, space, address, length, read, write, ranges.ToArray()));
    }
    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        MemoryWatches.Snapshot().Select(w => (w.Id, w.Space, w.Address, w.Length, w.Read, w.Write)).ToArray();
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value) => MemoryWatches.Value(value);

    public override bool SupportsTrace(int processor) => (uint)processor < 2;
    public override void TraceExecution(int processor, bool on) => Trace.Execution(processor, on);

    // By each CPU's map as it stands, the Z80's window onto the 68000's bus too. The cartridge's
    // save RAM is no space, and registers are no memory.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = -1;
        offset = 0;
        if (backend.m68000 == null || backend.hw == null || address > (processor == 0 ? 0xFFFFFFu : 0xFFFFu)) return false;
        if (processor == 1)
        {
            if (address < 0x4000)
            {
                (space, offset) = (3, address & (RAM.SIZE_Z80_RAM - 1));
                return true;
            }
            if (address < 0x8000) return false;
            address = backend.hw.cpuio.Z80Bank | (address - 0x8000);
            // The window does not reach back into the Z80's own bus.
            if ((address & 0xFF0000) == 0xA00000) return false;
        }
        switch (backend.m68000.tlb.TypeAt(address))
        {
            case TLB.RAM_TYPE_RAM: (space, offset) = (2, address & (RAM.SIZE_MAIN_RAM - 1)); break;
            case TLB.RAM_TYPE_ROM:
            case TLB.RAM_TYPE_CARTRIDGE:
                var cartridge = backend.hw.cartridge;
                if (write || (cartridge.SRAMControl & 1) != 0 && cartridge.SRAMSize != 0 &&
                    address >= cartridge.SRAMStart && address <= cartridge.SRAMEnd) break;
                int rom = cartridge.RomOffset(address);
                if (rom >= 0) (space, offset) = (1, (uint)rom);
                break;
            case TLB.RAM_TYPE_Z80_BUS:
                if ((address & 0xFFFF) < 0x4000) (space, offset) = (3, address & (RAM.SIZE_Z80_RAM - 1));
                break;
        }
        return space >= 0;
    }

    // Bus reads see only memory (cartridge, RAM, the Z80's through the 68000 and the other way
    // round): never hardware registers.
    public override byte[] Read(uint address, byte length)
    {
        int processor = address >= Z80Bus ? 1 : 0;
        byte[] data = ((IConsoleDebugger)backend).ReadExecution(processor, address - (processor == 1 ? Z80Bus : 0), length);
        if (data.Length == length) return data;
        data = new byte[length];
        for (int i = 0; i < length; i++)
            if (!Translate(processor, address - (processor == 1 ? Z80Bus : 0) + (uint)i, false, out int space, out ulong offset) ||
                !ReadPhysical(space, offset, data.AsSpan(i, 1))) return [];
        return data;
    }

    // Main RAM and Z80 RAM by bus address, while stopped (all of it or nothing).
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space is >= 2 and <= 6 ? space - 1 : -1, offset);
    public override bool Write(uint address, byte[] data)
    {
        if ((!backend.paused || backend.running) && !EmulationThread.Serving || backend.m68000 == null || data.Length == 0) return false;
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < data.Length; i++)
            {
                uint at = address + (uint)i;
                byte* memory = at >= Z80Bus
                    ? (at - Z80Bus < 0x4000 ? RAM.Z80_RAM + ((at - Z80Bus) & (RAM.SIZE_Z80_RAM - 1)) : null)
                    : at < Z80Bus && backend.m68000.tlb.TypeAt(at) == TLB.RAM_TYPE_RAM ? RAM.MainRAM + (at & (RAM.SIZE_MAIN_RAM - 1)) : null;
                if (memory == null) return false;
                if (pass == 1) *memory = data[i];
            }
        return true;
    }

    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        if (backend.hw == null) return false;
        ReadOnlySpan<byte> memory = space == 1
            ? backend.hw.cartridge.ROM.AsSpan(0, backend.hw.cartridge.ROMSize)
            : new ReadOnlySpan<byte>(Program.DebugRegion(space - 1, out int size), size);
        if (memory.IsEmpty || offset > (ulong)memory.Length || (ulong)destination.Length > (ulong)memory.Length - offset) return false;
        memory.Slice((int)offset, destination.Length).CopyTo(destination);
        return true;
    }
    public override ulong PhysicalKey(int processor, uint address)
    {
        if (backend.m68000 == null) return 0;
        if (processor == 1)
        {
            BreakpointEntry* z80 = backend.z80.BreakpointAt(address);
            return z80 == null ? 0 : (4UL << 32) | (ulong)(z80 - backend.z80.Breakpoints);
        }
        if (processor != 0) return 0;
        BreakpointEntry* entry = backend.m68000.BreakpointAt(address);
        if (entry == null) return 0;
        long index = entry - backend.m68000.Breakpoints;
        return index >= MemoryLayout.BREAKPOINT_MAIN_RAM ? (3UL << 32) | (ulong)((index - MemoryLayout.BREAKPOINT_MAIN_RAM) << 1)
            : (2UL << 32) | (ulong)(index << 1);
    }

    public override bool SupportsStack => true;
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (backend.m68000 == null) return false;
        if (processor == 0) backend.m68000.StackTrace(frames);
        else if (processor == 1) backend.z80.StackTrace(frames);
        else return false;
        return true;
    }

    public override bool Running => backend.running;
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override string Title => System.IO.Path.GetFileNameWithoutExtension(GamePath);
    public override string GamePath => backend.loadedGameFile ?? "";
    public override string StatePath(int slot) =>
        GamePath.Length == 0 ? "" : SidePanel.StateSlotPath(PX86.Menus.ConsoleSettings.SEGAGenesis.Console, GamePath, slot);

    public override bool Step(int processor) => Debugger.CpuStep(processor);

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        if (reg.Bank != 0 || backend.m68000 == null || writing && (!backend.paused || backend.running) && !EmulationThread.Serving) return false;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        int index = reg.Index;
        if (processor == 0)
        {
            var cpu = backend.m68000;
            if (writing)
            {
                if (index == 16) { if ((value & 1) != 0) return false; cpu.Position = (uint)value & 0xFFFFFF; }
                else if (index is >= 0 and <= 18) cpu.GPr[index].u32 = (uint)value;
                else return false; // SR switches the stack and interrupt mask: not written raw
            }
            else value = index == 16 ? cpu.Position & 0xFFFFFF : index is >= 0 and <= 18 ? cpu.GPr[index].u32 : index == 32 ? *cpu.SR : ulong.MaxValue;
        }
        else if (processor == 1)
        {
            var cpu = backend.z80;
            if ((uint)index >= (uint)Program.Z80Registers.Length) return false;
            if (writing)
            {
                if (index == Z80.Z80.PC) cpu.Position = (ushort)value;
                else cpu.GPr[index].u16 = (ushort)value;
            }
            else value = index == Z80.Z80.PC ? cpu.Position & 0xFFFF : cpu.GPr[index].u16;
        }
        else return false;
        if (value == ulong.MaxValue) return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 2;
    public override Control[] Controls { get; } =
        [new("up"), new("down"), new("left"), new("right"), new("a"), new("b"), new("c"), new("start"),
         new("x"), new("y"), new("z"), new("mode")];
    private static readonly int[] ControlBits =
        [Pad.Up, Pad.Down, Pad.Left, Pad.Right, Pad.A, Pad.B, Pad.C, Pad.Start, Pad.X, Pad.Y, Pad.Z, Pad.Mode];

    public override bool ReadInput(int port, Span<byte> values)
    {
        if ((uint)port >= 2 || backend.hw == null) return false;
        var pad = backend.hw.controller;
        int mask = pad.InjectedMask[port];
        int pressed = (pad.Pressed(port) & ~mask) | (pad.InjectedPressed[port] & mask);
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
        var pad = backend.hw.controller;
        System.Threading.Volatile.Write(ref pad.InjectedPressed[port], pressed);
        System.Threading.Volatile.Write(ref pad.InjectedMask[port], bits);
        return true;
    }
}
