using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;
using Pad = PX86.NESEmulator.HWController.Controller;

namespace PX86.NESEmulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "nes";
    public override string Name => "NES";
    public override Processor[] Processors { get; } =
    [
        new("cpu", "RP2A03", "6502", 16, [new("a", 8, 0), new("x", 8, 1), new("y", 8, 2),
            new("sp", 8, 3), new("p", 8, 4), new("pc", 16, 32)], InstructionBytes: 1)
    ];

    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            var cpu = Debugger.cpu;
            return backend.paused && cpu != null && cpu.runState != null && cpu.BreakpointResume != null &&
                cpu.BreakpointResume == cpu.BreakpointAt(cpu.PC) ? 0 : -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    // The CPU's bus (read through it only by its own debugger), and the memories it executes from.
    public override MemorySpace[] Spaces { get; } =
        [new("cpu", 0, 0x10000, true), new("wram", 0, Memory.RAM.SIZE_WRAM, true, 0, false),
         new("prg-ram", 0, 0x20000, true, 0, false), new("prg-rom", 0, 0x100000, false, 0, false)];

    // Memory watches: by CPU address (each byte through the banking as it stands; registers and
    // unmapped bytes are skipped), or by offset in work RAM, PRG RAM or PRG ROM; watched on every
    // alias of those bytes, for the CPU and the DMA units.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        var cpu = Debugger.cpu;
        if (cpu == null || length == 0 || space < 0 || space >= Spaces.Length || address + length > Spaces[space].Size) return false;
        List<MemoryWatches.Range> ranges = new();
        if (space == 0)
        {
            for (ulong at = address; at < address + length; at++)
            {
                int backing = MemoryWatches.Locate(cpu.bus, (int)at, false, out int offset);
                if (backing < 0 && at is >= 0x6000 and < 0x8000) backing = MemoryWatches.Locate(cpu.bus, (int)at, true, out offset);
                if (backing < 0) continue;
                if (ranges.Count != 0 && ranges[^1].Backing == backing && ranges[^1].Offset + ranges[^1].Length == (uint)offset)
                    ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + 1 };
                else ranges.Add(new(backing, (uint)offset, 1, at));
            }
        }
        else
        {
            int backing = space switch { 1 => MemoryWatches.Wram, 2 => MemoryWatches.Save, _ => MemoryWatches.Prg };
            ranges.Add(new(backing, (uint)address, (uint)length, address));
        }
        return MemoryWatches.Add(new(id, space, address, length, read, write, ranges.ToArray()));
    }
    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        Array.ConvertAll(MemoryWatches.Snapshot(), w => (w.Id, w.Space, w.Address, w.Length, w.Read, w.Write));
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value)
    {
        value[0] = MemoryWatches.Value;
        return value.Length == 1;
    }

    public override bool SupportsTrace(int processor) => processor == 0;
    public override void TraceExecution(int processor, bool on) => Trace.Execution(processor, on);

    // As the CPU would reach it now: a write to the PRG ROM is the mapper's, not the memory's.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = -1;
        offset = 0;
        if (processor != 0 || address > 0xFFFF || Debugger.cpu is not { } cpu) return false;
        int backing = MemoryWatches.Locate(cpu.bus, (int)address, write, out int at);
        space = backing switch { MemoryWatches.Wram => 1, MemoryWatches.Save => 2, MemoryWatches.Prg => 3, _ => -1 };
        offset = (uint)at;
        return space >= 0;
    }

    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        var cpu = Debugger.cpu;
        if (cpu == null) return false;
        var cartridge = cpu.bus.cartridge;
        ReadOnlySpan<byte> memory = space switch
        {
            1 => new ReadOnlySpan<byte>(cpu.bus.ram.WRAM, Memory.RAM.SIZE_WRAM),
            2 => cartridge.SaveRAM.AsSpan(0, cartridge.SaveRAMSize),
            3 => cartridge.PRG.AsSpan(0, cartridge.PRGSize),
            _ => default
        };
        if (offset > (ulong)memory.Length || (ulong)destination.Length > (ulong)memory.Length - offset) return false;
        memory.Slice((int)offset, destination.Length).CopyTo(destination);
        return true;
    }
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space switch { 1 => 0, 2 => 4, _ => -1 }, offset);
    public override ulong PhysicalKey(int processor, uint address)
    {
        var cpu = Debugger.cpu;
        if (processor != 0 || cpu == null || address > 0xFFFF) return 0;
        BreakpointEntry* entry = cpu.BreakpointAt((ushort)address);
        if (entry == null) return 0;
        long index = entry - cpu.Breakpoints;
        return index >= Memory.MemoryLayout.BREAKPOINT_PRG_ROM ? (4UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_PRG_ROM)
            : index >= Memory.MemoryLayout.BREAKPOINT_PRG_RAM ? (3UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_PRG_RAM)
            : (2UL << 32) | (ulong)index;
    }

    public override bool SupportsStack => true;
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor != 0 || Debugger.cpu == null) return false;
        Debugger.cpu.StackTrace(frames);
        return true;
    }

    public override bool Running => backend.running;
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override string Title => Debugger.cpu?.bus.cartridge.Title ?? "";
    public override string GamePath => backend.loadedGameFile ?? "";
    public override string StatePath(int slot)
    {
        string directory = SaveStates.SaveState.StateDirectory(GamePath);
        return directory.Length == 0 ? "" : System.IO.Path.Combine(directory, $"Slot{slot}.sav");
    }

    public override bool Step(int processor) => Debugger.CpuStep(processor);

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        var cpu = Debugger.cpu;
        if (processor != 0 || category != 0 || cpu == null || cpu.runState == null)
            return false;
        if (writing)
        {
            switch (index)
            {
                case 0: cpu.A = (byte)value; break;
                case 1: cpu.X = (byte)value; break;
                case 2: cpu.Y = (byte)value; break;
                case 3: cpu.SP = (byte)value; break;
                case 4: cpu.P = (byte)((value | CPU.CPU.Unused) & ~(ulong)CPU.CPU.Break); break;
                case 32: cpu.PC = (ushort)value; cpu.runState->GlobalIndex = cpu.PC; break;
                default: valid = false; break;
            }
        }
        else
        {
            value = index switch
            {
                0 => cpu.A, 1 => cpu.X, 2 => cpu.Y, 3 => cpu.SP, 4 => cpu.P, 32 => cpu.PC,
                _ => ulong.MaxValue
            };
            valid = value != ulong.MaxValue;
        }

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 2;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("b"), new("a"), new("select"), new("start")];

    // The controls' pad bits, in Controls order.
    private static readonly int[] ControlBits =
        [Pad.Up, Pad.Right, Pad.Down, Pad.Left, Pad.B, Pad.A, Pad.Select, Pad.Start];

    // What the port reads now, the debugger's part included.
    public override bool ReadInput(int port, Span<byte> values)
    {
        if ((uint)port >= (uint)Ports || Debugger.cpu == null) return false;
        int held = Debugger.cpu.bus.controllers.Live(port);
        for (int i = 0; i < ControlBits.Length; i++) values[i] = (held & ControlBits[i]) != 0 ? (byte)255 : (byte)0;
        return true;
    }

    // All the debugger holds on the port now: a control it leaves out is the host's own.
    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if ((uint)port >= (uint)Ports || Debugger.cpu == null) return false;
        int held = 0, pressed = 0;
        if (!release)
            for (int i = 0; i < ControlBits.Length && i < values.Length; i++)
                if ((mask & (1u << i)) != 0)
                {
                    held |= ControlBits[i];
                    if (values[i] != 0) pressed |= ControlBits[i];
                }
        Debugger.cpu.bus.controllers.Inject(port, held, pressed);
        return true;
    }
}
